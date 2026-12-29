using System.Collections.Concurrent;

namespace Server;

/// <summary>
/// 호스트 로컬 플레이어 및 단위 테스트용 인프로세스 루프백 전송 서버.
/// Steam SDR은 자기 자신의 CSteamID로 ConnectP2P를 허용하지 않으므로
/// 호스트 로컬 클라이언트는 이 루프백 경로를 통해 서버와 동일 인터페이스로 통신한다.
/// </summary>
public sealed class LoopbackTransportServer : ITransportServer
{
    public event Action<ITransportConnection>? OnConnected;
    public event Action<ITransportConnection, TransportCloseReason>? OnDisconnected;
    public event Action<ITransportConnection, ReadOnlyMemory<byte>>? OnMessageReceived;

    private readonly ConcurrentDictionary<string, LoopbackServerConnection> _connections = new();
    private readonly ConcurrentQueue<ServerEvent> _events = new();
    private readonly object _stateLock = new(); // Start / TryAttachClient / Stop 상태 전이 직렬화

    private long _nextConnectionSeq;
    private int _running;

    public bool IsRunning => Volatile.Read(ref _running) != 0;

    public void Start()
    {
        lock (_stateLock)
        {
            Interlocked.Exchange(ref _running, 1);
        }
    }

    /// <summary>
    /// 이 루프백 서버에 연결할 수 있는 로컬 클라이언트를 생성한다.
    /// </summary>
    public LoopbackTransportClient CreateClient(ulong localPlatformId = 0)
    {
        return new LoopbackTransportClient(this, localPlatformId);
    }

    public void Poll()
    {
        if (Volatile.Read(ref _running) == 0) return;

        while (_events.TryDequeue(out ServerEvent evt))
        {
            switch (evt.Kind)
            {
                case EventKind.Connected:
                    if (!evt.Connection.IsClosed)
                    {
                        OnConnected?.Invoke(evt.Connection);
                    }

                    break;

                case EventKind.Message:
                    if (!evt.Connection.IsClosed && evt.Payload != null)
                    {
                        OnMessageReceived?.Invoke(evt.Connection, evt.Payload);
                    }

                    break;

                case EventKind.Disconnected:
                    _connections.TryRemove(evt.Connection.ConnectionId, out _);
                    OnDisconnected?.Invoke(evt.Connection, evt.CloseReason);

                    break;
            }
        }
    }

    public void Stop(TransportCloseReason closeReason = TransportCloseReason.HostShutdown, string? debugMessage = null)
    {
        List<LoopbackServerConnection> activeConnections;

        lock (_stateLock)
        {
            if (Interlocked.Exchange(ref _running, 0) == 0) return;

            activeConnections = new List<LoopbackServerConnection>(_connections.Count);

            foreach (var pair in _connections)
            {
                if (_connections.TryRemove(pair.Key, out var connection))
                {
                    activeConnections.Add(connection);
                }
            }
        }

        // 대기 중인 이벤트 큐를 비운 뒤 활성 연결을 일괄 종료한다
        while (_events.TryDequeue(out _))
        {
        }

        for (int i = 0; i < activeConnections.Count; i++)
        {
            LoopbackServerConnection connection = activeConnections[i];

            if (connection.TryClose(closeReason, notifyClient: true, enqueueServerDisconnect: false))
            {
                OnDisconnected?.Invoke(connection, closeReason);
            }
        }
    }

    public void Dispose()
    {
        Stop(TransportCloseReason.HostShutdown, "Loopback transport disposed");
    }

    internal bool TryAttachClient(LoopbackTransportClient client, out LoopbackServerConnection? connection)
    {
        lock (_stateLock)
        {
            if (Volatile.Read(ref _running) == 0)
            {
                connection = null;
                return false;
            }

            long seq = Interlocked.Increment(ref _nextConnectionSeq);
            string connectionId = $"loopback-{seq}";

            connection = new LoopbackServerConnection(this, client, connectionId, client.LocalPlatformId);
            _connections[connectionId] = connection;

            _events.Enqueue(ServerEvent.Connected(connection));

            return true;
        }
    }

