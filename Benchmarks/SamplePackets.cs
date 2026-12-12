using System.Numerics;
using Protocol;

namespace Benchmarks;

// 벤치마크용 대표 패킷. 1,500명 측정에서 S_WorldState 평균 크기가 약 195바이트였으므로
// 플레이어 2명 + 이벤트 몇 건으로 실제와 비슷한 크기를 만든다.
public static class SamplePackets
{
    public static WorldStatePacket Create()
    {
        WorldStatePacket packet = new()
        {
            Tick = 12345
        };

        packet.Players.Add(CreatePlayer("player-a", 12.34f, 2.0f, -30.5f, true));
        packet.Players.Add(CreatePlayer("player-b", -4.5f, 3.1f, 8.25f, false));

        packet.PickupEntities.Add(new EntityPickupPacket
        {
            EntityId = 42,
            PlayerID = "player-a"
        });

        packet.ParentChangedEntities.Add(new EntityChangeParentPacket
        {
            EntityId = 77,
            ParentEntityId = 42
        });

        packet.CookProcessIngredients.Add(new CookProcessPacket
        {
            EntityId = 77,
            Process = 0.65f
        });

        return packet;
    }

    private static PlayerMovementPacket CreatePlayer(string playerId, float x, float y, float z, bool isRun)
    {
        return new PlayerMovementPacket
        {
            PlayerId = playerId,
            Position = new Vector3(x, y, z),
            Rotation = Quaternion.CreateFromAxisAngle(Vector3.UnitY, 1.25f),
            CombinedState = new PlayerCombinedState(
                PlayerPhysicalMode.Default,
                new Vector2(0.6f, 0.8f),
                isRun,
                PlayerInteraction.None,
                CatchableObjType.Ingredient)
        };
    }
}
