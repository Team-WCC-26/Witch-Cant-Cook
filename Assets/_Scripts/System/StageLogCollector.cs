using System.Collections.Generic;
using StageCountStat = Define.eStageCountStat;

public sealed class StageLogCollector
{
    private readonly Dictionary<StageCountStat, int> counts = new();

    public bool IsCollecting { get; private set; }
    public bool HasKitchenDistanceMeasurement { get; private set; }
    public float KitchenDistanceMeters { get; private set; }
    internal uint KitchenDistanceSampleVersion { get; private set; }
    public float CarrotFlightDistanceMeters { get; private set; }
    public int TeammateDamage { get; private set; }

    public void BeginCollection(IEnumerable<StageCountStat> trackedCountStats)
    {
        Reset();
        // 등록된 항목은 0회부터 시작하고, 등록하지 않은 항목은 미수집으로 남긴다.
        foreach (StageCountStat stat in trackedCountStats)
            counts[stat] = 0;

        IsCollecting = true;
    }

    public void Reset()
    {
        IsCollecting = false;
        counts.Clear();
        HasKitchenDistanceMeasurement = false;
        KitchenDistanceMeters = 0f;
        InvalidateKitchenDistanceSample();
        CarrotFlightDistanceMeters = 0f;
        TeammateDamage = 0;
    }

    public void EndCollection()
    {
        IsCollecting = false;
    }

    public void Increment(StageCountStat stat)
    {
        if (IsCollecting && counts.TryGetValue(stat, out int count))
            counts[stat] = count + 1;
    }

    public void AddKitchenDistance(float meters)
    {
        if (!IsCollecting || !(meters >= 0f) || float.IsInfinity(meters)) return;

        HasKitchenDistanceMeasurement = true;
        KitchenDistanceMeters += meters;
    }

    internal void InvalidateKitchenDistanceSample() => KitchenDistanceSampleVersion++;

    public void AddCarrotFlightDistance(float meters)
    {
        if (IsCollecting && meters > 0f && !float.IsInfinity(meters))
            CarrotFlightDistanceMeters += meters;
    }

    public void AddTeammateDamage(int amount)
    {
        if (IsCollecting && amount > 0)
            TeammateDamage += amount;
    }

    public Dictionary<StageCountStat, int> CopyCounts()
    {
        return new Dictionary<StageCountStat, int>(counts);
    }
}
