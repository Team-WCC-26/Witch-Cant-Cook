using Protocol;

namespace Server;

public class Pan() : CookingTool(new SingleSlotStorage())
{
    public override Entity? Parent 
    {
        get => base.Parent;
        set
        {
            base.Parent = value;

            if (_parent is Stove)
            {
                SetCookEnable(true);
                StartCook();
            }
            else
            {
                SetCookEnable(false);
                PauseCook();
            }
        }
    }

    protected override IngredientState _cookState => IngredientState.Grilled;

    public override bool Interact(Player player)
    {
        if (player.HoldingEntity == null)
        {
            player.HoldingEntity = this;
            Parent = player;

            return true;
        }

        if (player.HoldingEntity is Dish dish && _timerManager.RemainingTime(_cookTimer) <= 0)
        {
            return dish.Insert(Ingredient);
        }

        return Insert(player.HoldingEntity);
    }

    public override bool Insert(Entity entity, Player? byPlayer = null)
    {
        if (!base.Insert(entity, byPlayer)) return false;

        StartCook();

        return true;
    }

    //public bool LeaveStove()
    //{
    //    if (Parent is not Stove) return false;

    //    Parent = null;

    //    PauseCook();

    //    return true;
    //}

    private void PauseCook()
    {
        if (_timerManager.Pause(_cookTimer))
        {
            CookPausePacket pausePacket = new()
            {
                ToolEntityId = EntityId
            };

            Room.BroadCast(PacketSerializer.Serialize(pausePacket, true));
        }
    }
}