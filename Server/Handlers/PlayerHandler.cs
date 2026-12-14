using System.Buffers;
using MemoryPack;
using Protocol;
using System.Numerics;

namespace Server;

public class PlayerHandler : PacketHandlerBase
{
    // 수신 스레드마다 이동 패킷 역직렬화용 인스턴스를 하나만 두고 재사용한다
    [ThreadStatic]
    private static PlayerMovementPacket? _moveScratch;

    [PacketHandler(PacketId.C_PlayerMove)]
    public static void UpdateMove(Session session, PacketPackageInfo package)
    {
        // 스크래치는 수신 스레드 전용이므로 역직렬화와 값 복사가 동기로 끝나는 동안 다른 수신 처리와 겹치지 않는다
        PlayerMovementPacket? scratch = _moveScratch ??= new();

        ReadOnlySequence<byte> body = package.Body;

        // 매 패킷마다 새 인스턴스를 만들지 않고 기존 인스턴스에 역직렬화한다
        _ = MemoryPackSerializer.Deserialize<PlayerMovementPacket>(in body, ref scratch, null);

        // null 오브젝트 헤더를 받으면 역직렬화 결과가 null이 될 수 있으므로 방어적으로 걸러낸다
        if (scratch == null) return;

        // 큐에 넣은 작업은 핸들러가 반환된 뒤 실행될 수 있으므로 스크래치는 캡처하지 않고 값만 복사한다
        Vector3 position = scratch.Position;
        Quaternion rotation = scratch.Rotation;
        PlayerCombinedState state = scratch.CombinedState;

        session.Player.PushGameplayJob(session, room =>
        {
            Vector3 previousPosition = session.Player.Position;

            session.Player.Position = position;
            session.Player.Rotation = rotation;
            session.Player.State = state;

            // 주방 이동 거리를 칭호 스탯으로 누적한다 (위치가 변했을 때만)
            float moveDistance = Vector3.Distance(previousPosition, position);

            // 리스폰 순간이동으로 판정되는 큰 델타는 이동 거리 측정에서 제외한다 (래그돌 소규모 이동은 정상 카운트)
            bool skipMoveDelta = session.Player.ConsumeSkipNextMoveDelta(moveDistance);

            if (moveDistance > 0f && !skipMoveDelta && float.IsFinite(moveDistance))
            {
                room.AddTitleStat(session.Player, TitleStatType.MoveDistance, moveDistance);
            }

            if (state.Interaction == PlayerInteraction.Drop &&
                session.Player.HoldingEntity is Pan pan &&
                !pan.IsDestroyed &&
                pan.Ingredient is Ingredient ingredient &&
                !ingredient.IsDestroyed)
            {
                ingredient.Parent = null;

                pan.CancelCook(); // 재료가 배출되었으므로 진행 중인 조리를 중지한다

                PanEjectPacket ejectPacket = new()
                {
                    PanEntityId = pan.EntityId,
                    IngredientEntityId = ingredient.EntityId,
                    Position = session.Player.Position,
                    EjectSeed = (int)TimeUtil.NowMs()
                };

                room.BroadCastPacket(ejectPacket);

                // 재접속 유예 창 재생 목록 기록 (같은 샤드 작업 안에서 관측만 수행)
                room.RecordReplayEvent(new ReplayEventSnapshot()
                {
                    Kind = ReplayEventKind.PanEject,
                    EntityId = ejectPacket.PanEntityId,
                    RelatedEntityId = ejectPacket.IngredientEntityId,
                    Position = ejectPacket.Position,
                    Seed = ejectPacket.EjectSeed
                });
            }
        });
    }

    [PacketHandler(PacketId.C_PlayerDamage)]
    public static void DamagePlayer(Session session, PacketPackageInfo package) // TODO => 본인이 맞았다고 판정된것만 적용할건지 정해야함
    {
        var packet = DeSerialize<PlayerDamagePacket>(package.Body);

        if (packet.PlayerId != session.Player.PlayerId) return;

        session.Player.PushGameplayJob(session, room =>
        {
            int damage = Math.Min(packet.Damage, Player.MaxHp);
            int beforeHp = session.Player.Hp;

            session.Player.ApplyDamage(damage);

            // 피해 출처가 다른 플레이어면 팀킬 스탯을 가해한 상대 플레이어에게 귀속한다
            // (데미지 보고는 받는 사람만 하므로 받는 사람의 출처 판정으로 가해자를 특정한다. 실제로 체감한 피해량만 누적)
            int applied = Math.Min(damage, beforeHp);

            if (packet.FromPlayer && applied > 0)
            {
                foreach (var other in room.Players)
                {
                    if (ReferenceEquals(other, session.Player)) continue;

                    room.AddTitleStat(other, TitleStatType.TeammateDamage, applied);
                }
            }
        });
    }

    [PacketHandler(PacketId.C_CostumeChange)]
    public static void ChangeCostume(Session session, PacketPackageInfo package)
    {
        if (session?.Player?.Room == null) return;

        var packet = DeSerialize<CostumeChangePacket>(package.Body);

        // 클라가 보낸 PlayerId는 신뢰하지 않고 세션의 플레이어로 덮어쓴다
        packet.PlayerId = session.Player.PlayerId;

        session.Player.PushGameplayJob(session, room =>
        {
            // 후발 참가자 동기화를 위해 서버에도 저장한다 (DB 연동 전까지 세션 수명 유지)
            session.Player.Costume = packet.Costume;

            room.BroadCastPacket(packet);
        });
    }
}
