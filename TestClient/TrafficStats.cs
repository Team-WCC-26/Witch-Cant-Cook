using Protocol;

namespace TestClient;

public readonly record struct PacketRate(ushort Id, string Name, double Pps, double KBps);

public readonly record struct TrafficTotals(long SentPackets, long SentBytes, long ReceivedPackets, long ReceivedBytes);

// 초별 증분 스냅샷: 방향별 합계와 패킷 종류별 전송률(전송률 내림차순)
public sealed class TrafficSnapshot(double sentPps, double sentKBps, double receivedPps, double receivedKBps)
{
    public static readonly TrafficSnapshot Empty = new(0, 0, 0, 0);

    public double SentPacketsPerSecond { get; } = sentPps;
    public double SentKBps { get; } = sentKBps;
    public double ReceivedPacketsPerSecond { get; } = receivedPps;
    public double ReceivedKBps { get; } = receivedKBps;

    public List<PacketRate> Sent { get; } = new();
    public List<PacketRate> Received { get; } = new();
}

// 패킷 ID별 송수신 건수/바이트 누적 집계
public sealed class TrafficStats
{
    public const int MaxPacketId = 512;

    private static readonly string[] _names = BuildNames();

    private readonly long[] _sentCounts = new long[MaxPacketId];
    private readonly long[] _sentBytes = new long[MaxPacketId];
    private readonly long[] _receivedCounts = new long[MaxPacketId];
    private readonly long[] _receivedBytes = new long[MaxPacketId];

    // 직전 스냅샷 시점의 누적값 (증분 계산용, 통계 스레드 전용)
    private readonly long[] _lastSentCounts = new long[MaxPacketId];
    private readonly long[] _lastSentBytes = new long[MaxPacketId];
    private readonly long[] _lastReceivedCounts = new long[MaxPacketId];
    private readonly long[] _lastReceivedBytes = new long[MaxPacketId];

    public void RecordSent(ushort id, int frameBytes)
    {
        if (id >= MaxPacketId) return;

        Interlocked.Increment(ref _sentCounts[id]);
        Interlocked.Add(ref _sentBytes[id], frameBytes);
    }

    public void RecordReceived(ushort id, int frameBytes)
    {
        if (id >= MaxPacketId) return;

        Interlocked.Increment(ref _receivedCounts[id]);
        Interlocked.Add(ref _receivedBytes[id], frameBytes);
    }

    // 직전 스냅샷 이후의 증분으로 초당 전송률을 만든다 (통계 스레드 전용)
    public TrafficSnapshot TakeSnapshot(double seconds)
    {
        double sentPps = 0;
        double sentKBps = 0;
        double receivedPps = 0;
        double receivedKBps = 0;

        List<PacketRate> sent = new();
        List<PacketRate> received = new();

        for (int id = 0; id < MaxPacketId; id++)
        {
            long sentDelta = Volatile.Read(ref _sentCounts[id]) - _lastSentCounts[id];
            long sentBytesDelta = Volatile.Read(ref _sentBytes[id]) - _lastSentBytes[id];
            long receivedDelta = Volatile.Read(ref _receivedCounts[id]) - _lastReceivedCounts[id];
            long receivedBytesDelta = Volatile.Read(ref _receivedBytes[id]) - _lastReceivedBytes[id];

            _lastSentCounts[id] += sentDelta;
            _lastSentBytes[id] += sentBytesDelta;
            _lastReceivedCounts[id] += receivedDelta;
            _lastReceivedBytes[id] += receivedBytesDelta;

            if (sentDelta > 0)
            {
                double pps = sentDelta / seconds;
                double kbps = sentBytesDelta / seconds / 1024;

                sent.Add(new PacketRate((ushort)id, _names[id], pps, kbps));
                sentPps += pps;
                sentKBps += kbps;
            }

            if (receivedDelta > 0)
            {
                double pps = receivedDelta / seconds;
                double kbps = receivedBytesDelta / seconds / 1024;

                received.Add(new PacketRate((ushort)id, _names[id], pps, kbps));
                receivedPps += pps;
                receivedKBps += kbps;
            }
        }

        sent.Sort((a, b) => b.Pps.CompareTo(a.Pps));
        received.Sort((a, b) => b.Pps.CompareTo(a.Pps));

        TrafficSnapshot snapshot = new(sentPps, sentKBps, receivedPps, receivedKBps);
        snapshot.Sent.AddRange(sent);
        snapshot.Received.AddRange(received);

        return snapshot;
    }

    // 실행 시작부터의 누적 (종료 요약용)
    public TrafficTotals GetTotals()
    {
        long sentPackets = 0;
        long sentBytes = 0;
        long receivedPackets = 0;
        long receivedBytes = 0;

        for (int id = 0; id < MaxPacketId; id++)
        {
            sentPackets += Volatile.Read(ref _sentCounts[id]);
            sentBytes += Volatile.Read(ref _sentBytes[id]);
            receivedPackets += Volatile.Read(ref _receivedCounts[id]);
            receivedBytes += Volatile.Read(ref _receivedBytes[id]);
        }

        return new TrafficTotals(sentPackets, sentBytes, receivedPackets, receivedBytes);
    }

    private static string[] BuildNames()
    {
        string[] names = new string[MaxPacketId];

        for (int id = 0; id < names.Length; id++)
        {
            names[id] = Enum.IsDefined<PacketId>((PacketId)id) ? ((PacketId)id).ToString() : $"#{id}";
        }

        return names;
    }
}
