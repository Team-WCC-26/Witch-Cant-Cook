using System;
using System.Buffers.Binary;
using System.Threading;
using Protocol;
using UnityEngine;
using Wcc.P2P;

namespace Server
{
    /// <summary>
    /// 메시지 프레임 기반 전송 계층(Loopback / Steam SDR / LocalDevTcp)에서 전달된
    /// 단일 메시지 버퍼의 1..N개 [int32 bodyLen LE][uint16 id LE][body] 프레임을 파싱하고 디스패치한다.
    /// </summary>
    public class PacketReceiver
    {
        public bool IsEnterRoom => _bEnterRoom;
        private bool _bEnterRoom = false;

        private const int HEADER_SIZE = 6;

        // Steam SDR 단일 메시지 상한(512 KiB)과 일치
        private const int MAX_PACKET_SIZE = 512 * 1024;

        // 마지막 서버 패킷 수신 시각(Stopwatch ms) - ProcessMessage에서 기록하고 SessionReconnector 워치독이 읽는다.
        public long LastReceiveTickMs => Volatile.Read(ref _lastReceiveTickMs);
        private long _lastReceiveTickMs = TimeUtil.NowMs();

        // 의도적 정리(TeardownConnection) 표시 - true면 이후의 어떤 종료 경로에서도 끊김 콜백을 발화하지 않는다.
        public bool IsClosing
        {
            get => Volatile.Read(ref _isClosing) != 0;
            set => Volatile.Write(ref _isClosing, value ? 1 : 0);
        }
        private int _isClosing;

        // 끊김 콜백 - ServerManager가 주입한다 (SessionReconnector.NotifyConnectionLost).
        // (source, closeReason, debugMessage)
        private Action<PacketReceiver, int, string> _onConnectionLost;

        // 끊김 콜백 1회 가드 - 수신 인스턴스당 최대 1회만 발화된다.
        private int _lossNotified;

        /// <summary>
        /// 새 전송 연결에 이 수신 인스턴스를 바인딩하고 감시 상태를 초기화한다.
        /// </summary>
        public void Bind(Action<PacketReceiver, int, string> onConnectionLost)
        {
            _onConnectionLost = onConnectionLost;
            Volatile.Write(ref _lastReceiveTickMs, TimeUtil.NowMs());
            Volatile.Write(ref _isClosing, 0);
            Volatile.Write(ref _lossNotified, 0);
        }

        /// <summary>
        /// IClientTransport.OnMessageReceived로부터 수신한 완전한 메시지 버퍼(1..N개 패킷 프레임)를 파싱해 디스패치한다.
        /// </summary>
        public void ProcessMessage(ReadOnlyMemory<byte> message)
        {
            if (IsClosing) return;

            ReadOnlySpan<byte> span = message.Span;
            int totalLength = span.Length;

            if (totalLength == 0) return;

            // 1단계: 전체 메시지 프레임 경계 선검증 (손상된 메시지의 부분 디스패치 방지)
            int offset = 0;

            while (offset < totalLength)
            {
                if (offset + HEADER_SIZE > totalLength)
                {
                    Debug.LogWarning($"[PacketReceiver] 손상된 헤더 수신 (offset={offset}, total={totalLength})");
                    NotifyTransportClosed(ClientCloseReasons.ProtocolError, "Truncated packet header");
                    return;
                }

                int bodyLength = BinaryPrimitives.ReadInt32LittleEndian(span.Slice(offset, 4));
                int remaining = totalLength - offset - HEADER_SIZE;

                if (bodyLength < 0 || bodyLength > MAX_PACKET_SIZE || bodyLength > remaining)
                {
                    Debug.LogWarning($"[PacketReceiver] 비정상 패킷 크기 수신 (bodyLength={bodyLength}, remaining={remaining})");
                    NotifyTransportClosed(ClientCloseReasons.ProtocolError, $"Invalid packet size: {bodyLength}");
                    return;
                }

                offset += HEADER_SIZE + bodyLength;
            }

            // 2단계: 검증된 프레임 순차 디스패치
            offset = 0;

            while (offset < totalLength)
            {
                if (IsClosing) return;

                int bodyLength = BinaryPrimitives.ReadInt32LittleEndian(span.Slice(offset, 4));
                ushort id = BinaryPrimitives.ReadUInt16LittleEndian(span.Slice(offset + 4, 2));

                if ((id % 2) == 1)
                {
                    byte[] bodyCopy = new byte[bodyLength];

                    if (bodyLength > 0)
                    {
                        span.Slice(offset + HEADER_SIZE, bodyLength).CopyTo(bodyCopy);
                    }

                    // 마지막 수신 시각을 디스패치 직전마다 갱신한다 - 수신 정지 워치독의 판단 근거
                    Volatile.Write(ref _lastReceiveTickMs, TimeUtil.NowMs());

                    ServerManager.Instance.DispatchPacket((PacketId)id, new ReadOnlyMemory<byte>(bodyCopy));
                }

                offset += HEADER_SIZE + bodyLength;
            }
        }

        /// <summary>
        /// 전송 계층 종료(원격 닫힘, 타임아웃, HostShutdown=1001, ServerFull=1002 등)를 수신 인스턴스에 통지한다.
        /// IsClosing이면 무음 처리하고, 그 외에는 인스턴스당 정확히 1회만 끊김 콜백을 발화한다.
        /// </summary>
        public void NotifyTransportClosed(int closeReason, string debug = null)
        {
            if (IsClosing) return;

            if (Interlocked.Exchange(ref _lossNotified, 1) != 0) return;

            _onConnectionLost?.Invoke(this, closeReason, debug ?? string.Empty);
        }
    }
}