    internal void EnqueueServerMessage(LoopbackServerConnection connection, byte[] payload)
    {
        if (Volatile.Read(ref _running) == 0 || connection.IsClosed) return;

        _events.Enqueue(ServerEvent.Message(connection, payload));
    }

    internal void EnqueueServerDisconnect(LoopbackServerConnection connection, TransportCloseReason reason)
    {
        _events.Enqueue(ServerEvent.Disconnected(connection, reason));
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
        public readonly LoopbackServerConnection Connection;
        public readonly byte[]? Payload;
        public readonly TransportCloseReason CloseReason;

        private ServerEvent(EventKind kind, LoopbackServerConnection connection, byte[]? payload, TransportCloseReason closeReason)
        {
            Kind = kind;
            Connection = connection;
            Payload = payload;
            CloseReason = closeReason;
        }

        public static ServerEvent Connected(LoopbackServerConnection connection) => new(EventKind.Connected, connection, null, TransportCloseReason.Normal);
        public static ServerEvent Message(LoopbackServerConnection connection, byte[] payload) => new(EventKind.Message, connection, payload, TransportCloseReason.Normal);
        public static ServerEvent Disconnected(LoopbackServerConnection connection, TransportCloseReason reason) => new(EventKind.Disconnected, connection, null, reason);
    }
}

/// <summary>
/// LoopbackTransportServer 측 단일 연결 구현
/// </summary>
public sealed class LoopbackServerConnection : ITransportConnection
{
    public string ConnectionId { get; }
    public ulong RemotePlatformId { get; }
    public bool IsLocalLoopback => true;
    public bool IsClosed => Volatile.Read(ref _closed) != 0;

    private readonly LoopbackTransportServer _server;
    private readonly LoopbackTransportClient _client;
    private int _closed;

    internal LoopbackServerConnection(
        LoopbackTransportServer server,
        LoopbackTransportClient client,
        string connectionId,
        ulong remotePlatformId)
    {
        _server = server;
        _client = client;
        ConnectionId = connectionId;
        RemotePlatformId = remotePlatformId;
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

        if (IsClosed || payload.IsEmpty) return default;

        // 호출자 버퍼(PacketBatch/PacketFrameWriter 등) 재사용과 무관하게 소유 복사본을 큐에 넣는다
        _client.EnqueueClientMessage(this, payload.ToArray());

        return default;
    }

    public ValueTask CloseAsync(
        TransportCloseReason reason = TransportCloseReason.Normal,
        string? debugMessage = null)
    {
        TryClose(reason, notifyClient: true, enqueueServerDisconnect: true);

        return default;
    }

    internal bool TryClose(TransportCloseReason reason, bool notifyClient, bool enqueueServerDisconnect)
    {
        if (Interlocked.Exchange(ref _closed, 1) != 0) return false;

        if (notifyClient)
        {
            _client.NotifyDisconnectedFromServer(this, reason);
        }

        if (enqueueServerDisconnect)
        {
            _server.EnqueueServerDisconnect(this, reason);
        }

        return true;
    }
}

/// <summary>
/// LoopbackTransportServer에 접속하는 호스트 로컬 클라이언트 구현.
/// 재접속 시나리오를 포함해 CloseAsync 후 다시 Connect할 수 있다.
/// </summary>
public sealed class LoopbackTransportClient : ITransportClient
{
    public bool IsConnected => _activeConnection != null && !_activeConnection.IsClosed;
    public bool IsLocalLoopback => true;
    public ulong LocalPlatformId { get; }

    public event Action? OnConnected;
    public event Action<TransportCloseReason>? OnDisconnected;
    public event Action<ReadOnlyMemory<byte>>? OnMessageReceived;

    private readonly LoopbackTransportServer _server;
    private readonly ConcurrentQueue<ClientEvent> _events = new();
    private readonly object _connectLock = new();

    private LoopbackServerConnection? _activeConnection;

