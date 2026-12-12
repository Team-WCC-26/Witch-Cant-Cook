using System.Buffers;
using System.Numerics;
using BenchmarkDotNet.Attributes;
using MemoryPack;
using Protocol;
using Server;

namespace Benchmarks;

// 수신 역직렬화/이벤트 직렬화/배치 추가의 패킷당 할당량을 측정한다.
// 부하 테스트에서 관측된 130MB/s대 할당의 출처를 좁히기 위한 진단용 벤치마크다.
[MemoryDiagnoser]
[SimpleJob(warmupCount: 3, iterationCount: 5)]
public class DeserializationBenchmarks
{
    private byte[] _moveBody = null!;
    private ReadOnlySequence<byte> _moveSequence;
    private PlayerMovementPacket _movePacket = null!;
    private ReadOnlyMemory<byte> _moveFrame;

    [GlobalSetup]
    public void Setup()
    {
        _movePacket = new PlayerMovementPacket
        {
            PlayerId = "0123456789abcdef0123456789abcdef",
            Position = new Vector3(12.34f, 2.0f, -30.5f),
            Rotation = Quaternion.CreateFromAxisAngle(Vector3.UnitY, 1.25f),
            CombinedState = new PlayerCombinedState(
                PlayerPhysicalMode.Default,
                new Vector2(0.6f, 0.8f),
                true,
                PlayerInteraction.None,
                CatchableObjType.Ingredient)
        };

        _moveBody = MemoryPackSerializer.Serialize(_movePacket);
        _moveSequence = new ReadOnlySequence<byte>(_moveBody);
        _moveFrame = PacketSerializer.Serialize(_movePacket, false);
    }

    [Benchmark(Baseline = true)]
    public PlayerMovementPacket Deserialize_ByteArray()
    {
        return PacketSerializer.Deserialize<PlayerMovementPacket>(_moveBody);
    }

    [Benchmark]
    public PlayerMovementPacket Deserialize_Sequence()
    {
        return PacketSerializer.Deserialize<PlayerMovementPacket>(_moveSequence);
    }

    [Benchmark]
    public byte[] Serialize_Move_Frame()
    {
        return PacketSerializer.Serialize(_movePacket, false);
    }

    [Benchmark]
    public int Batch_Add()
    {
        PacketBatch batch = new();
        batch.Add(_moveFrame);

        return batch.Build().Length;
    }
}
