using System.Collections.Concurrent;
using System.Security.Cryptography;

namespace Server;

public class ServerContext
{
    private const string IdChars = "ABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789";
    private const int DefaultRoomIdLength = 6;
    private const int MaxDrainPerLoop = 100;

    private static readonly object _contextLock = new();
    private static ServerContext? _instance;
    private static DataBase? _cachedDataBase;
    private static Task<DataBase>? _preloadDataBaseTask;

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

    public P2PServerConfig Config { get; }
    public DataBase DataBase => Volatile.Read(ref _dataBase);
    public SessionRegistry SessionRegistry { get; }
    public Room? CurrentRoom => Volatile.Read(ref _currentRoom);

    // [DISCARDED] 데디케이티드 서버 다중 샤드/다중 룸 관리자 — 단일 룸 P2P 게임 루프로 통합
    // public ShardManager ShardManager { get; }
    // public Shard GameLoop { get; }
    // public RoomManager RoomManager { get; }

    private DataBase _dataBase;
    private Room? _currentRoom;
    private readonly object _roomLock = new();

    private readonly ConcurrentQueue<Action> _gameJobs = new();
    private readonly AutoResetEvent _wakeEvent = new(false);
    private readonly Thread _gameLoopThread;
    private readonly object _shutdownLock = new();

    private volatile bool _loopRunning = true;
    private int _wakeDisposed;
    private bool _isShutdown;

    public ServerContext(P2PServerConfig? config = null, DataBase? sharedDataBase = null)
    {
        P2PServerConfig resolvedConfig = (config ?? new P2PServerConfig()).Clone();
        resolvedConfig.Validate();

        Config = resolvedConfig;
        SessionRegistry = new();
        _dataBase = sharedDataBase ?? new();

        _gameLoopThread = new Thread(RunGameLoop)
        {
            IsBackground = true,
            Name = "p2p-room-loop",
        };

        _gameLoopThread.Start();

        Console.WriteLine(
            $"[ServerContext] single-room P2P loop started (maxPlayers={Config.MaxPlayers}, doorRequired={Config.ResolveDoorRequiredPlayers()}, tick={Config.TickIntervalMs}ms)");
    }

    internal void AdoptDataBase(DataBase dataBase)
    {
        if (dataBase == null || !dataBase.IsInitialized) return;

        Volatile.Write(ref _dataBase, dataBase);
        CacheDataBase(dataBase);
    }

    /// <summary>
    /// 단일 룸 게임 루프 스레드에 작업을 직행 투입한다 (Shard/JobQueue 이중 큐잉 제거).
    /// </summary>
    public void EnqueueGameJob(Action job)
    {
        if (job == null || !_loopRunning) return;

        _gameJobs.Enqueue(job);

        try
        {
            _wakeEvent.Set();
        }
        catch (ObjectDisposedException)
        {
            // 종료 완료 직후 경합으로 들어온 투입은 무시한다
        }
    }

    /// <summary>
    /// 호스트의 단일 룸을 생성한다. 이미 활성 룸이 존재하면 생성하지 않고 기존 룸과 함께 false를 반환한다.
    /// </summary>
    public bool TryCreateHostRoom(
        string roomName,
        string roomPassword,
        out Room room,
        int? maxPlayers = null,
        int? doorRequiredPlayers = null,
        bool? isPublic = null,
        string? roomId = null)
    {
        lock (_roomLock)
        {
            Room? existing = _currentRoom;

            if (existing != null && !existing.IsDestroyed)
            {
                room = existing;
                return false;
            }

            string? preferredId = !string.IsNullOrWhiteSpace(roomId) ? roomId.Trim() : Config.RoomId;
            string id = !string.IsNullOrWhiteSpace(preferredId) ? preferredId.Trim() : CreateRandomRoomId();
            int resolvedMaxPlayers = Math.Clamp(
                maxPlayers ?? Config.MaxPlayers,
                P2PServerConfig.MinSupportedPlayers,
                P2PServerConfig.MaxSupportedPlayers);
            int resolvedDoorRequired = Math.Clamp(
                doorRequiredPlayers
                ?? (maxPlayers.HasValue
                    ? (Config.DoorRequiredPlayers ?? resolvedMaxPlayers)
                    : Config.ResolveDoorRequiredPlayers()),
                1,
                resolvedMaxPlayers);
            bool resolvedIsPublic = isPublic ?? Config.IsPublic;

            Room created = new(
                id,
                roomName,
                roomPassword,
                resolvedMaxPlayers,
                resolvedDoorRequired,
                resolvedIsPublic,
                EnqueueGameJob,
                RemoveHostRoom);
            created.Init();

            Volatile.Write(ref _currentRoom, created);
            room = created;
            return true;
        }
    }

