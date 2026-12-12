using System.Buffers;
using System.Reflection;
using BenchmarkDotNet.Attributes;
using Protocol;
using Server;

namespace Benchmarks;

// 패킷 디스패치 호출 비용 비교: MethodInfo.Invoke(수정 전) vs 캐시된 델리게이트(수정 후)
// 실제 핸들러 시그니처(static void Handler(Session, PacketPackageInfo))를 그대로 사용한다.
[MemoryDiagnoser]
[SimpleJob(warmupCount: 3, iterationCount: 5)]
public class DispatchBenchmarks
{
    private static PacketPackageInfo _last = null!;

    private MethodInfo _method = null!;
    private Action<Session, PacketPackageInfo> _cached = null!;

    [GlobalSetup]
    public void Setup()
    {
        _method = typeof(DispatchBenchmarks).GetMethod(nameof(Handler), BindingFlags.Static | BindingFlags.NonPublic)!;
        _cached = _method.CreateDelegate<Action<Session, PacketPackageInfo>>();
    }

    // 수정 전: 패킷마다 인자 배열을 만들고 리플렉션으로 호출
    [Benchmark(Baseline = true)]
    public void Reflection_Invoke()
    {
        _method.Invoke(null, new object?[] { null, CreatePackage() });
    }

    // 수정 후: 등록 시점에 만든 델리게이트 호출
    [Benchmark]
    public void Cached_Delegate()
    {
        _cached(null!, CreatePackage());
    }

    // 핸들러가 실제로 하는 최소한의 작업 (최적화로 호출이 제거되지 않도록 필드에 기록)
    private static void Handler(Session session, PacketPackageInfo package)
    {
        _last = package;
    }

    private static PacketPackageInfo CreatePackage()
    {
        return new PacketPackageInfo
        {
            Id = (ushort)PacketId.C_Ping,
            Body = new ReadOnlySequence<byte>(new byte[8])
        };
    }
}
