#if WCC_STEAMWORKS && !DISABLESTEAMWORKS
using System;
using System.Buffers;
using System.Runtime.InteropServices;
using Server;
using Steamworks;
using UnityEngine;

namespace Wcc.P2P.Host
{
    /// <summary>
    /// Server.ISteamNetworkingSocketsApi의 Steamworks.NET 구현체.
    /// <para/> 스레딩 규칙:
    /// - 생성/콜백 등록은 반드시 Unity 메인 스레드에서 수행한다.
    /// - SteamNetConnectionStatusChangedCallback_t 콜백은 락 없이 불변 이벤트만 전달한다.
    /// - ReceiveMessagesOnPollGroup은 네이티브 m_pData를 byte[]로 복사한 직후
    ///   try/finally에서 반드시 static SteamNetworkingMessage_t.Release(ptr)를 호출한다.
    /// </summary>
    internal sealed class SteamSocketsApiAdapter : ISteamNetworkingSocketsApi, IDisposable
    {
        private Action<SteamConnectionStatusChangedEvent> _onStatusChanged;
        private Callback<SteamNetConnectionStatusChangedCallback_t> _statusCallback;
        private IntPtr[] _messagePtrBuffer = new IntPtr[64];
        private int _disposed;

        public SteamSocketsApiAdapter(Action<SteamConnectionStatusChangedEvent> onStatusChanged)
        {
            _onStatusChanged = onStatusChanged ?? throw new ArgumentNullException(nameof(onStatusChanged));
            _statusCallback = Callback<SteamNetConnectionStatusChangedCallback_t>.Create(HandleStatusChanged);
        }

        public uint CreateListenSocketP2P(int localVirtualPort)
        {
            HSteamListenSocket socket = SteamNetworkingSockets.CreateListenSocketP2P(localVirtualPort, 0, null);
            return socket.m_HSteamListenSocket;
        }

        public uint CreatePollGroup()
        {
            HSteamNetPollGroup group = SteamNetworkingSockets.CreatePollGroup();
            return group.m_HSteamNetPollGroup;
        }

        public bool CloseListenSocket(uint listenSocket)
        {
            return SteamNetworkingSockets.CloseListenSocket(new HSteamListenSocket(listenSocket));
        }

        public bool DestroyPollGroup(uint pollGroup)
        {
            return SteamNetworkingSockets.DestroyPollGroup(new HSteamNetPollGroup(pollGroup));
        }

        public bool AcceptConnection(uint connection)
        {
            EResult result = SteamNetworkingSockets.AcceptConnection(new HSteamNetConnection(connection));
            return result == EResult.k_EResultOK;
        }

        public bool SetConnectionPollGroup(uint connection, uint pollGroup)
        {
            return SteamNetworkingSockets.SetConnectionPollGroup(
                new HSteamNetConnection(connection),
                new HSteamNetPollGroup(pollGroup));
        }

        public bool CloseConnection(uint connection, int reason, string debugMessage, bool enableLinger)
        {
            return SteamNetworkingSockets.CloseConnection(
                new HSteamNetConnection(connection),
                reason,
                debugMessage ?? string.Empty,
                enableLinger);
        }

        public int SendMessageToConnection(uint connection, ReadOnlySpan<byte> data, SteamSendFlags sendFlags)
        {
            int length = data.Length;
            if (length <= 0) return ISteamNetworkingSocketsApi.ResultOk;

            byte[] rented = ArrayPool<byte>.Shared.Rent(length);
            GCHandle pin = default;

            try
            {
                data.CopyTo(rented);
                pin = GCHandle.Alloc(rented, GCHandleType.Pinned);
                IntPtr ptr = pin.AddrOfPinnedObject();

                EResult result = SteamNetworkingSockets.SendMessageToConnection(
                    new HSteamNetConnection(connection),
                    ptr,
                    (uint)length,
                    (int)sendFlags,
                    out _);

                return (int)result;
            }
            finally
            {
                if (pin.IsAllocated)
                {
                    pin.Free();
                }

                ArrayPool<byte>.Shared.Return(rented);
            }
        }

