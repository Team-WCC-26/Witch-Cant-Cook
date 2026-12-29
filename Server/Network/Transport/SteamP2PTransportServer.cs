using System.Collections.Concurrent;

namespace Server;

/// <summary>
/// Steam ISteamNetworkingSockets(SDR P2P) 기반 원격 전송 서버.
/// <para/> 스레딩 규칙:
/// - OnConnectionStatusChanged는 Unity 메인 스레드(SteamAPI.RunCallbacks)에서 호출되므로
///   어떠한 앱 락도 잡지 않고 불변 이벤트를 ConcurrentQueue에 넣기만 한다.
/// - Poll은 서버 전용 펌프 스레드에서 호출되어 수명주기 큐 드레인 + PollGroup 메시지 수신을 수행한다.
/// - CloseConnection은 연결별 원자 플래그로 최대 1회만 호출되도록 보장한다.
/// </summary>
public sealed class SteamP2PTransportServer : ITransportServer
{
    // Steam SDR 단일 메시지 크기 상한 (512 KiB)
    public const int MaxMessageSize = 512 * 1024;
    public const int DefaultVirtualPort = 0;
    public const int DefaultMaxConnections = 8;
    public const int DefaultReceiveBatchSize = 64;
    private const int MaxReceiveBatchesPerPoll = 16;

    public event Action<ITransportConnection>? OnConnected;
    public event Action<ITransportConnection, TransportCloseReason>? OnDisconnected;
    public event Action<ITransportConnection, ReadOnlyMemory<byte>>? OnMessageReceived;

    public uint ListenSocketHandle => (uint)Interlocked.Read(ref _listenSocket);
    public uint PollGroupHandle => (uint)Interlocked.Read(ref _pollGroup);
    public int ConnectionCount => _connections.Count;
    public int MaxConnections => _maxConnections;

    private readonly ISteamNetworkingSocketsApi _api;
    private readonly int _virtualPort;
    private readonly int _maxConnections;
    private readonly SteamReceivedMessage[] _receiveBuffer;

    private readonly ConcurrentDictionary<uint, SteamP2PConnection> _connections = new();
    private readonly ConcurrentQueue<SteamConnectionStatusChangedEvent> _lifecycleQueue = new();
    private readonly ConcurrentQueue<(SteamP2PConnection Connection, TransportCloseReason Reason)> _localDisconnectQueue = new();
    private readonly HashSet<uint> _closedBeforeAccept = new(); // 펌프 스레드/Stop 전용: 수락 전 거절·실패로 닫은 핸들 이중 CloseConnection 방지

    private long _listenSocket;
    private long _pollGroup;
    private int _running;
    private int _disposed;

