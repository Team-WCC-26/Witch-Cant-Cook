using System;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.IO;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using UnityEngine;

namespace Wcc.P2P
{
    /// <summary>
    /// 1PC 다중 클라이언트 개발 테스트 전용 TCP 클라이언트 전송 계층 (127.0.0.1:4040).
    /// <para/> 백그라운드 수신 스레드가 6바이트 헤더([int32 bodyLen LE][uint16 packetId LE][body]) 프레임을
    /// 완전 조립해 ConcurrentQueue에 적재하고, Unity 메인 스레드 Poll()에서 이벤트를 발행한다.
    /// 원격 EOF 직전 수신된 마지막 프레임이 유실되지 않도록 로컬 종료(_localClosed)와 원격 종료(_closed)를 분리한다.
    /// </summary>
    public sealed class LocalTcpClientTransport : IClientTransport
    {
        private const int HeaderSize = 6;
        public const int DefaultMaxMessageSize = 512 * 1024;

        public bool IsConnected => Volatile.Read(ref _connected) != 0 && Volatile.Read(ref _closed) == 0;
        public bool IsLocalLoopback => false;
        public int LastCloseReason => Volatile.Read(ref _lastCloseReason);

        public event Action<ReadOnlyMemory<byte>> OnMessageReceived;
        public event Action<int, string> OnDisconnected;

        private readonly string _host;
        private readonly int _port;
        private readonly int _maxMessageSize;

        private readonly ConcurrentQueue<byte[]> _incomingMessages = new();
        private readonly ConcurrentQueue<(int Reason, string Debug)> _disconnectEvents = new();
        // AvailableWaitHandle을 접근하지 않으므로 네이티브 핸들이 할당되지 않는다.
        // 종료 시점의 SendAsync 경합에서 ObjectDisposedException을 방지하기 위해 Dispose하지 않는다.
        private readonly SemaphoreSlim _sendLock = new(1, 1);

        private TcpClient _client;
        private NetworkStream _stream;
        private Thread _receiveThread;

        private int _connected;
        private int _closed;
        private int _localClosed;
        private int _lastCloseReason = ClientCloseReasons.Normal;
        private int _disconnectNotified;
        private int _disposed;

        public LocalTcpClientTransport(string host, int port, int maxMessageSize = DefaultMaxMessageSize)
        {
            _host = string.IsNullOrWhiteSpace(host) ? "127.0.0.1" : host.Trim();
            _port = port;
            _maxMessageSize = Math.Max(HeaderSize, maxMessageSize);
        }

        public async Task ConnectAsync(CancellationToken ct = default)
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                throw new ObjectDisposedException(nameof(LocalTcpClientTransport));
            }

            if (Volatile.Read(ref _closed) != 0 || Volatile.Read(ref _connected) != 0)
            {
                throw new InvalidOperationException("이미 사용 중이거나 종료된 LocalTcpClientTransport는 재사용할 수 없습니다.");
            }

            TcpClient client = new()
            {
                NoDelay = true,
            };

            using CancellationTokenRegistration cancelReg = ct.Register(() =>
            {
                try
                {
                    client.Close();
                }
                catch (Exception)
                {
                    // 취소 중 닫기 예외 무시
                }
            });

