using Protocol;

namespace Server;

public class Pot() : ContainerTool(new MultiSlotStorage()), IFixedTool
{
    private const long _ejectDelayMs = 1000;
    private const int _trashIngredientId = 99999;

    private readonly HashSet<Entity> _autoEjectTargets = new();

    private bool _isCooking;
    private Dish? _cookingDish;
    private Player? _cookPlayer; // 조리 시작을 트리거한 dish 제출 주체 (조리 결과 스탯 귀속용)
    private TimerHandle _cookTimer;
    private TimerHandle _autoEjectTimer;

    private TimerManager _timerManager => Room.TimerManager;

    public bool IsCooking => _isCooking;

    // 조리 완료까지 남은 시간 (조리 중이 아니면 0) — 재접속 스냅샷 수집용
    public long GetCookRemainingMs()
    {
        if (!_isCooking) return 0;

        return _timerManager.RemainingTime(_cookTimer);
    }

    public override bool Interact(Player player)
    {
        // 삽입은 C_EntityInsert, 꺼내기는 조리 완료/강제 배출로만 가능
        return false;
    }

    public override bool Insert(Entity entity, Player? byPlayer = null)
    {
        if (entity == null || entity.IsDestroyed) return false;
        if (entity is Player) return false;
        if (!base.Insert(entity, byPlayer)) return false;

        if (_isCooking) return true;

        if (entity is Ingredient) return true;

        if (entity is Dish dish && dish.First == null && TryStartCook(dish))
        {
            // dish 삽입이 조리 시작 트리거일 때 제출 주체를 기록한다 (byPlayer가 null이어도 기록)
            _cookPlayer = byPlayer;

            return true;
        }

        PendAutoEject(entity);

        return true;
    }

    public override bool Remove(Entity entity)
    {
        _autoEjectTargets.Remove(entity);

        if (entity == _cookingDish)
        {
            CancelCook();
        }

        return base.Remove(entity);
    }

    public override bool AddPlayer(Player player)
    {
        if (!base.AddPlayer(player)) return false;

        if (InsidePlayers.Count >= 2) ForceEject();

        return true;
    }

    public override bool RemovePlayer(Player player)
    {
        var res = base.RemovePlayer(player);

        return res;
    }

    public void ForceEject()
    {
        CancelCook();

        EjectAll();
    }

    // 로비 복귀 등 도구를 초기 상태로 되돌린다 (ClearKitchenEntities에서 호출)
    public override void Reset()
    {
        base.Reset();

        CancelCook();
        CancelAutoEject();

        _cookPlayer = null;
    }

    private bool TryStartCook(Dish dish)
    {
        float maxHp = 0;
        bool hasIngredient = false;

        foreach (var entity in _storage)
        {
            if (entity == dish) break;

            if (entity is Ingredient ingredient)
            {
                hasIngredient = true;
                maxHp = MathF.Max(maxHp, ingredient.Stat.Hp);
            }
        }

        if (!hasIngredient) return false;

        CancelAutoEject();

        _isCooking = true;
        _cookingDish = dish;

        long delayMs = (long)MathF.Ceiling(maxHp / Damage * 1000);

        _cookTimer = _timerManager.Schedule(delayMs, this, static t => t.CompleteCook());

        CookStartPacket packet = new()
        {
            ToolEntityId = EntityId,
            CookingTimeMs = delayMs
        };

        Room.BroadCast(PacketSerializer.Serialize(packet, true));

        return true;
    }