    /// <summary>
    /// 호스트의 단일 룸이 이미 있으면 그대로 반환하고, 없으면 생성해 반환한다.
    /// </summary>
    public Room EnsureHostRoom(
        string roomName,
        string roomPassword,
        int? maxPlayers = null,
        int? doorRequiredPlayers = null,
        bool? isPublic = null,
        string? roomId = null)
    {
        TryCreateHostRoom(roomName, roomPassword, out Room room, maxPlayers, doorRequiredPlayers, isPublic, roomId);
        return room;
    }

    /// <summary>
    /// roomId가 비어 있으면 호스트의 현재 활성 룸을 반환하고,
    /// 지정되어 있으면 공개 여부와 무관하게 현재 활성 룸의 ID와 대소문자 무시 일치할 때 반환한다.
    /// </summary>
    public Room? GetHostRoom(string? roomId = null)
    {
        Room? room = Volatile.Read(ref _currentRoom);

        if (room == null || room.IsDestroyed) return null;
        if (string.IsNullOrWhiteSpace(roomId)) return room;

        return string.Equals(room.Id, roomId.Trim(), StringComparison.OrdinalIgnoreCase) ? room : null;
    }

    /// <summary>
    /// 공개방 목록 조회용: 참가 가능하면서 IsPublic == true인 단일 호스트 룸만 반환한다.
    /// </summary>
    public List<Room> GetPublicRooms()
    {
        List<Room> rooms = new();
        Room? room = Volatile.Read(ref _currentRoom);

        if (room != null && room.IsEnable() && room.IsPublic)
        {
            rooms.Add(room);
        }

        return rooms;
    }

    public void RemoveHostRoom(string roomId)
    {
        Room? room = null;

        lock (_roomLock)
        {
            if (_currentRoom != null && string.Equals(_currentRoom.Id, roomId, StringComparison.OrdinalIgnoreCase))
            {
                room = _currentRoom;
                Volatile.Write(ref _currentRoom, null);
            }
        }

        if (room == null) return;

        // 소멸된 룸에 묶인 Detached 세션 레코드의 토큰을 무효화한다
        SessionRegistry.InvalidateRoomRecords(room.Id);

        room.MarkDestroyed();
        room.Stop();
    }

    // 참가 롤백 전용 회수: 파괴되지 않았고 플레이어가 없는 방만 제거한다 (게임 루프 작업 안에서 호출)
    public void RemoveHostRoomIfEmpty(string roomId)
    {
        Room? room = Volatile.Read(ref _currentRoom);

        if (room == null || !string.Equals(room.Id, roomId, StringComparison.OrdinalIgnoreCase)) return;
        if (room.IsDestroyed || room.PlayerCnt != 0) return;

        RemoveHostRoom(room.Id);
    }

    // 서버 종료/재시작 시 호스트 룸을 직접 정리한다 (게임 루프 정지·합류 후 호출)
    public void ClearHostRoom()
    {
        Room? room;

        lock (_roomLock)
        {
            room = _currentRoom;
            Volatile.Write(ref _currentRoom, null);
        }

        if (room == null) return;

        room.MarkDestroyed();
        room.Stop();
    }

    /// <summary>
    /// 서버 DataBase를 사전에 비동기 초기화해 캐시한다 (중복 요청 병합 지원).
    /// 로컬 JSON 디렉터리가 주어지면 디스크에서 즉시 로드하고, 없으면 Task.WhenAll 병렬 HTTP fetch를 수행한다.
    /// </summary>
    public static Task<DataBase> PreloadDataBaseAsync(
        string? dataDirectory = null,
        bool forceReload = false,
        CancellationToken cancellationToken = default)
    {
        lock (_contextLock)
        {
            if (!forceReload)
            {
                if (_cachedDataBase != null && _cachedDataBase.IsInitialized)
                {
                    return Task.FromResult(_cachedDataBase);
                }

                if (_preloadDataBaseTask != null && !_preloadDataBaseTask.IsFaulted && !_preloadDataBaseTask.IsCanceled)
                {
                    return _preloadDataBaseTask;
                }
            }

            Task<DataBase> loadTask = PreloadDataBaseCoreAsync(dataDirectory, cancellationToken);
            _preloadDataBaseTask = loadTask;
            return loadTask;
        }
    }

