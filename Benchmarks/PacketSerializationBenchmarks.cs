using BenchmarkDotNet.Attributes;
using Protocol;

namespace Benchmarks;

// 직렬화 비용 비교: 수정 전(MemoryStream/BinaryWriter) vs 수정 후(IBufferWriter 기반 프레임)
[MemoryDiagnoser]
[SimpleJob(warmupCount: 3, iterationCount: 5)]
public class PacketSerializationBenchmarks
{
    private WorldStatePacket _packet = null!;
    private PacketFrameWriter _writer = null!;

    [GlobalSetup]
    public void Setup()
    {
        _packet = SamplePackets.Create();
        _writer = new PacketFrameWriter();

        // 워밍업: MemoryPack 포매터를 미리 초기화한다
        LegacyPacketSerializer.Serialize(_packet, true);
        PacketSerializer.Serialize(_writer, _packet, true);
    }

    // 수정 전 구현 (비교 기준)
    [Benchmark(Baseline = true)]
    public byte[] Legacy_MemoryStream()
    {
        return LegacyPacketSerializer.Serialize(_packet, true);
    }

    // 수정 후: byte[] 반환 API (기존 호출부 호환)
    [Benchmark]
    public byte[] New_ToArray()
    {
        return PacketSerializer.Serialize(_packet, true);
    }

    // 수정 후: 재사용 Writer (결과 배열도 만들지 않음)
    [Benchmark]
    public int New_ReusedWriter()
    {
        PacketSerializer.Serialize(_writer, _packet, true);

        return _writer.WrittenCount;
    }
}
