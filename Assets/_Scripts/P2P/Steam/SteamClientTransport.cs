using System;
using System.Buffers;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using UnityEngine;
#if !DISABLESTEAMWORKS
using Steamworks;
#endif

namespace Wcc.P2P
{
    /// <summary>
    /// Steam ISteamNetworkingSockets(SDR P2P) 기반 클라이언트 전송 계층.
    /// <para/> ConnectP2P(hostSteamId, virtualPort=0)로 호스트에 접속하고,
    /// Unity 메인 스레드 Poll()에서 메시지를 수신/복사한 뒤 반드시 static SteamNetworkingMessage_t.Release(ptr)로 해제한다.
    /// </summary>
    public sealed class SteamClientTransport : IClientTransport
    {
        private const int ReceiveBatchSize = 64;
        private const int MaxBatchesPerPoll = 16;

        public bool IsConnected => Volatile.Read(ref _connected) != 0 && Volatile.Read(ref _closed) == 0;
        public bool IsLocalLoopback => false;
        public int LastCloseReason => Volatile.Read(ref _lastCloseReason);

        public event Action<ReadOnlyMemory<byte>> OnMessageReceived;
        public event Action<int, string> OnDisconnected;

        private readonly ulong _hostSteamId;
        private readonly int _virtualPort;
        private readonly int _connectTimeoutMs;

        private int _connectStarted;
        private int _connected;
        private int _closed;
        private int _lastCloseReason = ClientCloseReasons.Normal;
        private int _disposed;

#if !DISABLESTEAMWORKS
        private readonly IntPtr[] _messagePtrs = new IntPtr[ReceiveBatchSize];
        private HSteamNetConnection _conn = HSteamNetConnection.Invalid;
        private Callback<SteamNetConnectionStatusChangedCallback_t> _statusCallback;
        private TaskCompletionSource<bool> _connectTcs;
#endif

        public SteamClientTransport(ulong hostSteamId, int virtualPort = 0, int connectTimeoutMs = 15000)
        {
            _hostSteamId = hostSteamId;
            _virtualPort = virtualPort;
            _connectTimeoutMs = Math.Max(1000, connectTimeoutMs);
        }

        public async Task ConnectAsync(CancellationToken ct = default)
        {
#if !DISABLESTEAMWORKS
            if (Volatile.Read(ref _disposed) != 0)
            {
                throw new ObjectDisposedException(nameof(SteamClientTransport));
            }

            // 이미 접속을 시도했거나 닫힌 전송 인스턴스 재사용 차단
            if (Volatile.Read(ref _closed) != 0 ||
                _conn != HSteamNetConnection.Invalid ||
                Interlocked.Exchange(ref _connectStarted, 1) != 0)
            {
                throw new InvalidOperationException("이미 사용 중이거나 종료된 SteamClientTransport는 재사용할 수 없습니다.");
            }

            if (!SteamBootstrap.EnsureInitialized())
            {
                throw new InvalidOperationException("Steam이 초기화되지 않아 Steam P2P에 접속할 수 없습니다.");
            }

            if (_hostSteamId == 0)
            {
                throw new InvalidOperationException("유효하지 않은 호스트 SteamID(0)입니다.");
            }

            if (_hostSteamId == SteamBootstrap.LocalSteamId)
            {
                throw new InvalidOperationException("자기 자신의 SteamID로 ConnectP2P를 호출할 수 없습니다 (호스트는 Loopback 경로를 사용해야 합니다).");
            }

            _connectTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            _statusCallback = Callback<SteamNetConnectionStatusChangedCallback_t>.Create(HandleStatusChanged);

            SteamNetworkingIdentity identity = new();
            identity.SetSteamID(new CSteamID(_hostSteamId));

            _conn = SteamNetworkingSockets.ConnectP2P(ref identity, _virtualPort, 0, null);

            if (_conn == HSteamNetConnection.Invalid)
            {
                CleanupCallbackOnly();
                throw new InvalidOperationException($"SteamNetworkingSockets.ConnectP2P 실패 (hostSteamId={_hostSteamId}, virtualPort={_virtualPort})");
            }

            using CancellationTokenSource timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(_connectTimeoutMs);

            using CancellationTokenRegistration reg = timeoutCts.Token.Register(() =>
            {
                _connectTcs?.TrySetException(
                    ct.IsCancellationRequested
                        ? (Exception)new OperationCanceledException(ct)
                        : new TimeoutException($"Steam P2P 연결 시간 초과 ({_connectTimeoutMs}ms, host={_hostSteamId})"));
            });

            try
            {
                await _connectTcs.Task;
            }
            catch
            {
                // 핸드셰이크 도중 서버가 보낸 종료 사유(예: HostShutdown=1001, ServerFull=1002)는 덮어쓰지 않고 보존한다
                int preservedReason = Volatile.Read(ref _lastCloseReason);
                int closeReason = preservedReason != ClientCloseReasons.Normal
                    ? preservedReason
                    : ClientCloseReasons.Timeout;

                CloseNativeOnce(closeReason, "Connect failed or timed out", linger: false, overwriteLastReason: preservedReason == ClientCloseReasons.Normal);
                throw;
            }
#else
            await Task.CompletedTask;
            throw new InvalidOperationException("DISABLESTEAMWORKS 상태에서는 SteamClientTransport를 사용할 수 없습니다.");
#endif
        }

