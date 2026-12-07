using Protocol;
using System.Numerics;

namespace Server;

public sealed class IngredientCorn : IngredientBehaviour, ICollisionHandler
{
    private const long _expoldeDelayMs = 3000;
    private const int _popcornId = 12400;

    private bool _triggered;
    private Player? _triggerReporter; // 충돌을 일으킨 플레이어 (폭발 시 들고 있는 플레이어가 없을 때 귀속 대상)

    public override void OnEnable()
    {
        _triggered = false;
        _triggerReporter = null;
    }

    public byte[]? OnCollision(Player? reporter)
    {
        if (_triggered || !Enabled) return null;

        _triggered = true;
        _triggerReporter = reporter;

        TimerManager.Schedule(_expoldeDelayMs, this, static c => c.Explode());

        IngredientCornExplodeStartPacket packet = new()
        {
            EntityId = Ingredient.EntityId,
            ExplosionDelayMs = _expoldeDelayMs,
        };

        return Serialize(packet);
    }

    private void Explode()
    {
        Vector3? explosionOrigin = null;

        if (Ingredient.Parent is Player holder)
        {
            explosionOrigin = holder.Position;
        }

        Broadcast(new IngredientCornPacket
        {
            EntityId = Ingredient.EntityId,
            ExplosionSeed = EffectSeed(),
            ExplosionOrigin = explosionOrigin
        });

        // 폭발 귀속: 들고 있는 플레이어를 우선하고 없으면 충돌을 일으킨 플레이어에게 귀속한다
        Player? culprit = Ingredient.Parent as Player ?? _triggerReporter;

        if (culprit != null)
        {
            Ingredient.Room.AddTitleStat(culprit, TitleStatType.CornExplosionCount, 1);
        }

        Ingredient.InitIngredientId(_popcornId);
    }
}