    private void CompleteCook()
    {
        _cookTimer = default;

        if (!_isCooking) return;

        if (_cookingDish == null || !_storage.Contains(_cookingDish))
        {
            CancelCook();
            return;
        }

        var dish = _cookingDish;

        List<Ingredient> targets = new();

        foreach (var entity in _storage)
        {
            if (entity == dish) break;

            if (entity is Ingredient ingredient && !ingredient.IsDestroyed)
            {
                targets.Add(ingredient);
            }
        }

        RecipeKey recipeKey = new(targets.Select(i => new IngredientStatePair(i.IngredientId, i.ProcessState)));

        if (!ServerContext.Instance.DataBase.IngredientCombinations.TryGetValue(recipeKey, out var resultId))
        {
            resultId = _trashIngredientId;
        }

        // 조리 주체에게 요리 결과 스탯을 귀속한다 (주체를 알 수 없으면 카운트하지 않는다)
        if (_cookPlayer != null)
        {
            if (resultId == _trashIngredientId)
            {
                Room.AddTitleStat(_cookPlayer, TitleStatType.WrongCookCount, 1);
            }
            else
            {
                Room.AddTitleStat(_cookPlayer, TitleStatType.CorrectCookCount, 1);
            }
        }

        Ingredient result = Room.GenerateIngredient(resultId, out _);

        IngredientSpawnPacket spawnPacket = new()
        {
            EntityId = result.EntityId,
            IngredientID = resultId
        };

        Room.BroadCast(PacketSerializer.Serialize(spawnPacket, true));

        _isCooking = false;
        _cookingDish = null;
        _cookPlayer = null;

        dish.Insert(result);

        foreach (var ingredient in targets)
        {
            ingredient.Destroy();
        }

        PotCookCompletePacket completePacket = new()
        {
            PotEntityId = EntityId,
            DishEntityId = dish.EntityId,
            ResultIngredientId = resultId
        };

        Room.BroadCast(PacketSerializer.Serialize(completePacket, true));

        EjectAll();
    }

    private void EjectAll()
    {
        CancelAutoEject();

        if (_storage.Count == 0 && InsidePlayers.Count == 0) return;

        List<Entity> ejectEntities = new(_storage);
        List<Player> ejectPlayers = new(InsidePlayers);

        foreach (var entity in ejectEntities)
        {
            if (entity.Parent == this)
            {
                entity.Parent = null;
            }
        }

        _storage.Clear();
        ClearInsidePlayers();
        StopPlayerDamage();

        BroadCastEject(ejectEntities, ejectPlayers);
    }

    private void PendAutoEject(Entity entity)
    {
        _autoEjectTargets.Add(entity);

        if (_autoEjectTimer.Id != 0) return;

        _autoEjectTimer = _timerManager.Schedule(_ejectDelayMs, this, static t => t.AutoEject());
    }

    private void AutoEject()
    {
        _autoEjectTimer = default;

        if (_isCooking)
        {
            _autoEjectTargets.Clear();
            return;
        }

        if (_autoEjectTargets.Count == 0) return;

        List<Entity> ejectTargets = new();

        foreach (var entity in _autoEjectTargets)
        {
            if (_storage.Contains(entity) && !entity.IsDestroyed)
            {
                ejectTargets.Add(entity);
            }
        }

        _autoEjectTargets.Clear();

        if (ejectTargets.Count == 0) return;

        foreach (var entity in ejectTargets)
        {
            if (entity.Parent == this)
            {
                entity.Parent = null;
            }
        }

        BroadCastEject(ejectTargets, new List<Player>());
    }

    private void BroadCastEject(List<Entity> entities, List<Player> players)
    {
        PotEjectPacket packet = new()
        {
            PotEntityId = EntityId,
            EjectSeed = (int)TimeUtil.NowMs(),
            EjectDelayMs = _ejectDelayMs
        };

        foreach (var player in players)
        {
            packet.PlayerIds.Add(player.PlayerId);
        }

        foreach (var entity in entities)
        {
            packet.EntityIds.Add(entity.EntityId);
        }

        Room.BroadCast(PacketSerializer.Serialize(packet, true));

        // 재접속 유예 창 재생 목록 기록 (방출 지점과 같은 샤드 작업/Tick 안에서 관측만 수행)
        ReplayEventSnapshot replayEvent = new()
        {
            Kind = ReplayEventKind.PotEject,
            EntityId = packet.PotEntityId,
            Seed = packet.EjectSeed,
            DelayMs = packet.EjectDelayMs
        };

        replayEvent.EntityIds.AddRange(packet.EntityIds);
        replayEvent.PlayerIds.AddRange(packet.PlayerIds);

        Room.RecordReplayEvent(replayEvent);
    }

    private void CancelCook()
    {
        if (!_isCooking) return;

        _timerManager.Cancel(_cookTimer);
        _cookTimer = default;

        _isCooking = false;
        _cookingDish = null;
        _cookPlayer = null;
    }

    private void CancelAutoEject()
    {
        if (_autoEjectTimer.Id != 0)
        {
            _timerManager.Cancel(_autoEjectTimer);
            _autoEjectTimer = default;
        }

        _autoEjectTargets.Clear();
    }
}
