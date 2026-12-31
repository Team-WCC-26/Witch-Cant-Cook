using System.Collections.Concurrent;

namespace Server;

/// <summary>
/// ServerHost 구동 옵션 (Unity 단일 룸 P2P 리슨 서버 임베딩 및 Standalone 실행 공용)
/// </summary>
public sealed class ServerHostOptions
{
    // 단일 룸 P2P 서버 설정 (최대 인원, 문 필요 인원, 틱/폴링 주기, 자동 룸 생성 등 단일 출처)
    public P2PServerConfig Config { get; set; } = new();

    // 원격 피어용 전송 서버를 외부에서 직접 주입할 때 사용한다 (테스트/커스텀 전송용).
    // null이고 SteamSocketsApi가 지정되어 있으면 Config 기반으로 SteamP2PTransportServer를 자동 생성한다.
    public ITransportServer? RemoteTransport { get; set; }

    // Steam SDR P2P API 브리지 (RemoteTransport가 null일 때 SteamP2PTransportServer를 자동 구성)
    public ISteamNetworkingSocketsApi? SteamSocketsApi { get; set; }

    // 개발용 로컬 다중 클라이언트 TCP 전송 서버 자동 구성 여부 (RemoteTransport와 SteamSocketsApi가 모두 null일 때 사용)
    public bool EnableLocalTcp { get; set; }

    // 로컬 개발용 TCP 리슨 포트 (기본 4040, 0 지정 시 OS 임시 포트 바인드)
    public int LocalTcpPort { get; set; } = LocalTcpTransportServer.DefaultPort;

    // 로컬 개발용 TCP 바인드 주소 (기본 127.0.0.1)
    public string LocalTcpBindAddress { get; set; } = LocalTcpTransportServer.DefaultBindAddress;

    // [DISCARDED] 데디케이티드 서버 다중 샤드/부하 테스트 지표 옵션 — 단일 룸 P2P 리슨 서버 전환으로 미사용
    // public int? ShardCount { get; set; } = 2;
    // public bool EnableMetrics { get; set; }
}

/// <summary>
/// 임베드 가능한 단일 룸 P2P 게임 서버 호스트.
/// Unity 프로세스 내부 리슨 서버(시작 -> 종료 -> 재시작)와 Standalone 실행 양쪽을 동일하게 구동한다.
/// </summary>
public sealed class ServerHost : IDisposable
{
    public bool IsRunning => Volatile.Read(ref _running) != 0;
    public P2PServerConfig ActiveConfig => _activeConfig;
    public Room? HostRoom => IsRunning ? _context?.CurrentRoom : null;
    public LoopbackTransportServer? LoopbackServer => _loopbackServer;
    public LoopbackTransportClient? LoopbackClient => _loopbackClient;
    public SteamP2PTransportServer? SteamTransport => _steamTransport;
    public LocalTcpTransportServer? LocalTcpTransport => _localTcpTransport;
    public int ActiveLocalTcpPort => _localTcpTransport?.BoundPort ?? 0;
    public IReadOnlyDictionary<string, Session> Sessions => _sessions;

    private readonly object _lifecycleLock = new();
    private readonly ConcurrentDictionary<string, Session> _sessions = new();
    private readonly List<PacketPackageInfo> _parseFrames = new(); // 전용 펌프 스레드에서만 사용

    private P2PServerConfig _activeConfig = new();
    private ITransportServer? _transport;
    private LoopbackTransportServer? _loopbackServer;
    private LoopbackTransportClient? _loopbackClient;
    private SteamP2PTransportServer? _steamTransport;
    private LocalTcpTransportServer? _localTcpTransport;
    private SessionRegistry? _sessionRegistry;
    private ServerContext? _context;
    private ManualResetEventSlim? _stopEvent;
    private Thread? _pumpThread;

    private int _running;
    private int _pollIntervalMs = P2PServerConfig.DefaultPollIntervalMs;
    private int _maxPacketSize = PacketFrameParser.DefaultMaxPacketSize;

