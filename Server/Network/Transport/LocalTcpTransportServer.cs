using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;

namespace Server;

/// <summary>
/// 로컬 다중 클라이언트 개발 테스트 전용 TCP 전송 서버 (127.0.0.1 기본 포트 4040).
/// <para/> 순수 .NET System.Net.Sockets(TcpListener/TcpClient)만 사용하며,
/// SteamP2PTransportServer / LoopbackTransportServer와 동일하게 백그라운드 수신 스레드가
/// 불변 이벤트를 ConcurrentQueue에 적재하고 서버 펌프 스레드가 Poll()에서 드레인한다.
/// </summary>
public sealed class LocalTcpTransportServer : ITransportServer
{
    public const int DefaultPort = 4040;
    public const string DefaultBindAddress = "127.0.0.1";
    public const int DefaultMaxConnections = 8;

    public event Action<ITransportConnection>? OnConnected;
    public event Action<ITransportConnection, TransportCloseReason>? OnDisconnected;
    public event Action<ITransportConnection, ReadOnlyMemory<byte>>? OnMessageReceived;

    public int BoundPort => Volatile.Read(ref _boundPort);
    public int ConnectionCount => _connections.Count;
    public int MaxConnections => _maxConnections;
    public bool IsRunning => Volatile.Read(ref _running) != 0;

    private readonly IPAddress _bindAddress;
    private readonly int _requestedPort;
    private readonly int _maxConnections;
    private readonly int _maxPacketSize;

    private readonly ConcurrentDictionary<string, LocalTcpConnection> _connections = new();
    private readonly ConcurrentQueue<ServerEvent> _events = new();
    private readonly object _stateLock = new(); // Start / 수락 / Stop 상태 전이 직렬화

    private TcpListener? _listener;
    private Thread? _acceptThread;
    private long _nextConnectionSeq;
    private int _boundPort;
    private int _running;
    private int _disposed;

