namespace Server;

public abstract class ContainerTool(IContainerStorage storage) : Tool
{
    private const long _damageIntervalMs = 1000;

    public Entity? First => _storage.First;
    protected IContainerStorage _storage { get; init; } = storage;

    // 컨테이너에 담긴 Entity 목록 (재접속 스냅샷 수집용)
    public IEnumerable<Entity> Items => _storage;

    public IReadOnlyList<Player> InsidePlayers => _insidePlayers;
    private readonly List<Player> _insidePlayers = new();
    private TimerHandle _damageTimer;

    //public override bool Interact(Player player)
    //{
    //    if (player.HoldingEntity == null || player.HoldingEntity is not ICombinable combinable) return false;

    //    return TryCombine(combinable, out _);
    //}

    public virtual bool Insert(Entity entity, Player? byPlayer = null)
    {
        if (entity is IFixedTool) return false;

        if (!_storage.TryInsert(entity)) return false;

        entity.Parent = this;

        return true;
    }

    public virtual bool Remove(Entity entity)
    {
        return _storage.TryRemove(entity);
    }

    public void Clear()
    {
        List<Entity> entities = new(_storage);

        _storage.Clear();

        foreach (var entity in entities)
        {
            if (entity.Parent == this)
            {
                entity.Parent = null;
            }
        }
    }

    public override void Destroy()
    {
        foreach (var entity in _storage)
        {
            entity.Destroy();
        }
    }

    public virtual bool AddPlayer(Player player)
    {
        if (player.Parent != null) return false;
        if (_insidePlayers.Contains(player)) return false;

        _insidePlayers.Add(player);
        player.Parent = this;

        return true;
    }

    public virtual bool RemovePlayer(Player player)
    {
        if (!_insidePlayers.Remove(player)) return false;

        player.Parent = null;

        return true;
    }

    public void ClearInsidePlayers()
    {
        List<Player> players = new(_insidePlayers);

        _insidePlayers.Clear();

        foreach (var player in players)
        {
            player.Parent = null;
        }
    }

    protected void StartPlayerDamage()
    {
        if (_damageTimer.Id != 0) return;

        _damageTimer = Room.TimerManager.Schedule(_damageIntervalMs, this, static t => t.DamageInsidePlayers());
    }

    protected void StopPlayerDamage()
    {
        if (_damageTimer.Id == 0) return;

        Room.TimerManager.Cancel(_damageTimer);
        _damageTimer = default;
    }

    // 내부의 플레이어에게 초당 데미지
    private void DamageInsidePlayers()
    {
        _damageTimer = Room.TimerManager.Schedule(_damageIntervalMs, this, static t => t.DamageInsidePlayers());

        // 데미지로 HP가 0이 되면 부활 처리되어 멤버십이 변경될 수 있으므로 복사본을 순회한다
        List<Player> players = new(_insidePlayers);

        foreach (var player in players)
        {
            player.ApplyDamage(Damage);
        }
    }

    // 로비 복귀 등 도구를 초기 상태로 되돌린다 (ClearKitchenEntities에서 호출)
    public override void Reset()
    {
        base.Reset();

        StopPlayerDamage();
        _damageTimer = default;
    }
}