    internal LoopbackTransportClient(LoopbackTransportServer server, ulong localPlatformId)
    {
        _server = server;
        LocalPlatformId = localPlatformId;
    }

    public void Connect()
    {
        LoopbackServerConnection? previous = null;

        lock (_connectLock)
        {
            previous = _activeConnection;
            _activeConnection = null;

            if (!_server.TryAttachClient(this, out var connection) || connection == null)
            {
                throw new InvalidOperationException("루프백 서버가 실행 중이 아닙니다.");
            }

            _activeConnection = connection;
            _events.Enqueue(ClientEvent.Connected(connection));
        }

        // 이전 연결이 남아 있으면 서버 측에 정상적으로 정리 통지한다
        previous?.TryClose(TransportCloseReason.PeerClosed, notifyClient: false, enqueueServerDisconnect: true);
    }

    public void Poll()
    {
        while (_events.TryDequeue(out ClientEvent evt))
        {
            switch (evt.Kind)
            {
                case EventKind.Connected:
                    if (ReferenceEquals(_activeConnection, evt.Connection))
                    {
                        OnConnected?.Invoke();
                    }

                    break;

                case EventKind.Message:
                    if (ReferenceEquals(_activeConnection, evt.Connection) && evt.Payload != null)
                    {
                        OnMessageReceived?.Invoke(evt.Payload);
                    }

                    break;

                case EventKind.Disconnected:
                    OnDisconnected?.Invoke(evt.CloseReason);

                    break;
            }
        }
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

        LoopbackServerConnection? connection = _activeConnection;

        if (connection == null || connection.IsClosed || payload.IsEmpty) return default;

        _server.EnqueueServerMessage(connection, payload.ToArray());

        return default;
    }

    public ValueTask CloseAsync(
        TransportCloseReason reason = TransportCloseReason.Normal,
        string? debugMessage = null)
    {
        LoopbackServerConnection? connection;

        lock (_connectLock)
        {
            connection = _activeConnection;
            _activeConnection = null;
        }

        if (connection != null && connection.TryClose(TransportCloseReason.PeerClosed, notifyClient: false, enqueueServerDisconnect: true))
        {
            _events.Enqueue(ClientEvent.Disconnected(connection, reason));
        }

        return default;
    }

    public void Dispose()
    {
        _ = CloseAsync(TransportCloseReason.LocalClosing, "Loopback client disposed");
    }

    internal void EnqueueClientMessage(LoopbackServerConnection connection, byte[] payload)
    {
        if (!ReferenceEquals(_activeConnection, connection) || connection.IsClosed) return;

        _events.Enqueue(ClientEvent.Message(connection, payload));
    }

    internal void NotifyDisconnectedFromServer(LoopbackServerConnection connection, TransportCloseReason reason)
    {
        bool matched;

        lock (_connectLock)
        {
            matched = ReferenceEquals(_activeConnection, connection);

            if (matched)
            {
                _activeConnection = null;
            }
        }

        if (matched)
        {
            _events.Enqueue(ClientEvent.Disconnected(connection, reason));
        }
    }

    private enum EventKind
    {
        Connected,
        Message,
        Disconnected,
    }

    private readonly struct ClientEvent
    {
        public readonly EventKind Kind;
        public readonly LoopbackServerConnection Connection;
        public readonly byte[]? Payload;
        public readonly TransportCloseReason CloseReason;

        private ClientEvent(EventKind kind, LoopbackServerConnection connection, byte[]? payload, TransportCloseReason closeReason)
        {
            Kind = kind;
            Connection = connection;
            Payload = payload;
            CloseReason = closeReason;
        }

        public static ClientEvent Connected(LoopbackServerConnection connection) => new(EventKind.Connected, connection, null, TransportCloseReason.Normal);
        public static ClientEvent Message(LoopbackServerConnection connection, byte[] payload) => new(EventKind.Message, connection, payload, TransportCloseReason.Normal);
        public static ClientEvent Disconnected(LoopbackServerConnection connection, TransportCloseReason reason) => new(EventKind.Disconnected, connection, null, reason);
    }
}
