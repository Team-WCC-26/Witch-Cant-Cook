namespace Server;

public class ServerContext
{
    private static readonly object _contextLock = new();
    private static ServerContext? _instance;
    private static DataBase? _cachedDataBase;

    public static ServerContext Instance
    {
        get
        {
            ServerContext? current = Volatile.Read(ref _instance);

            if (current != null) return current;

            lock (_contextLock)
            {
                current = _instance;

                if (current == null)
                {
                    current = new ServerContext();
                    Volatile.Write(ref _instance, current);
                }

                return current;
            }
        }
    }

    public ServerContext(P2PServerConfig? config = null, DataBase? sharedDataBase = null)
    {
        P2PServerConfig resolvedConfig = (config ?? new P2PServerConfig()).Clone();
        resolvedConfig.Validate();

        Config = resolvedConfig;
        GameLoop = new(resolvedConfig.TickIntervalMs);
        SessionRegistry = new();
        RoomManager = new(GameLoop, resolvedConfig, SessionRegistry);
        DataBase = sharedDataBase ?? new();

        _gameLoopThread = new Thread(GameLoop.StartProcess)
        {
            IsBackground = true,
            Name = "p2p-room-loop",
        };

        _gameLoopThread.Start();

        Console.WriteLine(
            $"[ServerContext] single-room P2P loop started (maxPlayers={Config.MaxPlayers}, doorRequired={Config.ResolveDoorRequiredPlayers()}, tick={Config.TickIntervalMs}ms)");
    }

    public P2PServerConfig Config { get; }
    public RoomManager RoomManager { get; }
    public Shard GameLoop { get; }
    public DataBase DataBase { get; }
    public SessionRegistry SessionRegistry { get; }

    // [DISCARDED] 다중 샤드 관리자 — 단일 룸 P2P 리슨 서버 전환으로 단일 게임 루프(GameLoop)로 대체
    // public ShardManager ShardManager { get; }

    private readonly Thread _gameLoopThread;
    private readonly object _shutdownLock = new();
    private bool _isShutdown;

    /// <summary>
    /// 기존 컨텍스트를 정리하고 새 컨텍스트로 교체한다 (Unity 호스트 재시작 지원).
    /// 새 설정을 먼저 검증한 뒤 기존 게임 루프 스레드를 종료·합류시켜 실패 시 기존 컨텍스트 손상을 방지한다.
    /// </summary>
    public static ServerContext Reset(P2PServerConfig? config = null, bool preserveDataBase = true)
    {
        P2PServerConfig resolvedConfig = (config ?? new P2PServerConfig()).Clone();
        resolvedConfig.Validate();

        ServerContext? previous = Volatile.Read(ref _instance);

        previous?.Shutdown();

        lock (_contextLock)
        {
            ServerContext? current = _instance;

            if (current != null && !ReferenceEquals(current, previous))
            {
                current.Shutdown();
                previous = current;
            }

            if (previous != null && previous.DataBase.IsInitialized)
            {
                _cachedDataBase = previous.DataBase;
            }

            DataBase? reusableDb = preserveDataBase ? _cachedDataBase : null;

            ServerContext created = new(resolvedConfig, reusableDb);
            Volatile.Write(ref _instance, created);

            return created;
        }
    }

    /// <summary>
    /// 현재 활성 컨텍스트가 있다면 게임 루프 스레드를 먼저 종료·합류시킨 뒤 참조를 비운다.
    /// </summary>
    public static void ShutdownCurrent()
    {
        ServerContext? previous = Volatile.Read(ref _instance);

        if (previous == null) return;

        // _instance를 비우기 전에 게임 루프 스레드를 합류시켜 종료 중 ServerContext.Instance 재생성을 방지한다
        previous.Shutdown();

        lock (_contextLock)
        {
            if (previous.DataBase.IsInitialized)
            {
                _cachedDataBase = previous.DataBase;
            }

            if (ReferenceEquals(_instance, previous))
            {
                Volatile.Write(ref _instance, null);
            }
        }
    }

    /// <summary>
    /// 세션 레지스트리, 단일 게임 루프 스레드, 호스트 룸을 순서대로 정상 종료한다.
    /// 동시 호출 시에도 게임 루프 스레드 합류가 완료될 때까지 대기해 조기 _instance 해제를 방지한다.
    /// </summary>
    public void Shutdown(int joinTimeoutMs = 2000)
    {
        lock (_shutdownLock)
        {
            if (_isShutdown) return;
            _isShutdown = true;

            SessionRegistry.Stop();
            GameLoop.Stop();

            if (!ReferenceEquals(Thread.CurrentThread, _gameLoopThread))
            {
                try
                {
                    if (_gameLoopThread.IsAlive)
                    {
                        _gameLoopThread.Join(joinTimeoutMs);
                    }
                }
                catch (Exception ex)
                {
                    ServerLog.Guarded($"[ServerContext] game loop thread join error ({_gameLoopThread.Name}):", ex);
                }
            }

            if (!_gameLoopThread.IsAlive)
            {
                GameLoop.Dispose();
            }

            RoomManager.ClearAllRooms();
        }
    }
}