    /// <summary>
    /// 서버 호스트를 비동기 시작한다 (HTTP DataBase 초기화 포함).
    /// </summary>
    public async Task StartAsync(ServerHostOptions? options = null)
    {
        ServerHostOptions opts = options ?? new ServerHostOptions();
        P2PServerConfig config = BeginStartup(opts);

        try
        {
            if (!config.SkipDataBaseInit && !ServerContext.Instance.DataBase.IsInitialized)
            {
                // 타이틀 등에서 사전 프리로드가 진행 중이면 중복 HTTP 요청 없이 합류한다
                Task<DataBase>? preloadTask = config.PreserveDataBaseOnRestart
                    ? ServerContext.TryGetInFlightDataBasePreload()
                    : null;

                if (preloadTask != null)
                {
                    try
                    {
                        DataBase preloaded = await preloadTask.ConfigureAwait(false);
                        ServerContext.Instance.AdoptDataBase(preloaded);
                    }
                    catch
                    {
                        // 프리로드가 실패한 경우 방 생성 시점에 직접 다시 로드한다
                        await ServerContext.Instance.DataBase.Init(config.DataDirectory).ConfigureAwait(false);
                        ServerContext.CacheDataBase(ServerContext.Instance.DataBase);
                    }
                }
                else
                {
                    await ServerContext.Instance.DataBase.Init(config.DataDirectory).ConfigureAwait(false);
                    ServerContext.CacheDataBase(ServerContext.Instance.DataBase);
                }
            }

            CompleteStartup(opts, config);
        }
        catch
        {
            RollbackFailedStartup();
            throw;
        }
    }

    /// <summary>
    /// 서버 호스트를 동기 시작한다 (로컬 DataDirectory 또는 SkipDataBaseInit 사용 시 Unity 메인 스레드에서 대기 없이 시작 가능).
    /// </summary>
    public void Start(ServerHostOptions? options = null)
    {
        ServerHostOptions opts = options ?? new ServerHostOptions();
        P2PServerConfig config = BeginStartup(opts);

        try
        {
            if (!config.SkipDataBaseInit && !ServerContext.Instance.DataBase.IsInitialized)
            {
                if (!string.IsNullOrEmpty(config.DataDirectory))
                {
                    ServerContext.Instance.DataBase.InitFromDirectory(config.DataDirectory);
                }
                else
                {
                    ServerContext.Instance.DataBase.Init().GetAwaiter().GetResult();
                }
            }

            CompleteStartup(opts, config);
        }
        catch
        {
            RollbackFailedStartup();
            throw;
        }
    }

    /// <summary>
    /// 서버 호스트를 정상 종료한다.
    /// 원격 피어에는 HostShutdown(1001) + linger로 종료를 통지하고, 모든 스레드/타이머/룸/세션을 회수한다.
    /// </summary>
    public void Stop(
        TransportCloseReason closeReason = TransportCloseReason.HostShutdown,
        string? debugMessage = "Host shutting down")
    {
        Thread? pumpThread;
        ManualResetEventSlim? stopEvent;
        ITransportServer? transport;

        lock (_lifecycleLock)
        {
            if (Interlocked.Exchange(ref _running, 0) == 0) return;

            pumpThread = _pumpThread;
            _pumpThread = null;

            stopEvent = _stopEvent;
            _stopEvent = null;

            transport = _transport;
            _transport = null;

            _loopbackServer = null;
            _loopbackClient = null;
            _steamTransport = null;
            _localTcpTransport = null;
            _sessionRegistry = null;
            _context = null;
        }

        // 1) 전송 펌프 스레드 중지 및 합류 (이후 Poll 경합 없음)
        stopEvent?.Set();

        if (pumpThread != null && !ReferenceEquals(Thread.CurrentThread, pumpThread))
        {
            try
            {
                if (pumpThread.IsAlive)
                {
                    pumpThread.Join(2000);
                }
            }
            catch (Exception ex)
            {
                ServerLog.Guarded("[ServerHost] pump thread join error:", ex);
            }
        }

        stopEvent?.Dispose();

        // 2) 지연 시뮬레이터를 먼저 정리해 이후 세션 종료 콜백이 비동기 대기 없이 동기 완료되게 한다
        LatencySimulator.ResetAll();

        // 3) 전송 계층 정상 종료 (원격 피어 HostShutdown + linger, 루프백 종료 통지)
        if (transport != null)
        {
            try
            {
                transport.Stop(closeReason, debugMessage);
            }
            catch (Exception ex)
            {
                ServerLog.Guarded("[ServerHost] transport stop error:", ex);
            }

            UnhookTransport(transport);

            try
            {
                transport.Dispose();
            }
            catch (Exception ex)
            {
                ServerLog.Guarded("[ServerHost] transport dispose error:", ex);
            }
        }

        // 4) 잔여 세션 종료 정리
        foreach (var pair in _sessions)
        {
            if (_sessions.TryRemove(pair.Key, out var session))
            {
                CloseSessionOnStop(session, closeReason);
            }
        }

        // 5) 지연 시뮬레이터 재정리(경합 잔여분 대비)/컨텍스트(레지스트리·게임 루프·룸) 순서대로 정리
        LatencySimulator.ResetAll();

        // [DISCARDED] 데디케이티드 서버 지표 타이머 정지 — 단일 룸 P2P 전환으로 미사용
        // ServerMetrics.Stop();

        ServerContext.ShutdownCurrent();

        Console.WriteLine($"[ServerHost] stopped (reason={closeReason})");
    }

