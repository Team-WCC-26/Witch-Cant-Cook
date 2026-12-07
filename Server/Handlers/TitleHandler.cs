using Protocol;

namespace Server;

public class TitleHandler : PacketHandlerBase
{
    // 클라 보고는 서버가 직접 관측할 수 없는 스탯만 받는다 (TeammateDamage는 C_PlayerDamage.FromPlayer로 서버가 직접 카운트한다)
    [PacketHandler(PacketId.C_TitleStatReport)]
    public static void ReportTitleStat(Session session, PacketPackageInfo package)
    {
        var packet = DeSerialize<TitleStatReportPacket>(package.Body);

        session.Player.PushGameplayJob(session, room =>
        {
            switch (packet.StatType)
            {
                case TitleStatType.CarrotFlightDistance:
                case TitleStatType.IngredientBreakCount:
                    break;

                default:
                    return;
            }

            // 비정상적으로 큰 보고와 유한하지 않은 값(NaN/Infinity)은 무시한다
            if (!float.IsFinite(packet.Amount) || packet.Amount <= 0f || packet.Amount > 1000f) return;

            // 스탯 윈도우/룸 멤버십 검증은 AddTitleStat 내부에서 수행한다
            room.AddTitleStat(session.Player, packet.StatType, packet.Amount);
        });
    }
}
