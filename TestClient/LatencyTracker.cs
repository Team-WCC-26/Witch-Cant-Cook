namespace TestClient;

public readonly record struct LatencyStats(long Count, double AvgMs, double P50Ms, double P95Ms, double P98Ms, double P99Ms, double MaxMs);

// 지연 분포 히스토그램: 0.1ms 간격(0~51.2ms) + 1ms 간격(51.2~512.2ms) + 초과분 버킷
// 락 없이 여러 스레드에서 Add할 수 있다 (다른 스레드의 Add와 Reset이 겹쳐 샘플 몇 개가 비는 정도는 허용)
public sealed class LatencyTracker
{
    private const double FineStepMs = 0.1;
    private const int FineCount = 512;
    private const double CoarseStepMs = 1.0;
    private const int CoarseCount = 461;
    private const int OverflowIndex = FineCount + CoarseCount;

    public const int BucketCount = OverflowIndex + 1;

    // 이 값을 넘는 샘플은 초과분 버킷 하나로 묶인다 (백분위수는 이 값 이상임만 알 수 있다)
    public const double OverflowMs = FineCount * FineStepMs + CoarseCount * CoarseStepMs;

    private readonly long[] _buckets = new long[BucketCount];
    private long _count;
    private long _sumUs;
    private long _maxUs;

    public long Count => Volatile.Read(ref _count);
    public long SumUs => Volatile.Read(ref _sumUs);
    public long MaxUs => Volatile.Read(ref _maxUs);

    public void Add(double latencyMs)
    {
        if (!double.IsFinite(latencyMs)) return;

        double clampedMs = Math.Max(0, latencyMs);
        long us = (long)(clampedMs * 1000);

        Interlocked.Increment(ref _buckets[IndexOf(clampedMs)]);
        Interlocked.Increment(ref _count);
        Interlocked.Add(ref _sumUs, us);

        long prevMax = Volatile.Read(ref _maxUs);

        while (us > prevMax)
        {
            long seen = Interlocked.CompareExchange(ref _maxUs, us, prevMax);

            if (seen == prevMax) break;

            prevMax = seen;
        }
    }

    public void Reset()
    {
        Array.Clear(_buckets);
        Volatile.Write(ref _count, 0);
        Volatile.Write(ref _sumUs, 0);
        Volatile.Write(ref _maxUs, 0);
    }

    public LatencyStats GetStats()
    {
        return Build(_buckets, Volatile.Read(ref _count), Volatile.Read(ref _sumUs), Volatile.Read(ref _maxUs));
    }

    // 여러 트래커의 버킷을 합산해 하나의 분포로 요약한다 (슬라이딩 창용, scratch는 호출 스레드 전용)
    public static LatencyStats Summarize(IReadOnlyList<LatencyTracker> trackers, long[] scratch)
    {
        Array.Clear(scratch);

        long count = 0;
        long sumUs = 0;
        long maxUs = 0;

        for (int i = 0; i < trackers.Count; i++)
        {
            LatencyTracker tracker = trackers[i];

            tracker.AddInto(scratch);
            count += tracker.Count;
            sumUs += tracker.SumUs;
            maxUs = Math.Max(maxUs, tracker.MaxUs);
        }

        return Build(scratch, count, sumUs, maxUs);
    }

    private void AddInto(long[] target)
    {
        for (int i = 0; i < _buckets.Length; i++)
        {
            target[i] += Volatile.Read(ref _buckets[i]);
        }
    }

    private static int IndexOf(double ms)
    {
        double fineLimitMs = FineCount * FineStepMs;

        if (ms < fineLimitMs) return (int)(ms / FineStepMs);

        double restMs = ms - fineLimitMs;

        if (restMs < CoarseCount * CoarseStepMs) return FineCount + (int)(restMs / CoarseStepMs);

        return OverflowIndex;
    }

    // 버킷 중심값 (오차 최대 간격의 절반, 초과분 버킷은 한계값)
    private static double BucketMidMs(int index)
    {
        if (index < FineCount) return (index + 0.5) * FineStepMs;

        if (index < OverflowIndex) return FineCount * FineStepMs + (index - FineCount + 0.5) * CoarseStepMs;

        return OverflowMs;
    }

    private static LatencyStats Build(long[] buckets, long count, long sumUs, long maxUs)
    {
        if (count == 0) return new LatencyStats(0, 0, 0, 0, 0, 0, 0);

        return new LatencyStats(
            count,
            sumUs / 1000.0 / count,
            Percentile(buckets, count, 0.50),
            Percentile(buckets, count, 0.95),
            Percentile(buckets, count, 0.98),
            Percentile(buckets, count, 0.99),
            maxUs / 1000.0);
    }

    private static double Percentile(long[] buckets, long count, double p)
    {
        long target = (long)Math.Ceiling(count * p) - 1;
        long cumulative = 0;

        for (int i = 0; i < buckets.Length; i++)
        {
            cumulative += buckets[i];

            if (cumulative > target) return BucketMidMs(i);
        }

        return BucketMidMs(buckets.Length - 1);
    }
}

// 지연 통계 창: 최근 10초 슬라이딩 창과 레벨 누적(클라 수 변경/리셋 시점부터)을 함께 관리한다
public sealed class LatencyWindow
{
    private const int WindowSeconds = 10;

    private readonly LatencyTracker[] _ring = new LatencyTracker[WindowSeconds];
    private readonly LatencyTracker _level = new();
    private readonly long[] _scratch = new long[LatencyTracker.BucketCount];
    private int _current;

    public LatencyWindow()
    {
        for (int i = 0; i < _ring.Length; i++)
        {
            _ring[i] = new LatencyTracker();
        }
    }

    public void Add(double latencyMs)
    {
        int current = Volatile.Read(ref _current);

        _ring[current].Add(latencyMs);
        _level.Add(latencyMs);
    }

    // 초별 회전: 가장 오래된 칸을 비우고 다음 기록 대상으로 삼는다 (통계 스레드 전용)
    public void Rotate()
    {
        int next = (Volatile.Read(ref _current) + 1) % WindowSeconds;

        _ring[next].Reset();
        Volatile.Write(ref _current, next);
    }

    public void ResetLevel()
    {
        _level.Reset();
    }

    // 최근 10초 창 (읽기 전용, 통계 스레드 전용)
    public LatencyStats Window => LatencyTracker.Summarize(_ring, _scratch);

    public LatencyStats Level => _level.GetStats();
}