    public void Dispose()
    {
        Stop(TransportCloseReason.HostShutdown, "ServerHost disposed");
    }

    /// <summary>
    /// Unity 메인 스레드(SteamAPI.RunCallbacks)에서 수신한 Steam 연결 상태 콜백을 활성 Steam 전송 계층에 전달한다.
    /// </summary>
    public void OnSteamConnectionStatusChanged(SteamConnectionStatusChangedEvent statusEvent)
    {
        _steamTransport?.OnConnectionStatusChanged(statusEvent);
    }

    private P2PServerConfig BeginStartup(ServerHostOptions opts)
    {
        P2PServerConfig config = (opts.Config ?? new P2PServerConfig()).Clone();
        config.Validate();

        bool hasRemote = opts.RemoteTransport != null || opts.SteamSocketsApi != null || opts.EnableLocalTcp;

        if (!config.EnableLoopback && !hasRemote)
        {
            throw new InvalidOperationException("EnableLoopback 또는 원격 전송(RemoteTransport/SteamSocketsApi/EnableLocalTcp) 중 최소 하나는 활성화되어야 합니다.");
        }

        lock (_lifecycleLock)
        {
            if (Interlocked.CompareExchange(ref _running, 1, 0) != 0)
            {
                throw new InvalidOperationException("ServerHost가 이미 실행 중입니다.");
            }

            _activeConfig = config;
            _pollIntervalMs = config.PollIntervalMs;
            _maxPacketSize = config.MaxPacketSize;
        }

        try
        {
            ServerContext context = ServerContext.Reset(config, config.PreserveDataBaseOnRestart);

            lock (_lifecycleLock)
            {
                _sessionRegistry = context.SessionRegistry;
                _context = context;
            }

            PacketDispatcher.RegisterAll();

            return config;
        }
        catch
        {
            RollbackFailedStartup();
            throw;
        }
    }

    private void CompleteStartup(ServerHostOptions opts, P2PServerConfig config)
    {
        ServerContext context = ServerContext.Instance;

        // [DISCARDED] 데디케이티드 서버 지표 타이머 시작 — 단일 룸 P2P 전환으로 미사용
        // ServerMetrics.Start();

        context.SessionRegistry.Start();

        if (config.AutoCreateRoomOnStart)
        {
            if (context.DataBase.IsInitialized)
            {
                context.EnsureHostRoom(config.RoomName, config.RoomPassword);
            }
            else
            {
                Console.WriteLine("[ServerHost] DataBase 미초기화 상태로 AutoCreateRoomOnStart를 건너뜁니다.");
            }
        }

        LoopbackTransportServer? loopbackServer = null;
        LoopbackTransportClient? loopbackClient = null;

        if (config.EnableLoopback)
        {
            loopbackServer = new LoopbackTransportServer();
            loopbackClient = loopbackServer.CreateClient(config.HostPlatformId);
        }

        ITransportServer? remoteTransport = opts.RemoteTransport;
        SteamP2PTransportServer? steamTransport = remoteTransport as SteamP2PTransportServer;
        LocalTcpTransportServer? localTcpTransport = remoteTransport as LocalTcpTransportServer;

        if (remoteTransport == null && opts.SteamSocketsApi != null)
        {
            steamTransport = new SteamP2PTransportServer(
                opts.SteamSocketsApi,
                config.VirtualPort,
                config.MaxRemotePeers);
            remoteTransport = steamTransport;
        }
        else if (remoteTransport == null && opts.EnableLocalTcp)
        {
            localTcpTransport = new LocalTcpTransportServer(
                opts.LocalTcpPort,
                config.MaxRemotePeers,
                config.MaxPacketSize,
                opts.LocalTcpBindAddress);
            remoteTransport = localTcpTransport;
        }

        ITransportServer transport;

        if (loopbackServer != null && remoteTransport != null)
        {
            transport = new CompositeTransportServer(loopbackServer, remoteTransport);
        }
        else
        {
            transport = (ITransportServer?)loopbackServer ?? remoteTransport!;
        }

        // transport.Start() 실패 시 RollbackFailedStartup()이 이벤트 해제 및 정리를 수행할 수 있도록 먼저 등록한다
        lock (_lifecycleLock)
        {
            _loopbackServer = loopbackServer;
            _loopbackClient = loopbackClient;
            _steamTransport = steamTransport;
            _localTcpTransport = localTcpTransport;
            _transport = transport;
        }

        HookTransport(transport);
        transport.Start();

        ManualResetEventSlim stopEvent = new(false);

        lock (_lifecycleLock)
        {
            _stopEvent = stopEvent;

            _pumpThread = new Thread(PumpLoop)
            {
                IsBackground = true,
                Name = "server-transport-pump",
            };

            _pumpThread.Start();
        }

        Console.WriteLine(
            $"[ServerHost] started (maxPlayers={config.MaxPlayers}, maxRemotePeers={config.MaxRemotePeers}, room={HostRoom?.Id ?? "none"}, loopback={config.EnableLoopback}, remote={remoteTransport != null}, poll={_pollIntervalMs}ms)");
    }

