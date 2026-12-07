using Protocol;

namespace Server;

/// <summary>
/// 칭호 달성 조건 구분 (서버 전용 — 프로토콜에는 노출하지 않는다)
/// </summary>
public enum TitleConditionType
{
    Max,   // 내 수치가 상대보다 많을 때 (엄격 비교, 상대 없으면 후보 없음)
    Range, // 내 수치가 [Min, Max] 구간 안일 때
    Zero,  // 내 수치가 0일 때
}

/// <summary>
/// 칭호 정의 (Notion "요리 칭호 모음" 데이터 기반)
/// </summary>
public sealed class TitleDefinition
{
    public readonly int Id;
    public readonly string Name;
    public readonly TitleCategory Category;
    public readonly TitleStatType StatType;
    public readonly TitleConditionType ConditionType;
    public readonly float Min;   // Range 전용 하한
    public readonly float Max;   // Range 전용 상한
    public readonly int Weight;  // 우선순위 가중치 (TitleWeight)
    public readonly string AnimationPoolName = ""; // 애니메이션 풀은 미확정이므로 빈 문자열로 전송된다
    public readonly (float StatValue, float Score)[] ScorePoints; // statValue→점수 구간 (모든 구간 값은 초기 튜닝값)

    // Max 조건(상대 비교형) 여부
    public bool IsComparison => ConditionType == TitleConditionType.Max;

    public TitleDefinition(int id, string name, TitleCategory category, TitleStatType statType,
        TitleConditionType conditionType, float min, float max, int weight,
        (float StatValue, float Score)[] scorePoints)
    {
        Id = id;
        Name = name;
        Category = category;
        StatType = statType;
        ConditionType = conditionType;
        Min = min;
        Max = max;
        Weight = weight;
        ScorePoints = scorePoints;
    }
}

/// <summary>
/// 요리 칭호 정의 DB와 점수 계산기
/// </summary>
public static class TitleDatabase
{
    // 칭호 점수 공통 설정 (초기값 — 플레이 테스트 후 조정)
    public static class Config
    {
        public static readonly float PriorityBonus = 5f;                  // FinalScore = 점수 + Weight × PriorityBonus
        public static readonly float ComparisonBaseMultiplier = 1f;       // 상대 비교형 점수 보정 기본 배율
        public static readonly float ComparisonDifferenceMultiplier = 1f; // 상대 차이 비율 가중 배율
    }

