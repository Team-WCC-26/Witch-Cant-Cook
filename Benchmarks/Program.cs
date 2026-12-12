using BenchmarkDotNet.Running;
using Benchmarks;

// 최적화가 프레임 바이트를 바꾸지 않았는지 먼저 확인한다
if (!SerializationEquivalence.Verify())
{
    Console.WriteLine("FRAME MISMATCH - benchmarks aborted");

    return 1;
}

// 진단용: 수신 역직렬화/이벤트 직렬화/배치 할당량만 측정
if (args.Contains("--deser"))
{
    BenchmarkRunner.Run<DeserializationBenchmarks>();

    return 0;
}

BenchmarkRunner.Run<PacketSerializationBenchmarks>();
BenchmarkRunner.Run<DispatchBenchmarks>();

return 0;
