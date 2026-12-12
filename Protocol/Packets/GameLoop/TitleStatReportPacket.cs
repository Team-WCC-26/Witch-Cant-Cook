using MemoryPack;

namespace Protocol;

/// <summary>
/// 칭호 산정용 스탯 구분 (TitleStatReportPacket.StatType)
/// </summary>
public enum TitleStatType : byte
{
    ChopCount = 0,             // 재료 손질 횟수
    CorrectCookCount = 1,      // 레시피에 맞는 요리 제작 횟수
    WrongCookCount = 2,        // 잘못된 요리 제작 횟수
    SubmitCount = 3,           // 음식 제출 횟수
    KnockoutCount = 4,         // 기절 횟수
    MoveDistance = 5,          // 주방에서 이동한 거리 (m)
    ThrowCount = 6,            // 물건을 던진 횟수
    PotFallCount = 7,          // 마녀의 솥에 빠진 횟수
    OvenStuckCount = 8,        // 오븐에 갇힌 횟수
    TeammateDamage = 9,        // 팀원에게 가한 누적 피해량 (C_PlayerDamage.FromPlayer 플래그로 서버가 직접 카운트 — 이 패킷으로 보고 대상 아님)
    TrashFallCount = 10,       // 쓰레기통에 빠진 횟수
    CarrotFlightDistance = 11, // 당근을 이용해 비행한 거리 (m)
    CornExplosionCount = 12,   // 옥수수 폭발을 일으킨 횟수
    InkHitCount = 13,          // 오징어 먹물을 맞은 횟수
    SalmonStunCount = 14,      // 날치를 기절시킨 횟수
    IngredientBreakCount = 15, // 재료를 깨뜨린 횟수
}

/// <summary>
/// 칭호 분류 (노출 순서: 요리 → 행동 → 재료)
/// </summary>
public enum TitleCategory : byte
{
    Cooking = 0,    // 요리
    Action = 1,     // 행동
    Ingredient = 2, // 재료
}

/// <summary>
/// 클라 → 서버 칭호 스탯 보고
/// <para/> 서버가 직접 관측할 수 없는 스탯(당근 비행 거리/재료 파괴)만 클라가 보고하고, 나머지 타입은 서버가 거부한다
/// </summary>
[MemoryPackable]
[PacketId(PacketId.C_TitleStatReport)]
public partial class TitleStatReportPacket
{
    public TitleStatType StatType { get; set; }
    public float Amount { get; set; }
}

/// <summary>
/// 스테이지 칭호 노출 1건 (칭호 + 획득 플레이어)
/// <para/> StageResultPacket.Titles / StageResultSnapshot.Titles에 노출 순서대로 담긴다 (칭호당 플레이어 1명 배정)
/// </summary>
[MemoryPackable]
public partial class StageTitleResult
{
    public string PlayerId { get; set; }   // 칭호를 획득한 플레이어
    public int TitleId { get; set; }
    public string Name { get; set; }
    public TitleCategory Category { get; set; }
    public string AnimationPoolName { get; set; }
}