    public LocalTcpTransportServer(
        int port = DefaultPort,
        int maxConnections = DefaultMaxConnections,
        int maxPacketSize = PacketFrameParser.DefaultMaxPacketSize,
        string? bindAddress = DefaultBindAddress)
    {
        if (port < 0 || port > 65535)
        {
            throw new ArgumentOutOfRangeException(nameof(port), port, "포트는 0..65535 범위여야 합니다.");
        }

        if (maxConnections < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxConnections), maxConnections, "최대 연결 수는 0 이상이어야 합니다.");
        }

        if (maxPacketSize < PacketFrameParser.HeaderSize)
        {
            throw new ArgumentOutOfRangeException(
                nameof(maxPacketSize),
                maxPacketSize,
                $"최대 패킷 크기는 {PacketFrameParser.HeaderSize}바이트 이상이어야 합니다.");
        }

        if (string.IsNullOrWhiteSpace(bindAddress))
        {
            _bindAddress = IPAddress.Loopback;
        }
        else if (!IPAddress.TryParse(bindAddress.Trim(), out IPAddress? parsed))
        {
            throw new ArgumentException($"유효하지 않은 바인드 IP 주소입니다: {bindAddress}", nameof(bindAddress));
        }
        else
        {
            _bindAddress = parsed;
        }

        _requestedPort = port;
        _maxConnections = maxConnections;
        _maxPacketSize = maxPacketSize;
    }

    public void Start()
    {
        lock (_stateLock)
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                throw new ObjectDisposedException(nameof(LocalTcpTransportServer));
            }

            if (Interlocked.Exchange(ref _running, 1) != 0) return;

            TcpListener listener = new(_bindAddress, _requestedPort);

            try
            {
                // Windows의 SO_REUSEADDR는 동일 포트 이중 바인드를 허용하므로 비-Windows OS에서만 사용한다
                if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
                {
                    listener.Server.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
                }

                listener.Start();

                int boundPort = ((IPEndPoint)listener.LocalEndpoint).Port;
                Volatile.Write(ref _boundPort, boundPort);
                _listener = listener;

                _acceptThread = new Thread(AcceptLoop)
                {
                    IsBackground = true,
                    Name = $"local-tcp-accept-{boundPort}",
                };

                _acceptThread.Start(listener);

                Console.WriteLine($"[LocalTcpTransport] started: {_bindAddress}:{boundPort}, maxConnections={_maxConnections}");
            }
            catch
            {
                Interlocked.Exchange(ref _running, 0);
                Volatile.Write(ref _boundPort, 0);
                _listener = null;

                try
                {
                    listener.Stop();
                }
                catch (Exception)
                {
                    // 시작 실패 롤백 중 정리 예외는 무시한다
                }

                throw;
            }
        }
    }

    public void Poll()
    {
        if (Volatile.Read(ref _running) == 0) return;

        while (_events.TryDequeue(out ServerEvent evt))
        {
            switch (evt.Kind)
            {
                case EventKind.Connected:
                    if (!evt.Connection.IsLocallyClosed)
                    {
                        OnConnected?.Invoke(evt.Connection);
                    }

                    break;

                case EventKind.Message:
                    // 원격 EOF 직전 수신된 잔여 프레임도 유실 없이 전달한다 (로컬 강제 종료 시에만 건너뛴다)
                    if (!evt.Connection.IsLocallyClosed && evt.Payload != null)
                    {
                        OnMessageReceived?.Invoke(evt.Connection, evt.Payload);
                    }

                    break;

                case EventKind.Disconnected:
                    evt.Connection.MarkDisconnected();
                    _connections.TryRemove(evt.Connection.ConnectionId, out _);
                    OnDisconnected?.Invoke(evt.Connection, evt.CloseReason);

                    break;
            }
        }
    }

    public void Stop(TransportCloseReason closeReason = TransportCloseReason.HostShutdown, string? debugMessage = null)
    {
        TcpListener? listener;
        Thread? acceptThread;
        List<LocalTcpConnection> activeConnections;

        lock (_stateLock)
        {
            if (Interlocked.Exchange(ref _running, 0) == 0) return;

            listener = _listener;
            _listener = null;

            acceptThread = _acceptThread;
            _acceptThread = null;

            Volatile.Write(ref _boundPort, 0);

            activeConnections = new List<LocalTcpConnection>(_connections.Count);

            foreach (var pair in _connections)
            {
                if (_connections.TryRemove(pair.Key, out var connection))
                {
                    activeConnections.Add(connection);
                }
            }
        }

        // 1) 리스너를 먼저 중지해 AcceptTcpClient 블로킹을 즉시 해제하고 포트 점유를 반환한다
        if (listener != null)
        {
            try
            {
                listener.Stop();
            }
            catch (Exception ex)
            {
                ServerLog.Guarded("[LocalTcpTransport] listener stop error:", ex);
            }
        }

        // 2) 대기 중이던 큐 이벤트를 비운다
        while (_events.TryDequeue(out _))
        {
        }

        // 3) 활성 연결을 일괄 종료해 수신 스레드 블로킹을 해제하고 종료 이벤트를 통지한다
        for (int i = 0; i < activeConnections.Count; i++)
        {
            LocalTcpConnection connection = activeConnections[i];

            if (connection.TryCloseSocket(isLocalClose: true))
            {
                OnDisconnected?.Invoke(connection, closeReason);
            }
        }

        // 4) 백그라운드 스레드 회수 (재시작 시 포트/리소스 잔류 방지)
        JoinThreadSafely(acceptThread, 1000);

        for (int i = 0; i < activeConnections.Count; i++)
        {
            JoinThreadSafely(activeConnections[i].ReceiveThread, 500);
        }

        // Stop 경합으로 뒤늦게 적재된 잔여 이벤트 비우기
        while (_events.TryDequeue(out _))
        {
        }

        Console.WriteLine($"[LocalTcpTransport] stopped: reason={closeReason}");
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;

        Stop(TransportCloseReason.HostShutdown, "Local TCP transport disposed");
    }

    private void EnqueueDisconnect(LocalTcpConnection connection, TransportCloseReason reason)
    {
        _connections.TryRemove(connection.ConnectionId, out _);

        if (Volatile.Read(ref _running) == 0) return;

        _events.Enqueue(ServerEvent.Disconnected(connection, reason));
    }

    private void AcceptLoop(object? state)
    {
        TcpListener listener = (TcpListener)state!;

        while (Volatile.Read(ref _running) != 0)
        {
            TcpClient client;

            try
            {
                client = listener.AcceptTcpClient();
            }
            catch (SocketException) when (Volatile.Read(ref _running) == 0)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch (InvalidOperationException)
            {
                break;
            }
            catch (Exception ex)
            {
                if (Volatile.Read(ref _running) == 0) break;

                ServerLog.Guarded("[LocalTcpTransport] accept error:", ex);
                continue;
            }

            HandleAcceptedClient(client);
        }
    }

    private void HandleAcceptedClient(TcpClient client)
    {
        try
        {
            client.NoDelay = true;
        }
        catch (Exception)
        {
            // 소켓 옵션 설정 실패는 즉시 닫기 경로로 보낸다
            CloseClientQuietly(client);
            return;
        }

        LocalTcpConnection? connection = null;

        lock (_stateLock)
        {
            // _maxConnections == 0이면 원격 접속을 엄격히 차단한다.
            // _maxConnections > 0이면 반열림(half-open) 소켓 정리 전 재접속 세션 인수를 허용하기 위해 +1 임시 여유를 둔다
            // (신규 비재접속 플레이어의 인원 제한은 Room.IsEnable()이 MaxPlayers 기준으로 엄격히 적용한다).
            int acceptCap = _maxConnections == 0 ? 0 : _maxConnections + 1;

            if (Volatile.Read(ref _running) == 0 || acceptCap == 0 || _connections.Count >= acceptCap)
            {
                Console.WriteLine($"[LocalTcpTransport] reject connection (running={IsRunning}, count={_connections.Count}, max={_maxConnections}, cap={acceptCap})");
                CloseClientQuietly(client);
                return;
            }

            NetworkStream stream;

            try
            {
                stream = client.GetStream();
            }
            catch (Exception)
            {
                CloseClientQuietly(client);
                return;
            }

            long seq = Interlocked.Increment(ref _nextConnectionSeq);
            string connectionId = $"tcp-{seq}";

            connection = new LocalTcpConnection(this, client, stream, connectionId);

            if (!_connections.TryAdd(connectionId, connection))
            {
                connection.TryCloseSocket(isLocalClose: true);
                return;
            }

            _events.Enqueue(ServerEvent.Connected(connection));

            Thread receiveThread = new(ReceiveLoop)
            {
                IsBackground = true,
                Name = $"local-tcp-recv-{seq}",
            };

            connection.ReceiveThread = receiveThread;
            receiveThread.Start(connection);
        }
    }

    private void ReceiveLoop(object? state)
    {
        LocalTcpConnection connection = (LocalTcpConnection)state!;
        NetworkStream stream = connection.Stream;
        byte[] headerBuffer = new byte[PacketFrameParser.HeaderSize];
        TransportCloseReason disconnectReason = TransportCloseReason.PeerClosed;

        try
        {
            while (Volatile.Read(ref _running) != 0 && !connection.IsSocketClosed)
            {
                if (!ReadExact(stream, headerBuffer, 0, PacketFrameParser.HeaderSize))
                {
                    disconnectReason = TransportCloseReason.PeerClosed;
                    break;
                }

                int bodyLength = BinaryPrimitives.ReadInt32LittleEndian(headerBuffer.AsSpan(0, 4));

                if (bodyLength < 0 || bodyLength > _maxPacketSize)
                {
                    Console.WriteLine($"[LocalTcpTransport] invalid packet length: conn={connection.ConnectionId}, bodyLength={bodyLength}");
                    disconnectReason = TransportCloseReason.ProtocolError;
                    break;
                }

                byte[] frame = new byte[PacketFrameParser.HeaderSize + bodyLength];
                Buffer.BlockCopy(headerBuffer, 0, frame, 0, PacketFrameParser.HeaderSize);

                if (bodyLength > 0 && !ReadExact(stream, frame, PacketFrameParser.HeaderSize, bodyLength))
                {
                    disconnectReason = TransportCloseReason.PeerClosed;
                    break;
                }

                if (Volatile.Read(ref _running) == 0 || connection.IsSocketClosed) break;

                _events.Enqueue(ServerEvent.Message(connection, frame));
            }
        }
        catch (IOException)
        {
            disconnectReason = TransportCloseReason.PeerClosed;
        }
        catch (SocketException)
        {
            disconnectReason = TransportCloseReason.PeerClosed;
        }
        catch (ObjectDisposedException)
        {
            disconnectReason = TransportCloseReason.PeerClosed;
        }
        catch (Exception ex)
        {
            if (Volatile.Read(ref _running) != 0 && !connection.IsSocketClosed)
            {
                ServerLog.Guarded($"[LocalTcpTransport] receive error: conn={connection.ConnectionId}", ex);
            }

            disconnectReason = TransportCloseReason.ProtocolError;
        }

        if (connection.TryCloseSocket(isLocalClose: false))
        {
            EnqueueDisconnect(connection, disconnectReason);
        }
    }

    private static bool ReadExact(NetworkStream stream, byte[] buffer, int offset, int count)
    {
        int totalRead = 0;

        while (totalRead < count)
        {
            int bytesRead = stream.Read(buffer, offset + totalRead, count - totalRead);

            if (bytesRead <= 0) return false;

            totalRead += bytesRead;
        }

        return true;
    }

    private static void CloseClientQuietly(TcpClient client)
    {
        try
        {
            client.Close();
        }
        catch (Exception)
        {
            // 닫기 중 예외는 무시한다
        }
    }

    private static void JoinThreadSafely(Thread? thread, int timeoutMs)
    {
        if (thread == null || ReferenceEquals(Thread.CurrentThread, thread)) return;

        try
        {
            if (thread.IsAlive)
            {
                thread.Join(timeoutMs);
            }
        }
        catch (Exception)
        {
            // 종료 합류 중 예외는 무시한다
        }
    }

    private enum EventKind
    {
        Connected,
        Message,
        Disconnected,
    }

    private readonly struct ServerEvent
    {
        public readonly EventKind Kind;
        public readonly LocalTcpConnection Connection;
        public readonly byte[]? Payload;
        public readonly TransportCloseReason CloseReason;

        private ServerEvent(EventKind kind, LocalTcpConnection connection, byte[]? payload, TransportCloseReason closeReason)
        {
            Kind = kind;
            Connection = connection;
            Payload = payload;
            CloseReason = closeReason;
        }

        public static ServerEvent Connected(LocalTcpConnection connection) => new(EventKind.Connected, connection, null, TransportCloseReason.Normal);
        public static ServerEvent Message(LocalTcpConnection connection, byte[] payload) => new(EventKind.Message, connection, payload, TransportCloseReason.Normal);
        public static ServerEvent Disconnected(LocalTcpConnection connection, TransportCloseReason reason) => new(EventKind.Disconnected, connection, null, reason);
    }

    /// <summary>
    /// LocalTcpTransportServer 측 단일 원격 피어 연결 구현
    /// </summary>
    private sealed class LocalTcpConnection : ITransportConnection
    {
        public string ConnectionId { get; }
        public ulong RemotePlatformId => 0;
        public bool IsLocalLoopback => false;
        // 원격 EOF 직전 큐에 쌓인 프레임이 Poll()에서 정상 처리되도록 논리 종료와 소켓 종료를 분리한다
        public bool IsClosed => Volatile.Read(ref _logicalClosed) != 0;
        internal bool IsSocketClosed => Volatile.Read(ref _socketClosed) != 0;
        internal bool IsLocallyClosed => Volatile.Read(ref _localClosed) != 0;

        internal NetworkStream Stream => _stream;
        internal Thread? ReceiveThread { get; set; }

        private readonly LocalTcpTransportServer _server;
        private readonly TcpClient _client;
        private readonly NetworkStream _stream;
        private readonly object _sendLock = new();

        private int _socketClosed;
        private int _logicalClosed;
        private int _localClosed;

        internal LocalTcpConnection(
            LocalTcpTransportServer server,
            TcpClient client,
            NetworkStream stream,
            string connectionId)
        {
            _server = server;
            _client = client;
            _stream = stream;
            ConnectionId = connectionId;
        }

        public ValueTask SendAsync(
            ReadOnlyMemory<byte> payload,
            TransportSendMode mode = TransportSendMode.ReliableNoNagle,
            CancellationToken cancellationToken = default)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                return new ValueTask(Task.FromCanceled(cancellationToken));
            }

            if (IsSocketClosed || payload.IsEmpty) return default;

            try
            {
                lock (_sendLock)
                {
                    if (Volatile.Read(ref _socketClosed) != 0) return default;

                    if (MemoryMarshal.TryGetArray(payload, out ArraySegment<byte> segment) && segment.Array != null)
                    {
                        _stream.Write(segment.Array, segment.Offset, segment.Count);
                    }
                    else
                    {
                        byte[] copy = payload.ToArray();
                        _stream.Write(copy, 0, copy.Length);
                    }
                }
            }
            catch (Exception ex)
            {
                if (TryCloseSocket(isLocalClose: false))
                {
                    _server.EnqueueDisconnect(this, TransportCloseReason.PeerClosed);
                }

                throw new InvalidOperationException($"Local TCP send failed: conn={ConnectionId}", ex);
            }

            return default;
        }

        public ValueTask CloseAsync(
            TransportCloseReason reason = TransportCloseReason.Normal,
            string? debugMessage = null)
        {
            if (TryCloseSocket(isLocalClose: true))
            {
                _server.EnqueueDisconnect(this, reason);
            }

            return default;
        }

        internal void MarkDisconnected()
        {
            Volatile.Write(ref _logicalClosed, 1);
        }

        internal bool TryCloseSocket(bool isLocalClose)
        {
            if (isLocalClose)
            {
                Volatile.Write(ref _localClosed, 1);
                Volatile.Write(ref _logicalClosed, 1);
            }

            if (Interlocked.Exchange(ref _socketClosed, 1) != 0) return false;

            try
            {
                _stream.Close();
            }
            catch (Exception)
            {
                // 이미 닫힌 스트림은 무시한다
            }

            try
            {
                _client.Close();
            }
            catch (Exception)
            {
                // 이미 닫힌 소켓은 무시한다
            }

            return true;
        }
    }
}