    public SteamP2PTransportServer(
        ISteamNetworkingSocketsApi api,
        int virtualPort = DefaultVirtualPort,
        int maxConnections = DefaultMaxConnections,
        int receiveBatchSize = DefaultReceiveBatchSize)
    {
        _api = api ?? throw new ArgumentNullException(nameof(api));

        if (maxConnections < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxConnections), "최대 연결 수는 0 이상이어야 합니다.");
        }

        if (receiveBatchSize <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(receiveBatchSize), "수신 배치 크기는 1 이상이어야 합니다.");
        }

        _virtualPort = virtualPort;
        _maxConnections = maxConnections;
        _receiveBuffer = new SteamReceivedMessage[receiveBatchSize];
    }

    public void Start()
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            throw new ObjectDisposedException(nameof(SteamP2PTransportServer));
        }

        if (Interlocked.Exchange(ref _running, 1) != 0) return;

        uint listenSocket = _api.CreateListenSocketP2P(_virtualPort);

        if (listenSocket == ISteamNetworkingSocketsApi.InvalidHandle)
        {
            Interlocked.Exchange(ref _running, 0);
            throw new InvalidOperationException($"Steam CreateListenSocketP2P 실패 (virtualPort={_virtualPort})");
        }

        uint pollGroup = _api.CreatePollGroup();

        if (pollGroup == ISteamNetworkingSocketsApi.InvalidHandle)
        {
            _api.CloseListenSocket(listenSocket);
            Interlocked.Exchange(ref _running, 0);
            throw new InvalidOperationException("Steam CreatePollGroup 실패");
        }

        Interlocked.Exchange(ref _listenSocket, listenSocket);
        Interlocked.Exchange(ref _pollGroup, pollGroup);

        Console.WriteLine($"[SteamP2PTransport] started: virtualPort={_virtualPort}, listenSocket={listenSocket}, pollGroup={pollGroup}, maxConnections={_maxConnections}");
    }

    /// <summary>
    /// SteamNetConnectionStatusChangedCallback_t 수신 진입점.
    /// Unity 메인 스레드(SteamAPI.RunCallbacks)에서 안전하게 호출할 수 있도록 락 없이 큐에 적재한다.
    /// </summary>
    public void OnConnectionStatusChanged(SteamConnectionStatusChangedEvent statusEvent)
    {
        _lifecycleQueue.Enqueue(statusEvent);
    }

    public void Poll()
    {
        if (Volatile.Read(ref _running) == 0) return;

        DrainLocalDisconnects();
        DrainLifecycleEvents();
        DrainMessages();
    }

    public void Stop(TransportCloseReason closeReason = TransportCloseReason.HostShutdown, string? debugMessage = null)
    {
        if (Interlocked.Exchange(ref _running, 0) == 0) return;

        // 이미 로컬 종료 요청된 연결의 Disconnected 이벤트를 먼저 비운다
        DrainLocalDisconnects();

        bool enableLinger = closeReason == TransportCloseReason.HostShutdown;

        // 남은 모든 원격 피어를 flush 후 HostShutdown(1001) 등으로 닫는다
        foreach (var pair in _connections)
        {
            if (_connections.TryRemove(pair.Key, out var connection))
            {
                if (connection.TryFlushAndCloseNative((int)closeReason, debugMessage, enableLinger))
                {
                    OnDisconnected?.Invoke(connection, closeReason);
                }
            }
        }

        // 종료 직전 경합으로 적재된 로컬 종료 이벤트까지 마저 비운다
        DrainLocalDisconnects();

        // 중지 시점에 대기 중이던 Connecting 핸들이 있으면 중복 없이 1회만 정리한다
        uint listenSocket = (uint)Interlocked.Exchange(ref _listenSocket, ISteamNetworkingSocketsApi.InvalidHandle);
        uint pollGroup = (uint)Interlocked.Exchange(ref _pollGroup, ISteamNetworkingSocketsApi.InvalidHandle);

        while (_lifecycleQueue.TryDequeue(out SteamConnectionStatusChangedEvent evt))
        {
            if (listenSocket != ISteamNetworkingSocketsApi.InvalidHandle
                && evt.ListenSocketHandle == listenSocket
                && evt.State == SteamConnectionState.Connecting)
            {
                ClosePreAcceptHandleOnce(evt.ConnectionHandle, (int)closeReason, debugMessage);
            }
        }

        _closedBeforeAccept.Clear();

        if (pollGroup != ISteamNetworkingSocketsApi.InvalidHandle)
        {
            _api.DestroyPollGroup(pollGroup);
        }

        if (listenSocket != ISteamNetworkingSocketsApi.InvalidHandle)
        {
            _api.CloseListenSocket(listenSocket);
        }

        Console.WriteLine($"[SteamP2PTransport] stopped: reason={closeReason}");
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;

        Stop(TransportCloseReason.HostShutdown, "Steam transport disposed");
    }

    internal void EnqueueLocalDisconnect(SteamP2PConnection connection, TransportCloseReason reason)
    {
        _localDisconnectQueue.Enqueue((connection, reason));
    }

    private void DrainLocalDisconnects()
    {
        while (_localDisconnectQueue.TryDequeue(out var item))
        {
            _connections.TryRemove(item.Connection.Handle, out _);

            // 핸드셰이크 완료 전에 로컬에서 닫힌 연결은 뒤늦은 ClosedByPeer(OldState=Connecting)에서 중복 CloseConnection을 막는다
            if (!item.Connection.IsHandshakeCompleted)
            {
                if (_closedBeforeAccept.Count >= 1024)
                {
                    _closedBeforeAccept.Clear();
                }

                _closedBeforeAccept.Add(item.Connection.Handle);
            }

            OnDisconnected?.Invoke(item.Connection, item.Reason);
        }
    }

    private void DrainLifecycleEvents()
    {
        uint listenSocket = (uint)Interlocked.Read(ref _listenSocket);
        uint pollGroup = (uint)Interlocked.Read(ref _pollGroup);

        while (_lifecycleQueue.TryDequeue(out SteamConnectionStatusChangedEvent evt))
        {
            switch (evt.State)
            {
                case SteamConnectionState.Connecting:
                    HandleConnecting(evt, listenSocket, pollGroup);
                    break;

                case SteamConnectionState.Connected:
                    if (_connections.TryGetValue(evt.ConnectionHandle, out var activeConn))
                    {
                        activeConn.MarkConnected();
                    }

                    break;

                case SteamConnectionState.ClosedByPeer:
                case SteamConnectionState.ProblemDetectedLocally:
                    HandleRemoteClosed(evt, listenSocket);
                    break;
            }
        }
    }

    private void HandleConnecting(SteamConnectionStatusChangedEvent evt, uint listenSocket, uint pollGroup)
    {
        // 현재 서버의 리슨 소켓으로 들어온 인바운드 연결만 처리한다 (호스트의 아웃바운드 연결 무시)
        if (listenSocket == ISteamNetworkingSocketsApi.InvalidHandle || evt.ListenSocketHandle != listenSocket) return;

        if (Volatile.Read(ref _running) == 0)
        {
            ClosePreAcceptHandleOnce(evt.ConnectionHandle, (int)TransportCloseReason.HostShutdown, "Host shutdown");
            return;
        }

        if (_maxConnections == 0 || (_connections.Count >= _maxConnections && !IsReconnectTakeoverCandidate(evt.RemoteSteamId)))
        {
            Console.WriteLine($"[SteamP2PTransport] reject connection (server full): handle={evt.ConnectionHandle}, steamId={evt.RemoteSteamId}");
            ClosePreAcceptHandleOnce(evt.ConnectionHandle, (int)TransportCloseReason.ServerFull, "Server full");
            return;
        }

        if (!_api.AcceptConnection(evt.ConnectionHandle))
        {
            Console.WriteLine($"[SteamP2PTransport] AcceptConnection failed: handle={evt.ConnectionHandle}, steamId={evt.RemoteSteamId}");
            ClosePreAcceptHandleOnce(evt.ConnectionHandle, (int)TransportCloseReason.ProtocolError, "Accept failed");
            return;
        }

        if (!_api.SetConnectionPollGroup(evt.ConnectionHandle, pollGroup))
        {
            Console.WriteLine($"[SteamP2PTransport] SetConnectionPollGroup failed: handle={evt.ConnectionHandle}, steamId={evt.RemoteSteamId}");
            ClosePreAcceptHandleOnce(evt.ConnectionHandle, (int)TransportCloseReason.ProtocolError, "PollGroup assignment failed");
            return;
        }

        SteamP2PConnection connection = new(this, _api, evt.ConnectionHandle, evt.RemoteSteamId);

        if (!_connections.TryAdd(evt.ConnectionHandle, connection))
        {
            ClosePreAcceptHandleOnce(evt.ConnectionHandle, (int)TransportCloseReason.ProtocolError, "Duplicate handle");
            return;
        }

        OnConnected?.Invoke(connection);
    }

    private void HandleRemoteClosed(SteamConnectionStatusChangedEvent evt, uint listenSocket)
    {
        TransportCloseReason closeReason = MapRemoteCloseReason(evt);

        if (_connections.TryGetValue(evt.ConnectionHandle, out var connection))
        {
            // 네이티브 핸들은 원자 플래그로 최대 1회만 해제한다
            // (이미 로컬 CloseAsync가 해제했다면 중복 CloseConnection/OnDisconnected를 막는다)
            if (connection.TryCloseNative(0, null, false))
            {
                _connections.TryRemove(evt.ConnectionHandle, out _);
                OnDisconnected?.Invoke(connection, closeReason);
            }

            return;
        }

        // 수락 전 거절/실패로 이미 닫은 핸들이면 중복 CloseConnection을 호출하지 않는다
        if (_closedBeforeAccept.Remove(evt.ConnectionHandle)) return;

        // 아직 수락 전(Connecting 단계 등)에 상대가 끊은 경우에도 네이티브 핸들을 최대 1회만 해제해 누수를 방지한다
        if (listenSocket != ISteamNetworkingSocketsApi.InvalidHandle
            && evt.ListenSocketHandle == listenSocket
            && evt.OldState == SteamConnectionState.Connecting)
        {
            ClosePreAcceptHandleOnce(evt.ConnectionHandle, 0, null);
        }
    }

    // 만원 상태에서 기존 접속 피어가 SDR 타임아웃 전에 재접속(세션 인수)하는 경우 1건에 한해 허용한다
    private bool IsReconnectTakeoverCandidate(ulong remoteSteamId)
    {
        if (remoteSteamId == 0) return false;

        int existingForPeer = 0;

        foreach (var conn in _connections.Values)
        {
            if (conn.RemotePlatformId == remoteSteamId)
            {
                existingForPeer++;

                // 동일 SteamID가 이미 2개 이상 소켓을 점유 중이면 남용 방지를 위해 거절한다
                if (existingForPeer >= 2) return false;
            }
        }

        return existingForPeer == 1;
    }

    // 수락 전 단계의 네이티브 핸들을 최대 1회만 닫는다 (펌프 스레드/Stop 전용)
    private void ClosePreAcceptHandleOnce(uint handle, int reason, string? debugMessage)
    {
        if (handle == ISteamNetworkingSocketsApi.InvalidHandle) return;

        if (_closedBeforeAccept.Count >= 1024)
        {
            _closedBeforeAccept.Clear();
        }

        if (!_closedBeforeAccept.Add(handle)) return;

        _api.CloseConnection(handle, reason, debugMessage, false);
    }

    private void DrainMessages()
    {
        uint pollGroup = (uint)Interlocked.Read(ref _pollGroup);

        if (pollGroup == ISteamNetworkingSocketsApi.InvalidHandle) return;

        for (int batch = 0; batch < MaxReceiveBatchesPerPoll; batch++)
        {
            int count = _api.ReceiveMessagesOnPollGroup(pollGroup, _receiveBuffer, _receiveBuffer.Length);

            if (count <= 0) break;

            for (int i = 0; i < count; i++)
            {
                SteamReceivedMessage message = _receiveBuffer[i];
                _receiveBuffer[i] = default; // 다음 폴까지 byte[] 참조 유지 방지

                if (message.Payload == null || message.Payload.Length == 0) continue;

                if (_connections.TryGetValue(message.ConnectionHandle, out var connection) && !connection.IsClosed)
                {
                    OnMessageReceived?.Invoke(connection, message.Payload);
                }
            }

            if (count < _receiveBuffer.Length) break;
        }
    }

    private static TransportCloseReason MapRemoteCloseReason(SteamConnectionStatusChangedEvent evt)
    {
        if (evt.EndReason == (int)TransportCloseReason.HostShutdown) return TransportCloseReason.HostShutdown;
        if (evt.EndReason == (int)TransportCloseReason.ServerFull) return TransportCloseReason.ServerFull;

        return evt.State == SteamConnectionState.ClosedByPeer
            ? TransportCloseReason.PeerClosed
            : TransportCloseReason.Timeout;
    }

    internal static SteamSendFlags MapSendFlags(TransportSendMode mode)
    {
        switch (mode)
        {
            case TransportSendMode.Reliable:
                return SteamSendFlags.Reliable;

            case TransportSendMode.ReliableNoNagle:
                return SteamSendFlags.ReliableNoNagle;

            case TransportSendMode.Unreliable:
                return SteamSendFlags.Unreliable;

            case TransportSendMode.UnreliableNoDelay:
                return SteamSendFlags.UnreliableNoDelay;

            default:
                return SteamSendFlags.ReliableNoNagle;
        }
    }
}