            try
            {
                await client.ConnectAsync(_host, _port).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();

                NetworkStream stream = client.GetStream();

                _client = client;
                _stream = stream;
                Volatile.Write(ref _connected, 1);

                _receiveThread = new Thread(ReceiveLoop)
                {
                    IsBackground = true,
                    Name = $"local-tcp-client-recv-{_port}",
                };
                _receiveThread.Start(stream);
            }
            catch
            {
                try
                {
                    client.Close();
                }
                catch (Exception)
                {
                    // 연결 실패 정리 예외 무시
                }

                throw;
            }
        }

        public void Poll()
        {
            // 원격 EOF 직전 수신된 잔여 프레임을 모두 먼저 전달한 뒤 Disconnected 이벤트를 발행한다.
            // 로컬 명시 종료/Dispose(_localClosed != 0)된 경우에만 대기 메시지를 건너뛴다.
            while (_incomingMessages.TryDequeue(out byte[] frame))
            {
                if (Volatile.Read(ref _localClosed) != 0) break;

                OnMessageReceived?.Invoke(frame);
            }

            while (_disconnectEvents.TryDequeue(out var evt))
            {
                if (Volatile.Read(ref _localClosed) != 0) break;

                OnDisconnected?.Invoke(evt.Reason, evt.Debug);
            }
        }

        public async Task SendAsync(ReadOnlyMemory<byte> payload, CancellationToken ct = default)
        {
            if (payload.IsEmpty) return;
            if (!IsConnected) throw new IOException("LocalTcpClientTransport가 연결되어 있지 않습니다.");

            if (_stream == null) throw new IOException("LocalTcpClientTransport 스트림이 null입니다.");

            await _sendLock.WaitAsync(ct).ConfigureAwait(false);

            try
            {
                NetworkStream stream = _stream;

                if (!IsConnected || stream == null)
                {
                    throw new IOException("LocalTcpClientTransport가 송신 직전 닫혔습니다.");
                }

                if (MemoryMarshal.TryGetArray(payload, out ArraySegment<byte> segment) && segment.Array != null)
                {
                    await stream.WriteAsync(segment.Array, segment.Offset, segment.Count, ct).ConfigureAwait(false);
                }
                else
                {
                    byte[] copy = payload.ToArray();
                    await stream.WriteAsync(copy, 0, copy.Length, ct).ConfigureAwait(false);
                }
            }
            finally
            {
                _sendLock.Release();
            }
        }

        public bool TrySendSync(ReadOnlyMemory<byte> payload, bool flush = false)
        {
            if (payload.IsEmpty || !IsConnected) return false;

            bool acquired = false;

            try
            {
                acquired = _sendLock.Wait(200);
                if (!acquired) return false;

                NetworkStream stream = _stream;
                if (!IsConnected || stream == null) return false;

                if (MemoryMarshal.TryGetArray(payload, out ArraySegment<byte> segment) && segment.Array != null)
                {
                    stream.Write(segment.Array, segment.Offset, segment.Count);
                }
                else
                {
                    byte[] copy = payload.ToArray();
                    stream.Write(copy, 0, copy.Length);
                }

                if (flush)
                {
                    stream.Flush();
                }

                return true;
            }
            catch (Exception)
            {
                return false;
            }
            finally
            {
                if (acquired)
                {
                    _sendLock.Release();
                }
            }
        }

        public void Close(int reason = ClientCloseReasons.Normal, string debug = null, bool linger = false)
        {
            Volatile.Write(ref _localClosed, 1);

            if (Interlocked.Exchange(ref _closed, 1) != 0) return;

            Volatile.Write(ref _lastCloseReason, reason);
            Volatile.Write(ref _connected, 0);

            if (linger)
            {
                TryFlushAndShutdownSendQuietly();
            }

            CloseSocketsQuietly(abrupt: false);
        }

        public void SimulateDrop(bool abrupt)
        {
            if (Interlocked.Exchange(ref _closed, 1) != 0) return;

            Volatile.Write(ref _lastCloseReason, ClientCloseReasons.RemoteClosed);
            Volatile.Write(ref _connected, 0);
            CloseSocketsQuietly(abrupt);
            EnqueueDisconnectOnce(
                ClientCloseReasons.RemoteClosed,
                abrupt ? "Simulated abrupt TCP drop (RST)" : "Simulated graceful TCP close (FIN)");
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;

            Close(ClientCloseReasons.LocalClosing, "Disposed", linger: false);

            Thread thread = _receiveThread;
            _receiveThread = null;

            if (thread != null && !ReferenceEquals(Thread.CurrentThread, thread) && thread.IsAlive)
            {
                try
                {
                    thread.Join(500);
                }
                catch (Exception)
                {
                    // 종료 대기 예외 무시
                }
            }
        }

        private void ReceiveLoop(object state)
        {
            NetworkStream stream = (NetworkStream)state;
            byte[] headerBuffer = new byte[HeaderSize];
            int reason = ClientCloseReasons.RemoteClosed;
            string debug = "Server closed connection";

            try
            {
                while (Volatile.Read(ref _closed) == 0)
                {
                    if (!ReadExact(stream, headerBuffer, 0, HeaderSize))
                    {
                        reason = ClientCloseReasons.RemoteClosed;
                        debug = "EOF while reading header";
                        break;
                    }

                    int bodyLength = BinaryPrimitives.ReadInt32LittleEndian(headerBuffer.AsSpan(0, 4));

                    if (bodyLength < 0 || bodyLength > _maxMessageSize)
                    {
                        reason = ClientCloseReasons.ProtocolError;
                        debug = $"Invalid packet size: {bodyLength}";
                        break;
                    }

                    byte[] frame = new byte[HeaderSize + bodyLength];
                    Buffer.BlockCopy(headerBuffer, 0, frame, 0, HeaderSize);

                    if (bodyLength > 0 && !ReadExact(stream, frame, HeaderSize, bodyLength))
                    {
                        reason = ClientCloseReasons.RemoteClosed;
                        debug = "EOF while reading body";
                        break;
                    }

                    if (Volatile.Read(ref _localClosed) != 0) break;

                    _incomingMessages.Enqueue(frame);
                }
            }
            catch (Exception ex) when (Volatile.Read(ref _closed) != 0)
            {
                _ = ex;
                return;
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"[LocalTcpClientTransport] 수신 루프 예외: {ex.GetType().Name}: {ex.Message}");
                reason = ClientCloseReasons.RemoteClosed;
                debug = ex.Message;
            }

            if (Interlocked.Exchange(ref _closed, 1) == 0)
            {
                Volatile.Write(ref _lastCloseReason, reason);
                Volatile.Write(ref _connected, 0);
                CloseSocketsQuietly(abrupt: false);
                EnqueueDisconnectOnce(reason, debug);
            }
        }

        private static bool ReadExact(NetworkStream stream, byte[] buffer, int offset, int count)
        {
            int total = 0;

            while (total < count)
            {
                int read = stream.Read(buffer, offset + total, count - total);
                if (read <= 0) return false;
                total += read;
            }

            return true;
        }

        private void TryFlushAndShutdownSendQuietly()
        {
            try
            {
                _stream?.Flush();
            }
            catch (Exception)
            {
                // 무시
            }

            try
            {
                _client?.Client?.Shutdown(SocketShutdown.Send);
            }
            catch (Exception)
            {
                // 무시
            }
        }

        private void CloseSocketsQuietly(bool abrupt)
        {
            NetworkStream stream = Interlocked.Exchange(ref _stream, null);
            TcpClient client = Interlocked.Exchange(ref _client, null);

            if (abrupt && client != null)
            {
                try
                {
                    client.Client.LingerState = new LingerOption(true, 0);
                }
                catch (Exception)
                {
                    // 이미 닫힌 소켓 무시
                }

                try
                {
                    client.Close();
                }
                catch (Exception)
                {
                    // 이미 닫힌 소켓 무시
                }

                return;
            }

            try
            {
                stream?.Close();
            }
            catch (Exception)
            {
                // 이미 닫힌 스트림 무시
            }

            try
            {
                client?.Close();
            }
            catch (Exception)
            {
                // 이미 닫힌 소켓 무시
            }
        }

        private void EnqueueDisconnectOnce(int reason, string debug)
        {
            if (Interlocked.Exchange(ref _disconnectNotified, 1) != 0) return;

            _disconnectEvents.Enqueue((reason, debug ?? string.Empty));
        }
    }
}
