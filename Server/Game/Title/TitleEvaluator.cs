using Protocol;

namespace Server;

/// <summary>
/// 스테이지 정산 시점의 칭호 선정기
/// <para/> 스테이지당 3칸(요리→행동→재료)을 각각 1건씩 노출하며, 각 칭호는 플레이어 1명에게만 배정된다
/// <para/> 같은 칭호는 스테이지 전체에서 1회만 노출되고, 같은 플레이어가 여러 칭호를 받는 것은 허용된다
/// <para/> 반드시 PushJob(샤드 작업) 안에서 호출해 일관 시점에 계산해야 한다
/// </summary>
public static class TitleEvaluator
{
    // 노출 슬롯 순서 (1st=요리, 2nd=행동, 3rd=재료)
    private static readonly TitleCategory[] _slotOrder =
    {
        TitleCategory.Cooking, TitleCategory.Action, TitleCategory.Ingredient
    };

    // (플레이어, 칭호) 후보 (계산 중간값 보관용)
    private sealed class Candidate
    {
        public Player Owner = null!;
        public TitleDefinition Title = null!;
        public float StatValue;
        public float ValueScore;
        public float FinalScore;

        public Candidate(Player owner, TitleDefinition title, float statValue, float valueScore, float finalScore)
        {
            Owner = owner;
            Title = title;
            StatValue = statValue;
            ValueScore = valueScore;
            FinalScore = finalScore;
        }
    }

    // 스테이지 칭호 노출 결과를 계산한다 (플레이어가 없으면 빈 목록)
    public static List<StageTitleResult> Select(IReadOnlyList<Player> players, Random random)
    {
        List<StageTitleResult> results = new(_slotOrder.Length);

        // (플레이어, 칭호) 후보를 한 번만 평가해 둔다
        List<Candidate> candidates = BuildCandidates(players);

        HashSet<int> selectedTitleIds = new(); // 같은 칭호는 스테이지 전체에서 1회만 노출

        foreach (var category in _slotOrder)
        {
            // 해당 분류의 미선정 후보 중 최고점을 찾는다
            Candidate? best = FindBest(candidates, selectedTitleIds, category, random);

            // 해당 분류에 후보가 없으면 모든 분류의 미선정 후보 중 최고점으로 대체한다 (노출 순서는 유지)
            if (best == null)
            {
                best = FindBest(candidates, selectedTitleIds, null, random);
            }

            // 남은 후보도 없으면 나머지 슬롯은 비워둔다
            if (best == null) break;

            selectedTitleIds.Add(best.Title.Id);

            results.Add(new StageTitleResult()
            {
                PlayerId = best.Owner.PlayerId,
                TitleId = best.Title.Id,
                Name = best.Title.Name,
                Category = best.Title.Category,
                AnimationPoolName = best.Title.AnimationPoolName
            });
        }

        return results;
    }

    // 각 플레이어별로 조건을 만족하는 (플레이어, 칭호) 후보를 수집한다
    private static List<Candidate> BuildCandidates(IReadOnlyList<Player> players)
    {
        List<Candidate> candidates = new(players.Count * TitleDatabase.Titles.Count);

        foreach (var player in players)
        {
            foreach (var title in TitleDatabase.Titles)
            {
                float? maxOpponentValue = FindMaxOpponentStat(players, player, title.StatType);
                Candidate? candidate = EvaluateCandidate(player, title, maxOpponentValue);

                if (candidate != null) candidates.Add(candidate);
            }
        }

        return candidates;
    }

    // 한 플레이어의 칭호 조건 평가 후보를 만든다 (조건을 만족하지 않으면 null)
    private static Candidate? EvaluateCandidate(Player player, TitleDefinition title, float? maxOpponentValue)
    {
        float statValue = player.TitleStat.Get(title.StatType);

        switch (title.ConditionType)
        {
            case TitleConditionType.Max:
                // 상대 비교형: 내 수치 > 0 이고 모든 다른 플레이어의 최댓값보다 엄격히 커야 한다 (상대가 없으면 후보 없음)
                if (statValue <= 0f || maxOpponentValue == null || statValue <= maxOpponentValue.Value) return null;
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
            // Max(상대 비교형) 보정: 2위(다른 플레이어 최댓값)와의 차이 비율만큼 점수를 증폭한다
            float differenceRatio = (statValue - maxOpponentValue!.Value) / MathF.Max(statValue, 1f);

            finalScore = valueScore * (TitleDatabase.Config.ComparisonBaseMultiplier
                + differenceRatio * TitleDatabase.Config.ComparisonDifferenceMultiplier);
        }

        finalScore += title.Weight * TitleDatabase.Config.PriorityBonus;

        return new Candidate(player, title, statValue, valueScore, finalScore);
    }

    // 미선정 후보 중 최고점 후보를 찾는다 (category가 null이면 모든 분류를 대상으로 한다)
    private static Candidate? FindBest(List<Candidate> candidates, HashSet<int> selectedTitleIds, TitleCategory? category, Random random)
    {
        Candidate? best = null;

        foreach (var candidate in candidates)
        {
            if (selectedTitleIds.Contains(candidate.Title.Id)) continue;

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

    // 자신을 제외한 모든 상대 플레이어 중 해당 스탯의 최댓값을 찾는다 (2인에서는 단일 상대, 3인 이상에서는 최고 기록 상대, 혼자면 null)
    private static float? FindMaxOpponentStat(IReadOnlyList<Player> players, Player player, TitleStatType statType)
    {
        float? maxValue = null;

        foreach (var other in players)
        {
            if (ReferenceEquals(other, player)) continue;

            float value = other.TitleStat.Get(statType);

            if (maxValue == null || value > maxValue.Value)
            {
                maxValue = value;
            }
        }

        return maxValue;
    }
}