    private void RollbackFailedStartup()
    {
        Stop(TransportCloseReason.HostShutdown, "Startup rollback");
    }

    private void PumpLoop()
    {
        while (Volatile.Read(ref _running) != 0)
        {
            ITransportServer? transport = _transport;

            if (transport != null)
            {
                try
                {
                    transport.Poll();
                }
                catch (Exception ex)
                {
                    ServerLog.Guarded("[ServerHost] transport poll error:", ex);
                }
            }

            ManualResetEventSlim? stopEvent = _stopEvent;

            if (stopEvent == null) break;

            try
            {
                if (stopEvent.Wait(_pollIntervalMs)) break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }
        }
    }

    private void HookTransport(ITransportServer transport)
    {
        transport.OnConnected += HandleConnected;
        transport.OnDisconnected += HandleDisconnected;
        transport.OnMessageReceived += HandleMessageReceived;
    }

    private void UnhookTransport(ITransportServer transport)
    {
        transport.OnConnected -= HandleConnected;
        transport.OnDisconnected -= HandleDisconnected;
        transport.OnMessageReceived -= HandleMessageReceived;
    }

    private void HandleConnected(ITransportConnection connection)
    {
        Session session = new(connection);

        _sessions[session.SessionID] = session;
        session.OnConnected(_sessionRegistry);

        Console.WriteLine($"Client connected: {session.SessionID} (loopback={connection.IsLocalLoopback}, platformId={connection.RemotePlatformId})");
    }

    private void HandleDisconnected(ITransportConnection connection, TransportCloseReason reason)
    {
        if (!_sessions.TryRemove(connection.ConnectionId, out var session)) return;

        Console.WriteLine($"Client disconnected: {session.SessionID}, reason: {reason}");

        ValueTask closeTask = session.OnClosedAsync(reason);

        if (!closeTask.IsCompletedSuccessfully)
        {
            _ = ObserveCloseTaskAsync(closeTask, session.SessionID);
        }
        else
        {
            closeTask.GetAwaiter().GetResult();
        }
    }

    private void HandleMessageReceived(ITransportConnection connection, ReadOnlyMemory<byte> payload)
    {
        if (!_sessions.TryGetValue(connection.ConnectionId, out var session)) return;
        if (session.IsClosed) return;

        if (!PacketFrameParser.TryParseFrames(payload, _parseFrames, _maxPacketSize))
        {
            Console.WriteLine($"[ServerHost] malformed packet frame: session={session.SessionID}, bytes={payload.Length}");
            _ = SendObserver.CloseSessionAsync(session, TransportCloseReason.ProtocolError, "Malformed packet frame");
            return;
        }

        for (int i = 0; i < _parseFrames.Count; i++)
        {
            if (session.IsClosed) break;

            ValueTask receiveTask = LatencySimulator.ReceiveAsync(session, _parseFrames[i]);

            if (receiveTask.IsCompletedSuccessfully)
            {
                receiveTask.GetAwaiter().GetResult();
            }
            else
            {
                _ = ObserveReceiveTaskAsync(receiveTask, session);
            }
        }
    }

    private static void CloseSessionOnStop(Session session, TransportCloseReason reason)
    {
        try
        {
            session.OnClosedAsync(reason).AsTask().GetAwaiter().GetResult();
        }
        catch (Exception ex)
        {
            ServerLog.Guarded($"[ServerHost] session close error on stop: session={session.SessionID}", ex);
        }
    }

    private static async Task ObserveCloseTaskAsync(ValueTask closeTask, string sessionId)
    {
        try
        {
            await closeTask.ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            ServerLog.Guarded($"[ServerHost] session close error: session={sessionId}", ex);
        }
    }

    private static async Task ObserveReceiveTaskAsync(ValueTask receiveTask, Session session)
    {
        try
        {
            await receiveTask.ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            ServerLog.Guarded($"[ServerHost] receive error: session={session.SessionID}", ex);
            _ = SendObserver.CloseSessionAsync(session);
        }
    }
}
