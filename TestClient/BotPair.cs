namespace TestClient;

// 한 방을 쓰는 봇 2명(호스트·게스트)과 둘이 공유하는 방 상태
public sealed class BotPair
{
    private readonly object _lock = new();

    private string? _hostId;
    private string? _guestId;
    private bool _hostJoined;
    private bool _guestJoined;
    private string? _roomId;
    private BotClient? _potUser;
    private long _retryAt;
    private int _restartCount;

    private const int RecentCapacity = 64;
    private readonly long[] _recentEntities = new long[RecentCapacity];
    private readonly int[] _recentOwners = new int[RecentCapacity];
    private int _recentHead;
    private int _recentCount;
    private int _nextOwner;

    private int _broken;
    private int _retired;
    private int _dead;

    public BotClient? Host { get; private set; }
    public BotClient? Guest { get; private set; }

    // 현재 세대의 한쪽이 비정상 종료됨 (재시작 대상)
    public bool Broken => Volatile.Read(ref _broken) != 0;

    // 목표 인원 감소로 제거된 방 (재시작하지 않는다)
    public bool Retired => Volatile.Read(ref _retired) != 0;

    // 재시작 한도를 넘어 대기 중인 방 (일정 시간 뒤 다시 시도한다)
    public bool Dead => Volatile.Read(ref _dead) != 0;

    public int RestartCount => Volatile.Read(ref _restartCount);

    public BotPair()
    {
    }

    // 첫 세대 구성
    public void Initialize(BotClient host, BotClient? guest)
    {
        Host = host;
        Guest = guest;
    }

    public bool IsCurrent(BotClient bot)
    {
        return ReferenceEquals(bot, Host) || ReferenceEquals(bot, Guest);
    }

    // 0 = 호스트, 1 = 게스트
    public int IndexOf(BotClient bot)
    {
        return ReferenceEquals(bot, Host) ? 0 : 1;
    }

    public bool BothJoined
    {
        get
        {
            lock (_lock)
            {
                return _hostJoined && _guestJoined;
            }
        }
    }

    // 방의 슬롯 수 (제거된 방은 0, 재시도 대기 중인 방도 목표 인원에 포함된다)
    public int LiveCount
    {
        get
        {
            lock (_lock)
            {
                if (Retired) return 0;

                return Guest == null ? 1 : 2;
            }
        }
    }

    public string? RoomId
    {
        get
        {
            lock (_lock)
            {
                return _roomId;
            }
        }
    }

    public void OnJoined(BotClient bot, string playerId, bool isHost)
    {
        lock (_lock)
        {
            if (isHost)
            {
                _hostId = playerId;
                _hostJoined = true;
            }
            else
            {
                _guestId = playerId;
                _guestJoined = true;
            }
        }
    }

    public void OnPlayerLeft(string playerId)
    {
        lock (_lock)
        {
            if (playerId == _hostId)
            {
                _hostJoined = false;
                _hostId = null;
            }

            if (playerId == _guestId)
            {
                _guestJoined = false;
                _guestId = null;
            }
        }
    }

    public bool IsPotBusy
    {
        get
        {
            lock (_lock)
            {
                return _potUser != null;
            }
        }
    }

    // 호스트가 방 생성 응답으로 받은 방 id를 게스트에게 넘긴다
    public void SetRoomId(string roomId)
    {
        lock (_lock)
        {
            _roomId = roomId;
        }
    }

    // 벨트 재료 분배: 스폰 패킷을 두 봇이 각자 받아도 같은 담당자가 나오도록 엔티티 기준으로 정한다
    // (0 = 호스트, 1 = 게스트. 혼자 있는 방은 모두 호스트 몫)
    public int OwnerOf(long entityId)
    {
        lock (_lock)
        {
            for (int k = 0; k < _recentCount; k++)
            {
                int index = (_recentHead + k) % RecentCapacity;

                if (_recentEntities[index] == entityId) return _recentOwners[index];
            }

            int owner;

            if (Guest == null)
            {
                owner = 0;
            }
            else
            {
                owner = _nextOwner;
                _nextOwner ^= 1;
            }

            if (_recentCount == RecentCapacity)
            {
                _recentHead = (_recentHead + 1) % RecentCapacity;
                _recentCount--;
            }

            int slot = (_recentHead + _recentCount) % RecentCapacity;

            _recentEntities[slot] = entityId;
            _recentOwners[slot] = owner;
            _recentCount++;

            return owner;
        }
    }

    // 솥은 방에 하나뿐이라 한 번에 한 명만 쓴다
    public bool TryAcquirePot(BotClient bot)
    {
        lock (_lock)
        {
            if (_potUser != null) return false;

            _potUser = bot;
            return true;
        }
    }

    public void ReleasePot(BotClient bot)
    {
        lock (_lock)
        {
            if (ReferenceEquals(_potUser, bot)) _potUser = null;
        }
    }

    // 고정 도구 등록 담당: 플레이어 id가 사전순으로 빠른 쪽 (두 id를 모두 알 수 없는 동안은 호스트)
    public bool IsRegisterOwner(BotClient bot)
    {
        lock (_lock)
        {
            bool ownerIsHost = string.CompareOrdinal(_hostId, _guestId) <= 0;

            return ReferenceEquals(bot, Host) == ownerIsHost;
        }
    }

    public void MarkBroken(BotClient bot)
    {
        if (!IsCurrent(bot)) return;

        Volatile.Write(ref _broken, 1);
    }

    public void Retire()
    {
        Volatile.Write(ref _retired, 1);
    }

    // 재시작 한도 초과: retryDelayMs 뒤에 다시 시도한다
    public void MarkDead(long now, int retryDelayMs)
    {
        lock (_lock)
        {
            _retryAt = now + retryDelayMs;
            Volatile.Write(ref _dead, 1);
        }
    }

    public bool IsRetryDue(long now)
    {
        lock (_lock)
        {
            return Dead && now >= _retryAt;
        }
    }

    public void Revive()
    {
        Volatile.Write(ref _restartCount, 0);
        Volatile.Write(ref _dead, 0);
        Volatile.Write(ref _broken, 1);
    }

    public BotClient? DetachGuest()
    {
        lock (_lock)
        {
            BotClient? guest = Guest;

            Guest = null;
            _guestId = null;
            _guestJoined = false;

            if (ReferenceEquals(_potUser, guest)) _potUser = null;

            return guest;
        }
    }

    public void AttachGuest(BotClient guest)
    {
        lock (_lock)
        {
            Guest = guest;
        }
    }

    // 재시작: 새 세대의 봇으로 교체하고 방 공유 상태를 초기화한다
    public void Restart(BotClient host, BotClient? guest)
    {
        lock (_lock)
        {
            Host = host;
            Guest = guest;
            Interlocked.Increment(ref _restartCount);

            _hostId = null;
            _guestId = null;
            _hostJoined = false;
            _guestJoined = false;
            _roomId = null;
            _potUser = null;
            _recentCount = 0;
            _recentHead = 0;
            _nextOwner = 0;
            Volatile.Write(ref _broken, 0);
        }
    }
}
