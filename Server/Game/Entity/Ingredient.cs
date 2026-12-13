using Protocol;
using System.Numerics;

namespace Server;

public class Ingredient() : Entity, ICookable, IInteractable
{
    public int IngredientId { get; private set; }
    public IngredientState ProcessState { get; private set; }
    public int Hp { get; private set; }
    public IngredientStatData Stat { get; private set; }
    public IngredientBehaviour? IngredientBehaviour { get; private set; }

    // 룸 재료 풀에 반환된 상태 (재사용 전까지 스냅샷/동기화 대상이 아니다)
    internal bool InPool { get; private set; }

    internal void InitIngredientId(int id)
    {
        IngredientId = id;
        Hp = 0;
        ProcessState = 0;

        if (ServerContext.Instance.DataBase.TryGetIngredientStatById(IngredientId, out var stat))
        {
            Stat = stat;
        }

        IngredientBehaviour = id switch
        {
            11900 => new IngredientCorn(),
            12300 => new IngredientSquid(),
            10900 => new IngredientTomato(),
            11100 => new IngredientSalmon(),
            _ => null
        };

        IngredientBehaviour?.Init(this, Room.TimerManager);
    }

    // 풀에서 대여됨을 표시한다 (InitEntityId가 더티 마스크를 초기화한 뒤 InitIngredientId가 상태를 채운다)
    internal void MarkRented()
    {
        InPool = false;
    }

    // 풀 반환 전 상태 초기화: 참조/스냅샷 데이터를 비우고 더티 마스크를 소비한다
    internal void ResetForPool()
    {
        IngredientBehaviour?.Clear();
        IngredientBehaviour = null;
        IngredientId = 0;
        ProcessState = 0;
        Hp = 0;
        Stat = null!;

        ConsumeDirtyMask();

        InPool = true;
    }

    public override void Destroy()
    {
        base.Destroy();

        IngredientBehaviour?.Clear();
        IngredientBehaviour = null; // Pool 사용하게 되면 반환
    }

    public bool TryCook(IngredientState state)
    {
        if ((ProcessState & state) != 0) return false;

        var DB = ServerContext.Instance.DataBase;

        if ((DB.Ingredients[IngredientId].InvalidProcessFlag & state) != 0) return false;

        ProcessState |= state;
        MakeDirty(DirtyMask.State);

        return true;
    }

    public bool Interact(Player player)
    {
        if (player.HoldingEntity == null)
        {
            player.HoldingEntity = this;
            Parent = player;

            return true;
        }

        if (player.HoldingEntity is Knife knife)
        {
            // 칼로 때릴 때마다 재료 손질 스탯을 카운트한다 (매 타격 1회)
            Room.AddTitleStat(player, TitleStatType.ChopCount, 1);

            Hp += knife.Damage;

            if (Hp >= Stat.Hp) return TryCook(IngredientState.Cut);

            MakeDirty(DirtyMask.Process);

            return true;
        }

        //if (player.HoldingEntity is Dish dish)
        //{
        //    return dish.Insert(this);
        //}

        //if (player.HoldingEntity is not ICombinable combinable) return false;

        //TryCombine(combinable, out var res);

        return false;
    }

    // 틱 스냅샷 재사용 객체
    private readonly CookCompletePacket _cookCompleteSnapshot = new();
    private readonly CookProcessPacket _cookProcessSnapshot = new();

    public override void WriteSnapShot(WorldStatePacket packet, DirtyMask mask)
    {
        base.WriteSnapShot(packet, mask);

        if (mask.HasFlag(DirtyMask.State))
        {
            CookCompletePacket complete = _cookCompleteSnapshot;
            complete.ToolEntityId = (Parent == null) ? -1 : Parent.EntityId;
            complete.IngredientEntityId = EntityId;
            complete.CookType = ProcessState;
            complete.EjectSeed = (int)TimeUtil.NowMs();

            packet.CookCompleteIngredients.Add(complete);
        }
        else if (mask.HasFlag(DirtyMask.Process))
        {
            CookProcessPacket process = _cookProcessSnapshot;
            process.EntityId = EntityId;
            process.Process = 1.0f * Hp / Stat.Hp;

            packet.CookProcessIngredients.Add(process);
        }
    }

    public void OnPickup(Player player)
    {
        if (IngredientBehaviour is IPickupHandler handler)
        {
            BroadCastResult(handler.OnPickUp(player));
        }
    }

    public void OnDrop()
    {
        if (IngredientBehaviour is IDropHandler handler)
        {
            BroadCastResult(handler.OnDrop());
        }
    }

    public void OnCollision(Player? reporter)
    {
        if (IngredientBehaviour is ICollisionHandler handler)
        {
            BroadCastResult(handler.OnCollision(reporter));
        }
    }

    private void BroadCastResult(byte[]? packet)
    {
        if (packet == null) return;

        Room.BroadCast(packet);
    }
}
