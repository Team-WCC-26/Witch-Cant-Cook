using Protocol;

namespace Server;

/// <summary>
/// 스테이지 정산 시점의 칭호 선정기
/// <para/> 각 플레이어는 요리→행동→재료 순서로 3회 노출되며, 두 플레이어는 독립 계산한다
/// <para/> 반드시 PushJob(샤드 작업) 안에서 호출해 일관 시점에 계산해야 한다
/// </summary>
public static class TitleEvaluator
{
    // 노출 순서 (1st=요리, 2nd=행동, 3rd=재료)
    private static readonly TitleCategory[] _exposureOrder =
    {
        TitleCategory.Cooking, TitleCategory.Action, TitleCategory.Ingredient
    };

    // 분류 조건을 통과한 후보 (계산 중간값 보관용)
    private sealed class Candidate
    {
        public TitleDefinition Title = null!;
        public float StatValue;
        public float ValueScore;
        public float FinalScore;

        public Candidate(TitleDefinition title, float statValue, float valueScore, float finalScore)
        {
            Title = title;
            StatValue = statValue;
            ValueScore = valueScore;
            FinalScore = finalScore;
        }
    }

    // 플레이어별 칭호 결과를 계산한다 (플레이어가 없으면 빈 목록)
    public static List<PlayerTitleResult> Select(IReadOnlyList<Player> players, Random random)
    {
        List<PlayerTitleResult> results = new(players.Count);

        foreach (var player in players)
        {
            results.Add(SelectForPlayer(player, FindOpponent(players, player), random));
        }

        return results;
    }

    // 한 플레이어의 칭호를 선정한다
    private static PlayerTitleResult SelectForPlayer(Player player, Player? opponent, Random random)
    {
        List<Candidate> candidates = new(TitleDatabase.Titles.Count);

        foreach (var title in TitleDatabase.Titles)
        {
            Candidate? candidate = EvaluateCandidate(title, player.TitleStat.Get(title.StatType), opponent);

            if (candidate != null) candidates.Add(candidate);
        }

        HashSet<int> selectedIds = new();
        HashSet<TitleCategory> selectedCategories = new(); // 분류별 슬롯은 각 분류 최대 1회
        List<StageTitleInfo> titles = new(_exposureOrder.Length);

        foreach (var category in _exposureOrder)
        {
            // 해당 분류의 미선택 후보 중 최고점을 찾는다
            Candidate? best = FindBest(candidates, selectedIds, selectedCategories, category, random);

            // 해당 분류에 후보가 없으면 아직 선택되지 않은 다른 분류의 후보 중 최고점 (노출 순서는 유지)
            if (best == null)
            {
                best = FindBest(candidates, selectedIds, selectedCategories, null, random);
            }

            // 남은 미선택 분류의 후보도 없으면 슬롯을 비워둔다
            if (best == null) break;

            selectedIds.Add(best.Title.Id);
            selectedCategories.Add(best.Title.Category);

            titles.Add(new StageTitleInfo()
            {
                TitleId = best.Title.Id,
                Name = best.Title.Name,
                Category = best.Title.Category,
                AnimationPoolName = best.Title.AnimationPoolName
            });
        }

        return new PlayerTitleResult()
        {
            PlayerId = player.PlayerId,
            Titles = titles
        };
    }

    // 칭호 조건 평가 후보를 만든다 (조건을 만족하지 않으면 null)
    private static Candidate? EvaluateCandidate(TitleDefinition title, float statValue, Player? opponent)
    {
        float? opponentValue = (opponent != null) ? opponent.TitleStat.Get(title.StatType) : null;

        switch (title.ConditionType)
        {
            case TitleConditionType.Max:
                // 상대 비교형: 내 수치 > 0 이고 상대보다 엄격히 커야 한다 (상대가 없으면 후보 없음)
                if (statValue <= 0f || opponentValue == null || statValue <= opponentValue.Value) return null;
                break;

            case TitleConditionType.Range:
                if (statValue < title.Min || statValue > title.Max) return null;
                break;

            case TitleConditionType.Zero:
                if (statValue != 0f) return null;
                break;
        }

        float valueScore = TitleDatabase.ComputeValueScore(title, statValue);
        float finalScore = valueScore;

        if (title.IsComparison)
        {
            // Max(상대 비교형) 보정: 상대와의 차이 비율만큼 점수를 증폭한다
            float differenceRatio = (statValue - opponentValue!.Value) / MathF.Max(statValue, 1f);

            finalScore = valueScore * (TitleDatabase.Config.ComparisonBaseMultiplier
                + differenceRatio * TitleDatabase.Config.ComparisonDifferenceMultiplier);
        }

        finalScore += title.Weight * TitleDatabase.Config.PriorityBonus;

        return new Candidate(title, statValue, valueScore, finalScore);
    }

    // 미선택 후보 중 최고점 후보를 찾는다 (category가 null이면 아직 선택되지 않은 모든 분류를 대상으로 한다)
    private static Candidate? FindBest(List<Candidate> candidates, HashSet<int> selectedIds,
        HashSet<TitleCategory> selectedCategories, TitleCategory? category, Random random)
    {
        Candidate? best = null;

        foreach (var candidate in candidates)
        {
            if (selectedIds.Contains(candidate.Title.Id)) continue;

            // 이미 슬롯을 채운 분류의 후보는 폴백 대상에서 제외한다
            if (selectedCategories.Contains(candidate.Title.Category)) continue;

            if (category != null && candidate.Title.Category != category) continue;

            if (IsBetter(candidate, best, random)) best = candidate;
        }

        return best;
    }

    // 최고점 비교: FinalScore → TitleWeight → ValueScore 순으로, 모두 동점이면 랜덤
    private static bool IsBetter(Candidate candidate, Candidate? best, Random random)
    {
        if (best == null) return true;
        if (candidate.FinalScore != best.FinalScore) return candidate.FinalScore > best.FinalScore;
        if (candidate.Title.Weight != best.Title.Weight) return candidate.Title.Weight > best.Title.Weight;
        if (candidate.ValueScore != best.ValueScore) return candidate.ValueScore > best.ValueScore;

        return random.Next(2) == 0; // 완전 동점은 랜덤으로 결정
    }

    // 비교 상대를 찾는다 (혼자 플레이하면 null)
    private static Player? FindOpponent(IReadOnlyList<Player> players, Player player)
    {
        foreach (var other in players)
        {
            if (!ReferenceEquals(other, player)) return other;
        }

        return null;
    }
}