    public static IReadOnlyList<TitleDefinition> Titles { get; } = new TitleDefinition[]
    {
        // === 요리 ===
        new(1, "칼질 장인", TitleCategory.Cooking, TitleStatType.ChopCount, TitleConditionType.Max, 0f, 0f, 3,
            new (float StatValue, float Score)[] { (0f, 0f), (20f, 40f), (50f, 80f), (100f, 100f) }),
        new(2, "배달부", TitleCategory.Cooking, TitleStatType.CorrectCookCount, TitleConditionType.Max, 0f, 0f, 3,
            new (float StatValue, float Score)[] { (0f, 0f), (3f, 50f), (8f, 100f) }),
        new(3, "환경파괴범", TitleCategory.Cooking, TitleStatType.WrongCookCount, TitleConditionType.Max, 0f, 0f, 2,
            new (float StatValue, float Score)[] { (0f, 0f), (2f, 50f), (5f, 100f) }),
        new(4, "평화주의자", TitleCategory.Cooking, TitleStatType.ChopCount, TitleConditionType.Range, 0f, 2f, 1,
            new (float StatValue, float Score)[] { (0f, 0f), (20f, 40f), (50f, 80f), (100f, 100f) }),
        new(5, "베짱이", TitleCategory.Cooking, TitleStatType.SubmitCount, TitleConditionType.Range, 0f, 1f, 1,
            new (float StatValue, float Score)[] { (0f, 0f), (5f, 50f), (15f, 100f) }),

        // === 행동 ===
        new(6, "불사신", TitleCategory.Action, TitleStatType.KnockoutCount, TitleConditionType.Zero, 0f, 0f, 1,
            new (float StatValue, float Score)[] { (0f, 0f), (3f, 50f), (8f, 100f) }),
        new(7, "환자", TitleCategory.Action, TitleStatType.KnockoutCount, TitleConditionType.Max, 0f, 0f, 1,
            new (float StatValue, float Score)[] { (0f, 0f), (3f, 50f), (8f, 100f) }),
        new(8, "마라토너", TitleCategory.Action, TitleStatType.MoveDistance, TitleConditionType.Max, 0f, 0f, 3,
            new (float StatValue, float Score)[] { (0f, 0f), (100f, 40f), (300f, 80f), (600f, 100f) }),
        new(9, "망부석", TitleCategory.Action, TitleStatType.MoveDistance, TitleConditionType.Range, 0f, 50f, 2, // 이동 거리 기준 미확정 → 임시로 0~50m
            new (float StatValue, float Score)[] { (0f, 0f), (100f, 40f), (300f, 80f), (600f, 100f) }),
        new(10, "야구선수", TitleCategory.Action, TitleStatType.ThrowCount, TitleConditionType.Max, 0f, 0f, 3,
            new (float StatValue, float Score)[] { (0f, 0f), (5f, 50f), (15f, 100f) }),
        new(11, "목욕 애호가", TitleCategory.Action, TitleStatType.PotFallCount, TitleConditionType.Max, 0f, 0f, 1,
            new (float StatValue, float Score)[] { (0f, 0f), (2f, 60f), (5f, 100f) }),
        new(12, "사우나 애호가", TitleCategory.Action, TitleStatType.OvenStuckCount, TitleConditionType.Max, 0f, 0f, 1,
            new (float StatValue, float Score)[] { (0f, 0f), (2f, 60f), (5f, 100f) }),
        new(13, "팀킬 전문가", TitleCategory.Action, TitleStatType.TeammateDamage, TitleConditionType.Max, 0f, 0f, 2,
            new (float StatValue, float Score)[] { (0f, 0f), (50f, 60f), (200f, 100f) }),
        new(14, "시궁쥐", TitleCategory.Action, TitleStatType.TrashFallCount, TitleConditionType.Max, 0f, 0f, 1,
            new (float StatValue, float Score)[] { (0f, 0f), (2f, 60f), (5f, 100f) }),

        // === 재료 ===
        new(15, "당근 파일럿", TitleCategory.Ingredient, TitleStatType.CarrotFlightDistance, TitleConditionType.Max, 0f, 0f, 2,
            new (float StatValue, float Score)[] { (0f, 0f), (100f, 50f), (400f, 100f) }),
        new(16, "폭파광", TitleCategory.Ingredient, TitleStatType.CornExplosionCount, TitleConditionType.Max, 0f, 0f, 1,
            new (float StatValue, float Score)[] { (0f, 0f), (2f, 60f), (5f, 100f) }),
        new(17, "먹물 샤워", TitleCategory.Ingredient, TitleStatType.InkHitCount, TitleConditionType.Max, 0f, 0f, 3,
            new (float StatValue, float Score)[] { (0f, 0f), (2f, 60f), (6f, 100f) }),
        new(18, "낚시꾼", TitleCategory.Ingredient, TitleStatType.SalmonStunCount, TitleConditionType.Max, 0f, 0f, 3,
            new (float StatValue, float Score)[] { (0f, 0f), (2f, 60f), (5f, 100f) }),
        new(19, "수전증", TitleCategory.Ingredient, TitleStatType.IngredientBreakCount, TitleConditionType.Max, 0f, 0f, 2,
            new (float StatValue, float Score)[] { (0f, 0f), (2f, 60f), (5f, 100f) }),
    };

    /// <summary>
    /// statValue를 칭호 점수 구간(0~100)에 선형 보간한다
    /// <para/> 범위 밖 값은 가장 가까운 끝점 점수로 clamp한다
    /// </summary>
    public static float ComputeValueScore(TitleDefinition title, float statValue)
    {
        (float StatValue, float Score)[] points = title.ScorePoints;

        if (points.Length == 0) return 0f;

        // 범위 밖(하한 이하): 첫 끝점 점수
        if (statValue <= points[0].StatValue) return points[0].Score;

        (float StatValue, float Score) last = points[^1];

        // 범위 밖(상한 이상): 마지막 끝점 점수
        if (statValue >= last.StatValue) return last.Score;

        for (int i = 1; i < points.Length; i++)
        {
            (float StatValue, float Score) prev = points[i - 1];
            (float StatValue, float Score) next = points[i];

            if (statValue > next.StatValue) continue;

            // 구간 [prev, next]에서 선형 보간
            float span = next.StatValue - prev.StatValue;

            if (span <= 0f) return next.Score;

            float t = (statValue - prev.StatValue) / span;

            return prev.Score + (next.Score - prev.Score) * t;
        }

        return last.Score;
    }
}
