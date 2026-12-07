using Protocol;

namespace Server;

public class ToolHandler : PacketHandlerBase
{
    [PacketHandler(PacketId.C_ToolSpawn)]
    public static void SpawnTool(Session session, PacketPackageInfo package)
    {
        var packet = DeSerialize<ToolSpawnPacket>(package.Body);

        session.Player.PushGameplayJob(session, room =>
        {
            if (room.GenerateTool(packet.ToolId, out var entityId) == null)
            {
                Console.WriteLine($"Room ID: {room.Id}\n Invalid ToolId: {packet.ToolId}");
                return;
            }

            packet.EntityId = entityId;

            room.BroadCast(PacketSerializer.Serialize(packet, true));

            // 재접속 유예 창 재생 목록 기록 (같은 샤드 작업 안에서 관측만 수행)
            room.RecordReplayEvent(new ReplayEventSnapshot()
            {
                Kind = ReplayEventKind.ToolSpawn,
                EntityId = packet.EntityId,
                ToolId = packet.ToolId,
                Position = packet.Position,
                Rotation = packet.Quaternion
            });
        });
    }

    [PacketHandler(PacketId.C_ToolRegister)]
    public static void RegisterTool(Session session, PacketPackageInfo package)
    {
        var packet = DeSerialize<ToolRegisterPacket>(package.Body);

        session.Player.PushGameplayJob(session, room =>
        {
            if (room.GenerateTool(packet.ToolId, out var entityId) == null)
            {
                Console.WriteLine($"Room ID: {room.Id}\n Invalid ToolId: {packet.ToolId}");
                return;
            }

            packet.EntityId = entityId;

            room.BroadCast(PacketSerializer.Serialize(packet, true));

            // 재접속 유예 창 재생 목록 기록 (같은 샤드 작업 안에서 관측만 수행)
            room.RecordReplayEvent(new ReplayEventSnapshot()
            {
                Kind = ReplayEventKind.ToolRegister,
                EntityId = packet.EntityId,
                ToolId = packet.ToolId,
                Position = packet.Position,
                Rotation = packet.Quaternion
            });
        });
    }

    [PacketHandler(PacketId.C_ServeDish)]
    public static void ServeDish(Session session, PacketPackageInfo package)
    {
        var packet = DeSerialize<ServeDishPacket>(package.Body);

        session.Player.PushGameplayJob(session, room =>
        {
            room.ServeDish(packet.EntityId, session.Player);
        });
    }

    [PacketHandler(PacketId.C_ToolPlayerEnter)]
    public static void EnterPot(Session session, PacketPackageInfo package)
    {
        var packet = DeSerialize<ToolPlayerEnterPacket>(package.Body);

        session.Player.PushGameplayJob(session, room =>
        {
            if (room.EnterToolPlayer(packet.ToolEntityId, session.Player))
            {
                room.BroadCast(PacketSerializer.Serialize(packet, true));
            }
        });
    }

    [PacketHandler(PacketId.C_ToolPlayerExit)]
    public static void ExitPot(Session session, PacketPackageInfo package)
    {
        var packet = DeSerialize<ToolPlayerExitPacket>(package.Body);

        session.Player.PushGameplayJob(session, room =>
        {
            if (room.ExitToolPlayer(packet.ToolEntityId, session.Player))
            {
                room.BroadCast(PacketSerializer.Serialize(packet, true));
            }
        });
    }

    [PacketHandler(PacketId.C_PotForceEject)]
    public static void ForceEjectPot(Session session, PacketPackageInfo package)
    {
        var packet = DeSerialize<PotForceEjectPacket>(package.Body);

        session.Player.PushGameplayJob(session, room =>
        {
            room.ForceEjectTool(packet.PotEntityId);
        });
    }

    [PacketHandler(PacketId.C_JumpPadPlayerEnter)]
    public static void EnterJumpPad(Session session, PacketPackageInfo package)
    {
        var packet = DeSerialize<JumpPadPlayerEnterPacket>(package.Body);

        session.Player.PushGameplayJob(session, room =>
        {
            room.EnterJumpPad(packet.PadEntityId);
        });
    }

    [PacketHandler(PacketId.C_JumpPadPlayerExit)]
    public static void ExitJumpPad(Session session, PacketPackageInfo package)
    {
        var packet = DeSerialize<JumpPadPlayerExitPacket>(package.Body);

        session.Player.PushGameplayJob(session, room =>
        {
            room.ExitJumpPad(packet.PadEntityId);
        });
    }

    //[PacketHandler(PacketId.C_PanStoveExit)]
    //public static void PanStoveExit(Session session, PacketPackageInfo package)
    //{
    //    var packet = DeSerialize<PanStoveExitPacket>(package.Body);
    //    var room = session.Player.Room;

    //    room.PushJob(() =>
    //    {
    //        room.LeaveStove(packet.PanEntityId);
    //    });
    //}

    //[PacketHandler(PacketId.C_ClearDish)]
    //public static void ClearDish(Session session, PacketPackageInfo package)
    //{
    //    var packet = DeSerialize<ServeDishPacket>(package.Body);
    //    var room = session.Player.Room;

    //    room.PushJob(() =>
    //    {
    //        if (!room.Entities.TryGetValue(packet.EntityId, out var entity)) return;
    //        if (entity is not Dish dish) return;

    //        dish.Clear();

    //        room.BroadCast(PacketSerializer.Serialize(packet, true));
    //    });
    //}
}