/// <summary>
/// Steam ISteamNetworkingSockets 원격 피어 단일 연결 래퍼.
/// CloseConnection은 _closed 원자 플래그로 최대 1회만 호출된다.
/// </summary>
public sealed class SteamP2PConnection : ITransportConnection
{
    public string ConnectionId { get; }
    public uint Handle { get; }
    public ulong RemotePlatformId { get; }
    public bool IsLocalLoopback => false;
    public bool IsClosed => Volatile.Read(ref _closed) != 0;
    public bool IsHandshakeCompleted => Volatile.Read(ref _handshakeCompleted) != 0;

    private readonly SteamP2PTransportServer _server;
    private readonly ISteamNetworkingSocketsApi _api;
    private readonly object _nativeLock = new(); // SendMessageToConnection / Flush / CloseConnection 네이티브 핸들 동시 접근 직렬화

    private int _closed;
    private int _handshakeCompleted;

    internal SteamP2PConnection(
        SteamP2PTransportServer server,
        ISteamNetworkingSocketsApi api,
        uint handle,
        ulong remoteSteamId)
    {
        _server = server;
        _api = api;
        Handle = handle;
        RemotePlatformId = remoteSteamId;
        ConnectionId = $"steam-{remoteSteamId}-{handle}";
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

        if (payload.Length > SteamP2PTransportServer.MaxMessageSize)
        {
            throw new InvalidOperationException(
                $"Steam SDR 단일 메시지 상한({SteamP2PTransportServer.MaxMessageSize}B) 초과: {payload.Length}B");
        }

        SteamSendFlags flags = SteamP2PTransportServer.MapSendFlags(mode);
        int result;

        lock (_nativeLock)
        {
            if (Volatile.Read(ref _closed) != 0) return default;

            result = _api.SendMessageToConnection(Handle, payload.Span, flags);
        }

        if (result != ISteamNetworkingSocketsApi.ResultOk)
        {
            throw new InvalidOperationException($"Steam SendMessageToConnection 실패: handle={Handle}, EResult={result}");
        }

        return default;
    }

