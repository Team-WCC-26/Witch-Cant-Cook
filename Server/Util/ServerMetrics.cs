// [DISCARDED] 데디케이티드 서버 다중 샤드/부하 테스트 전용 — 단일 룸 P2P 리슨 서버 전환으로 미사용
//
// using System.Diagnostics;
//
// namespace Server;
//
// /// <summary>
// /// 서버 상태 지표를 주기적으로 로그로 남긴다.
// /// <para/> CPU, GC(세대별 횟수·정지 시간·할당량·힙), RSS, 스레드풀 상태를 한 줄로 출력해
// /// 부하 테스트 중 서버 쪽 상태를 외부 도구 없이도 기록할 수 있게 한다.
// /// </summary>
// public static class ServerMetrics
// {
//     private const int IntervalMs = 10_000;
//
//     private static readonly object _lock = new();
//     private static readonly Process _process = Process.GetCurrentProcess();
//
//     private static Timer? _timer;
//
//     private static long _lastSampleTimestamp;
//     private static TimeSpan _lastCpuTime;
// #if NET5_0_OR_GREATER
//     private static long _lastAllocatedBytes;
//     private static double _lastGcPauseMs;
// #endif
//     private static int _lastGen0;
//     private static int _lastGen1;
//     private static int _lastGen2;
//
//     public static void Start()
//     {
//         lock (_lock)
//         {
//             _timer?.Dispose();
//             _timer = null;
//
//             _process.Refresh();
//
//             _lastSampleTimestamp = Stopwatch.GetTimestamp();
//             _lastCpuTime = _process.TotalProcessorTime;
// #if NET5_0_OR_GREATER
//             _lastAllocatedBytes = GC.GetTotalAllocatedBytes(precise: false);
//             _lastGcPauseMs = GC.GetTotalPauseDuration().TotalMilliseconds;
// #endif
//             _lastGen0 = GC.CollectionCount(0);
//             _lastGen1 = GC.CollectionCount(1);
//             _lastGen2 = GC.CollectionCount(2);
//
//             _timer = new Timer(static _ => Sample(), null, IntervalMs, IntervalMs);
//         }
//     }
//
//     public static void Stop()
//     {
//         lock (_lock)
//         {
//             _timer?.Dispose();
//             _timer = null;
//         }
//     }
//
//     private static void Sample()
//     {
//         try
//         {
//             // 타이머 콜백은 GC/스레드풀 지연으로 늦게 실행될 수 있으므로
//             // 실제 경과 시간으로 나눈다 (10초 고정으로 나누면 비율이 과대평가된다)
//             long sampleTimestamp = Stopwatch.GetTimestamp();
//             double elapsedSeconds = Math.Max(0.5, (sampleTimestamp - _lastSampleTimestamp) / (double)Stopwatch.Frequency);
//             _lastSampleTimestamp = sampleTimestamp;
//
//             _process.Refresh();
//
//             TimeSpan cpuTime = _process.TotalProcessorTime;
//             double cpuSeconds = (cpuTime - _lastCpuTime).TotalSeconds;
//             _lastCpuTime = cpuTime;
//
//             // 1코어 기준 CPU 사용률 (top의 %CPU와 같은 기준)
//             double cpuPercent = cpuSeconds / elapsedSeconds * 100.0;
//
//             int gen0 = GC.CollectionCount(0);
//             int gen1 = GC.CollectionCount(1);
//             int gen2 = GC.CollectionCount(2);
//
//             int gen0Delta = gen0 - _lastGen0;
//             int gen1Delta = gen1 - _lastGen1;
//             int gen2Delta = gen2 - _lastGen2;
//
//             _lastGen0 = gen0;
//             _lastGen1 = gen1;
//             _lastGen2 = gen2;
//
// #if NET5_0_OR_GREATER
//             long allocatedBytes = GC.GetTotalAllocatedBytes(precise: false);
//             double allocatedMbPerSec = (allocatedBytes - _lastAllocatedBytes) / 1024.0 / 1024.0 / elapsedSeconds;
//             _lastAllocatedBytes = allocatedBytes;
//
//             double gcPauseMs = GC.GetTotalPauseDuration().TotalMilliseconds - _lastGcPauseMs;
//             _lastGcPauseMs += gcPauseMs;
//
//             GCMemoryInfo gcInfo = GC.GetGCMemoryInfo();
//
//             Console.WriteLine(
//                 "[Metrics]" +
//                 $" window={elapsedSeconds:F1}s" +
//                 $" cpu={cpuPercent:F1}%" +
//                 $" rss={_process.WorkingSet64 / 1024 / 1024}MB" +
//                 $" heap={gcInfo.HeapSizeBytes / 1024 / 1024}MB" +
//                 $" commit={gcInfo.TotalCommittedBytes / 1024 / 1024}MB" +
//                 $" load={gcInfo.MemoryLoadBytes / 1024 / 1024}MB" +
//                 $" limit={gcInfo.TotalAvailableMemoryBytes / 1024 / 1024}MB" +
//                 $" alloc={allocatedMbPerSec:F1}MB/s" +
//                 $" gc={gen0Delta}/{gen1Delta}/{gen2Delta}" +
//                 $" pause={gcPauseMs:F1}ms" +
//                 $" tp={ThreadPool.ThreadCount}/{ThreadPool.PendingWorkItemCount}" +
//                 $" threads={_process.Threads.Count}");
// #else
//             Console.WriteLine(
//                 "[Metrics]" +
//                 $" window={elapsedSeconds:F1}s" +
//                 $" cpu={cpuPercent:F1}%" +
//                 $" rss={_process.WorkingSet64 / 1024 / 1024}MB" +
//                 $" heap={GC.GetTotalMemory(false) / 1024 / 1024}MB" +
//                 $" gc={gen0Delta}/{gen1Delta}/{gen2Delta}" +
//                 $" threads={_process.Threads.Count}");
// #endif
//         }
//         catch (Exception ex)
//         {
//             Console.WriteLine($"[Metrics] sampling failed: {ex.GetType().Name}: {ex.Message}");
//         }
//     }
// }