        public void Poll()
        {
#if !DISABLESTEAMWORKS
            if (!IsConnected || _conn == HSteamNetConnection.Invalid) return;

            for (int batch = 0; batch < MaxBatchesPerPoll; batch++)
            {
                if (!IsConnected || _conn == HSteamNetConnection.Invalid) break;

                int count = SteamNetworkingSockets.ReceiveMessagesOnConnection(_conn, _messagePtrs, _messagePtrs.Length);
                if (count <= 0) break;

                for (int i = 0; i < count; i++)
                {
                    IntPtr ptr = _messagePtrs[i];
                    _messagePtrs[i] = IntPtr.Zero;

                    if (ptr == IntPtr.Zero) continue;

                    byte[] payload = null;

                    try
                    {
                        if (Volatile.Read(ref _closed) == 0)
                        {
                            SteamNetworkingMessage_t msg = Marshal.PtrToStructure<SteamNetworkingMessage_t>(ptr);

                            if (msg.m_cbSize > 0 && msg.m_pData != IntPtr.Zero)
                            {
                                payload = new byte[msg.m_cbSize];
                                Marshal.Copy(msg.m_pData, payload, 0, msg.m_cbSize);
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        Debug.LogError($"[SteamClientTransport] 메시지 복사 실패: {ex.Message}");
                    }
                    finally
                    {
                        SteamNetworkingMessage_t.Release(ptr);
                    }

                    if (payload != null && Volatile.Read(ref _closed) == 0)
                    {
                        OnMessageReceived?.Invoke(payload);
                    }
                }

                if (count < _messagePtrs.Length) break;
            }
#endif
        }

        public Task SendAsync(ReadOnlyMemory<byte> payload, CancellationToken ct = default)
        {
#if !DISABLESTEAMWORKS
            if (ct.IsCancellationRequested)
            {
                return Task.FromCanceled(ct);
            }

            if (payload.IsEmpty) return Task.CompletedTask;

            if (!IsConnected || _conn == HSteamNetConnection.Invalid)
            {
                return Task.FromException(new InvalidOperationException("SteamClientTransport가 연결되어 있지 않습니다."));
            }

            EResult result = SendNative(payload, flush: false);

            if (result != EResult.k_EResultOK)
            {
                return Task.FromException(new InvalidOperationException($"Steam SendMessageToConnection 실패: {result}"));
            }

            return Task.CompletedTask;
#else
            return Task.FromException(new InvalidOperationException("DISABLESTEAMWORKS 상태입니다."));
#endif
        }

        public bool TrySendSync(ReadOnlyMemory<byte> payload, bool flush = false)
        {
#if !DISABLESTEAMWORKS
            if (payload.IsEmpty || !IsConnected || _conn == HSteamNetConnection.Invalid) return false;

            try
            {
                return SendNative(payload, flush) == EResult.k_EResultOK;
            }
            catch (Exception)
            {
                return false;
            }
#else
            return false;
#endif
        }

        public void Close(int reason = ClientCloseReasons.Normal, string debug = null, bool linger = false)
        {
            CloseNativeOnce(reason, debug, linger, overwriteLastReason: Volatile.Read(ref _lastCloseReason) == ClientCloseReasons.Normal);
        }

        public void SimulateDrop(bool abrupt)
        {
            bool wasConnected = IsConnected;

            if (CloseNativeOnce(
                ClientCloseReasons.RemoteClosed,
                abrupt ? "Simulated abrupt Steam drop" : "Simulated graceful Steam close",
                linger: !abrupt,
                overwriteLastReason: true) && wasConnected)
            {
                OnDisconnected?.Invoke(
                    ClientCloseReasons.RemoteClosed,
                    abrupt ? "Simulated abrupt Steam drop" : "Simulated graceful Steam close");
            }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;

            CloseNativeOnce(
                ClientCloseReasons.LocalClosing,
                "Disposed",
                linger: false,
                overwriteLastReason: Volatile.Read(ref _lastCloseReason) == ClientCloseReasons.Normal);
        }

        private bool CloseNativeOnce(int reason, string debug, bool linger, bool overwriteLastReason)
        {
            if (Interlocked.Exchange(ref _closed, 1) != 0) return false;

            if (overwriteLastReason)
            {
                Volatile.Write(ref _lastCloseReason, reason);
            }

            Volatile.Write(ref _connected, 0);

#if !DISABLESTEAMWORKS
            HSteamNetConnection conn = _conn;
            _conn = HSteamNetConnection.Invalid;

            if (conn != HSteamNetConnection.Invalid)
            {
                if (linger)
                {
                    try
                    {
                        SteamNetworkingSockets.FlushMessagesOnConnection(conn);
                    }
                    catch (Exception)
                    {
                        // Flush 예외 무시
                    }
                }

                try
                {
                    SteamNetworkingSockets.CloseConnection(conn, reason, debug ?? string.Empty, linger);
                }
                catch (Exception)
                {
                    // 종료 시 네이티브 닫기 예외 무시
                }
            }

            CleanupCallbackOnly();
#endif
            return true;
        }

#if !DISABLESTEAMWORKS
        private EResult SendNative(ReadOnlyMemory<byte> payload, bool flush)
        {
            int length = payload.Length;
            byte[] rented = ArrayPool<byte>.Shared.Rent(length);
            GCHandle pin = default;

            try
            {
                payload.Span.CopyTo(rented);
                pin = GCHandle.Alloc(rented, GCHandleType.Pinned);

                EResult result = SteamNetworkingSockets.SendMessageToConnection(
                    _conn,
                    pin.AddrOfPinnedObject(),
                    (uint)length,
                    Constants.k_nSteamNetworkingSend_ReliableNoNagle,
                    out _);

                if (flush && result == EResult.k_EResultOK)
                {
                    SteamNetworkingSockets.FlushMessagesOnConnection(_conn);
                }

                return result;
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

        private void CleanupCallbackOnly()
        {
            try
            {
                _statusCallback?.Dispose();
            }
            catch (Exception)
            {
                // 콜백 해제 예외 무시
            }
            finally
            {
                _statusCallback = null;
            }
        }

        private void HandleStatusChanged(SteamNetConnectionStatusChangedCallback_t callback)
        {
            if (_conn == HSteamNetConnection.Invalid || callback.m_hConn != _conn) return;

            ESteamNetworkingConnectionState state = callback.m_info.m_eState;

            if (state == ESteamNetworkingConnectionState.k_ESteamNetworkingConnectionState_Connected)
            {
                if (Volatile.Read(ref _closed) == 0)
                {
                    Volatile.Write(ref _connected, 1);
                    _connectTcs?.TrySetResult(true);
                }

                return;
            }

            if (state == ESteamNetworkingConnectionState.k_ESteamNetworkingConnectionState_ClosedByPeer ||
                state == ESteamNetworkingConnectionState.k_ESteamNetworkingConnectionState_ProblemDetectedLocally)
            {
                int endReason = callback.m_info.m_eEndReason;
                string endDebug = callback.m_info.m_szEndDebug ?? string.Empty;
                int mappedReason = MapCloseReason(state, endReason);
                bool wasConnected = Volatile.Read(ref _connected) != 0;

                // 재접속 판단(1001 HostShutdown / 1002 ServerFull)에 사용되도록 Close 전에 사유를 기록한다
                Volatile.Write(ref _lastCloseReason, mappedReason);

                // 네이티브 핸들은 원자 가드로 정확히 1회만 해제한다
                if (!CloseNativeOnce(0, null, linger: false, overwriteLastReason: false)) return;

                if (!wasConnected)
                {
                    _connectTcs?.TrySetException(new InvalidOperationException(
                        $"Steam P2P 연결 거절/종료 (reason={mappedReason}, endReason={endReason}, debug={endDebug})"));
                }
                else
                {
                    OnDisconnected?.Invoke(mappedReason, endDebug);
                }
            }
        }

        private static int MapCloseReason(ESteamNetworkingConnectionState state, int endReason)
        {
            if (endReason == ClientCloseReasons.HostShutdown) return ClientCloseReasons.HostShutdown;
            if (endReason == ClientCloseReasons.ServerFull) return ClientCloseReasons.ServerFull;

            return state == ESteamNetworkingConnectionState.k_ESteamNetworkingConnectionState_ClosedByPeer
                ? ClientCloseReasons.RemoteClosed
                : ClientCloseReasons.Timeout;
        }
#endif
    }
}