        public int ReceiveMessagesOnPollGroup(uint pollGroup, SteamReceivedMessage[] buffer, int maxMessages)
        {
            if (buffer == null || maxMessages <= 0) return 0;

            int limit = Math.Min(maxMessages, buffer.Length);

            if (_messagePtrBuffer.Length < limit)
            {
                _messagePtrBuffer = new IntPtr[limit];
            }

            int received = SteamNetworkingSockets.ReceiveMessagesOnPollGroup(
                new HSteamNetPollGroup(pollGroup),
                _messagePtrBuffer,
                limit);

            if (received <= 0) return 0;

            int outCount = 0;

            for (int i = 0; i < received; i++)
            {
                IntPtr msgPtr = _messagePtrBuffer[i];
                _messagePtrBuffer[i] = IntPtr.Zero;

                if (msgPtr == IntPtr.Zero) continue;

                try
                {
                    SteamNetworkingMessage_t msg = Marshal.PtrToStructure<SteamNetworkingMessage_t>(msgPtr);
                    int size = msg.m_cbSize;

                    if (size > 0 && msg.m_pData != IntPtr.Zero)
                    {
                        byte[] payload = new byte[size];
                        Marshal.Copy(msg.m_pData, payload, 0, size);
                        buffer[outCount++] = new SteamReceivedMessage(msg.m_conn.m_HSteamNetConnection, payload);
                    }
                }
                catch (Exception ex)
                {
                    Debug.LogError($"[SteamSocketsApiAdapter] 메시지 복사 실패: {ex.Message}");
                }
                finally
                {
                    SteamNetworkingMessage_t.Release(msgPtr);
                }
            }

            return outCount;
        }

        public void FlushMessagesOnConnection(uint connection)
        {
            SteamNetworkingSockets.FlushMessagesOnConnection(new HSteamNetConnection(connection));
        }

        public void Dispose()
        {
            if (System.Threading.Interlocked.Exchange(ref _disposed, 1) != 0) return;

            _onStatusChanged = null;

            try
            {
                _statusCallback?.Dispose();
            }
            catch (Exception)
            {
                // 종료 시 콜백 해제 예외 무시
            }
            finally
            {
                _statusCallback = null;
            }
        }

        private void HandleStatusChanged(SteamNetConnectionStatusChangedCallback_t callback)
        {
            Action<SteamConnectionStatusChangedEvent> handler = _onStatusChanged;
            if (handler == null) return;

            SteamConnectionStatusChangedEvent evt = new(
                connectionHandle: callback.m_hConn.m_HSteamNetConnection,
                listenSocketHandle: callback.m_info.m_hListenSocket.m_HSteamListenSocket,
                remoteSteamId: callback.m_info.m_identityRemote.GetSteamID64(),
                state: MapState(callback.m_info.m_eState),
                oldState: MapState(callback.m_eOldState),
                endReason: callback.m_info.m_eEndReason,
                endDebug: callback.m_info.m_szEndDebug);

            // 락 없이 ServerHost -> SteamP2PTransportServer.ConcurrentQueue로 즉시 전달
            handler.Invoke(evt);
        }

        private static SteamConnectionState MapState(ESteamNetworkingConnectionState state)
        {
            switch (state)
            {
                case ESteamNetworkingConnectionState.k_ESteamNetworkingConnectionState_Connecting:
                    return SteamConnectionState.Connecting;

                case ESteamNetworkingConnectionState.k_ESteamNetworkingConnectionState_FindingRoute:
                    return SteamConnectionState.FindingRoute;

                case ESteamNetworkingConnectionState.k_ESteamNetworkingConnectionState_Connected:
                    return SteamConnectionState.Connected;

                case ESteamNetworkingConnectionState.k_ESteamNetworkingConnectionState_ClosedByPeer:
                    return SteamConnectionState.ClosedByPeer;

                case ESteamNetworkingConnectionState.k_ESteamNetworkingConnectionState_ProblemDetectedLocally:
                    return SteamConnectionState.ProblemDetectedLocally;

                default:
                    return SteamConnectionState.None;
            }
        }
    }
}
#endif