    public ValueTask CloseAsync(
        TransportCloseReason reason = TransportCloseReason.Normal,
        string? debugMessage = null)
    {
        bool enableLinger = reason == TransportCloseReason.HostShutdown;

        if (TryCloseNative((int)reason, debugMessage, enableLinger))
        {
            _server.EnqueueLocalDisconnect(this, reason);
        }

        return default;
    }

    internal void MarkConnected()
    {
        Volatile.Write(ref _handshakeCompleted, 1);
    }

    // 네이티브 핸들을 정확히 1회만 해제한다 (SendAsync와 직렬화)
    internal bool TryCloseNative(int reason, string? debugMessage, bool enableLinger)
    {
        lock (_nativeLock)
        {
            if (Interlocked.Exchange(ref _closed, 1) != 0) return false;

            _api.CloseConnection(Handle, reason, debugMessage, enableLinger);

            return true;
        }
    }

    // 호스트 종료용: Flush와 CloseConnection을 동일 네이티브 락 안에서 원자 수행한다
    internal bool TryFlushAndCloseNative(int reason, string? debugMessage, bool enableLinger)
    {
        lock (_nativeLock)
        {
            if (Interlocked.Exchange(ref _closed, 1) != 0) return false;

            try
            {
                _api.FlushMessagesOnConnection(Handle);
            }
            catch (Exception ex)
            {
                ServerLog.Guarded($"[SteamP2PTransport] flush error on stop: conn={Handle}", ex);
            }

            _api.CloseConnection(Handle, reason, debugMessage, enableLinger);

            return true;
        }
    }
}