    /// <summary>
    /// 이미 로드 완료된 DataBase를 캐시에 반영한다 (에디터 JSON 저장 직후 캐시 최신화용).
    /// </summary>
    public static void CacheDataBase(DataBase dataBase)
    {
        if (dataBase == null || !dataBase.IsInitialized) return;

        lock (_contextLock)
        {
            _cachedDataBase = dataBase;
            _preloadDataBaseTask = Task.FromResult(dataBase);
        }
    }

    /// <summary>
    /// 현재 진행 중인 DataBase 프리로드 작업이 있으면 반환한다 (ServerHost.StartAsync 중복 fetch 방지용).
    /// </summary>
    internal static Task<DataBase>? TryGetInFlightDataBasePreload()
    {
        lock (_contextLock)
        {
            if (_preloadDataBaseTask != null && !_preloadDataBaseTask.IsFaulted && !_preloadDataBaseTask.IsCanceled)
            {
                return _preloadDataBaseTask;
            }

            return null;
        }
    }

    private static async Task<DataBase> PreloadDataBaseCoreAsync(string? dataDirectory, CancellationToken cancellationToken)
    {
        DataBase db = new();
        await db.Init(dataDirectory, cancellationToken).ConfigureAwait(false);

        lock (_contextLock)
        {
            _cachedDataBase = db;
        }

        return db;
    }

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

            _loopRunning = false;

            try
            {
                _wakeEvent.Set();
            }
            catch (ObjectDisposedException)
            {
                // 이미 해제된 핸들은 무시한다
            }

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

            if (!_gameLoopThread.IsAlive && Interlocked.Exchange(ref _wakeDisposed, 1) == 0)
            {
                _wakeEvent.Dispose();
            }

            ClearHostRoom();
        }
    }

    private void RunGameLoop()
    {
        int tickMs = Config.TickIntervalMs;
        long lastTickTime = TimeUtil.NowMs();
        long nextTickTime = lastTickTime + tickMs;

        while (_loopRunning)
        {
            int drainedCnt = 0;

            while (_loopRunning && drainedCnt < MaxDrainPerLoop && _gameJobs.TryDequeue(out Action? job))
            {
                drainedCnt++;

                try
                {
                    job();
                }
                catch (Exception ex)
                {
                    ServerLog.Guarded("[GameLoop] job error:", ex);
                }
            }

            if (!_loopRunning) break;

            long now = TimeUtil.NowMs();

            while (_loopRunning && now >= nextTickTime)
            {
                long deltaTime = now - lastTickTime;
                lastTickTime = now;

                Room? room = Volatile.Read(ref _currentRoom);

                if (room != null && !room.IsDestroyed)
                {
                    try
                    {
                        room.Tick(deltaTime);
                    }
                    catch (Exception ex)
                    {
                        ServerLog.Guarded("[GameLoop] room tick error:", ex);
                    }
                }

                nextTickTime += tickMs;
                now = TimeUtil.NowMs();
            }

            if (!_loopRunning) break;

            if (!_gameJobs.IsEmpty) continue;

            int waitTime = (int)Math.Max(0, nextTickTime - now);

            try
            {
                _wakeEvent.WaitOne(waitTime);
            }
            catch (ObjectDisposedException)
            {
                break;
            }
        }

        while (_gameJobs.TryDequeue(out _))
        {
        }
    }

    // netstandard2.1/net9.0 공용 암호학적 난수 룸 ID 생성 (LocalDevTcp/Standalone 폴백용)
    private static string CreateRandomRoomId()
    {
        Span<byte> randomBytes = stackalloc byte[DefaultRoomIdLength];
        Span<char> chars = stackalloc char[DefaultRoomIdLength];

        RandomNumberGenerator.Fill(randomBytes);

        for (int i = 0; i < DefaultRoomIdLength; i++)
        {
            chars[i] = IdChars[randomBytes[i] % IdChars.Length];
        }

        return new string(chars);
    }
}
