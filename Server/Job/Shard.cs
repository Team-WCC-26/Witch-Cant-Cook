// [DISCARDED] 데디케이티드 서버 다중 샤드 스레드 실행기 레거시 — 단일 룸 P2P 게임 루프(ServerContext 직접 구동)로 통합

// using System.Collections.Concurrent;
//
// namespace Server;
//
// public class Shard
// {
//     private readonly ConcurrentDictionary<string, Room> _roomDict = new();
//     private readonly ConcurrentQueue<Action> _jobs = new();
//     private readonly AutoResetEvent _wakeEvent = new(false);
//     private readonly int _tickIntervalMs;
//
//     private volatile bool _running = true;
//     private int _disposed;
//
//     private int _roomCnt = 0;
//     public int RoomCnt => _roomCnt;
//     public int TickIntervalMs => _tickIntervalMs;
//
//     // 등록된 룸 읽기 전용 뷰 (단일 룸 P2P에서는 0..1개)
//     public IReadOnlyDictionary<string, Room> Rooms => _roomDict;
//
//     public long ProcessedJobCnt => Volatile.Read(ref _processedJobCnt);
//     private long _processedJobCnt = 0; // 누적 처리 작업 수
//
//     // [DISCARDED] 다중 샤드 리밸런서 부하 측정 전용 — 단일 룸 P2P 리슨 서버 전환으로 미사용
//     // public long TickSweepEmaUs => Volatile.Read(ref _tickSweepEmaUs);
//     // private long _tickSweepEmaUs = 0; // 틱 스윕(등록된 전체 룸 Tick) 비용 EMA (μs)
//     //
//     // public long TotalOverrunCnt => Volatile.Read(ref _totalOverrunCnt);
//     // private long _totalOverrunCnt = 0; // 누적 오버런 횟수 (스윕 비용이 임계값 초과)
//     //
//     // public int ConsecutiveOverrunCnt => Volatile.Read(ref _consecutiveOverrunCnt);
//     // private int _consecutiveOverrunCnt = 0; // 연속 오버런 횟수
//
//     public Shard(int tickIntervalMs = P2PServerConfig.DefaultTickIntervalMs)
//     {
//         _tickIntervalMs = Math.Clamp(
//             tickIntervalMs,
//             P2PServerConfig.MinTickIntervalMs,
//             P2PServerConfig.MaxTickIntervalMs);
//     }
//
//     public void RegisterRoom(Room room)
//     {
//         room.InitShard(this);
//
//         Push(() => TryAddRoom(room));
//     }
//
//     public void UnregisterRoom(string id)
//     {
//         Push(() => TryRemoveRoom(id));
//     }
//
//     public void UnregisterRoom(Room room) => UnregisterRoom(room.Id);
//
//     public void Push(Action job)
//     {
//         if (!_running) return;
//
//         _jobs.Enqueue(job);
//
//         try
//         {
//             _wakeEvent.Set();
//         }
//         catch (ObjectDisposedException)
//         {
//             // 종료 완료 직후 경합으로 들어온 Push는 무시한다
//         }
//     }
//
//     // 호스트 종료/재시작 시 샤드 루프를 정상 종료한다
//     public void Stop()
//     {
//         _running = false;
//
//         try
//         {
//             _wakeEvent.Set();
//         }
//         catch (ObjectDisposedException)
//         {
//             // 이미 정리된 핸들은 무시한다
//         }
//     }
//
//     // 샤드 스레드 합류 이후 대기 핸들을 해제한다
//     public void Dispose()
//     {
//         if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
//
//         _running = false;
//         _wakeEvent.Dispose();
//     }
//
//     // 룸 등록 (샤드 스레드에서 실행). RegisterRoom과 마이그레이션 등록 작업이 함께 사용한다.
//     // 소멸된 룸은 등록하지 않는다 (제거와의 경합 방지).
//     public bool TryAddRoom(Room room)
//     {
//         if (room.IsDestroyed) return false;
//
//         if (_roomDict.TryAdd(room.Id, room))
//         {
//             _roomCnt++;
//             return true;
//         }
//
//         return false;
//     }
//
//     // 룸 제거 (샤드 스레드에서 실행). 멱등 - 이미 없으면 카운트를 감소하지 않는다.
//     public bool TryRemoveRoom(string id)
//     {
//         if (_roomDict.TryRemove(id, out var _))
//         {
//             _roomCnt--;
//             return true;
//         }
//
//         return false;
//     }
//
//     // [DISCARDED] 다중 샤드 리밸런서/초기 배치 부하 추정 전용 — 단일 룸 P2P 리슨 서버 전환으로 미사용
//     // // 등록된 룸들의 틱 비용 EMA 합 (초기 배치용 부하 추정치, μs/tick)
//     // public long EstimateTickLoadUs()
//     // {
//     //     long total = 0;
//     //
//     //     foreach (var room in _roomDict.Values)
//     //     {
//     //         total += room.TickCostEmaUs;
//     //     }
//     //
//     //     return total;
//     // }
//     //
//     // // 리밸런서용 부하 스냅샷
//     // public ShardLoadSnapshot TakeLoadSnapshot()
//     // {
//     //     return new ShardLoadSnapshot(
//     //         Volatile.Read(ref _tickSweepEmaUs),
//     //         Volatile.Read(ref _totalOverrunCnt),
//     //         Volatile.Read(ref _consecutiveOverrunCnt),
//     //         _jobs.Count,
//     //         Volatile.Read(ref _processedJobCnt));
//     // }
//
//     public void StartProcess()
//     {
//         int tickMs = _tickIntervalMs;
//         // 한 루프에 소비할 최대 잡 수 (잡 실행 중 등록된 잡은 다음 루프로 넘어가 Tick 기아를 막는다)
//         const int MaxDrainPerLoop = 100;
//
//         long lastTickTime = TimeUtil.NowMs();
//         long nextTickTime = lastTickTime + tickMs;
//
//         while (_running)
//         {
//             int drainedCnt = 0;
//
//             while (_running && drainedCnt < MaxDrainPerLoop && _jobs.TryDequeue(out var job))
//             {
//                 drainedCnt++;
//
//                 try
//                 {
//                     job();
//                 }
//                 catch (Exception ex)
//                 {
//                     ServerLog.Guarded("[GameLoop] job error:", ex);
//                 }
//             }
//
//             if (!_running) break;
//
//             _processedJobCnt += drainedCnt;
//
//             long now = TimeUtil.NowMs();
//
//             while (_running && now >= nextTickTime)
//             {
//                 long deltaTime = now - lastTickTime;
//                 lastTickTime = now;
//
//                 foreach (var room in _roomDict.Values)
//                 {
//                     if (!_running) break;
//
//                     try
//                     {
//                         room.Tick(deltaTime);
//                     }
//                     catch (Exception ex)
//                     {
//                         ServerLog.Guarded("[GameLoop] room tick error:", ex);
//                     }
//                 }
//
//                 nextTickTime += tickMs;
//                 now = TimeUtil.NowMs();
//             }
//
//             if (!_running) break;
//
//             // 남은 잡이 있으면 대기 없이 다음 루프로 (잡 소비와 Tick을 교차시킨다)
//             if (!_jobs.IsEmpty) continue;
//
//             int waitTime = (int)Math.Max(0, nextTickTime - now);
//
//             _wakeEvent.WaitOne(waitTime);
//         }
//
//         // 종료 시 잔류 참조 정리
//         _roomDict.Clear();
//         _roomCnt = 0;
//
//         while (_jobs.TryDequeue(out _))
//         {
//         }
//     }
//
//     // [DISCARDED] 다중 샤드 리밸런서 틱 스윕 비용 측정 전용 — 단일 룸 P2P 리슨 서버 전환으로 미사용
//     // private void RecordTickSweep(long costUs)
//     // {
//     //     _tickSweepEmaUs += (long)((costUs - _tickSweepEmaUs) * ShardBalanceConfig.EmaAlpha);
//     //
//     //     if (costUs > ShardBalanceConfig.SweepOverrunThresholdUs)
//     //     {
//     //         _totalOverrunCnt++;
//     //         _consecutiveOverrunCnt++;
//     //     }
//     //     else
//     //     {
//     //         _consecutiveOverrunCnt = 0;
//     //     }
//     // }
// }
//
// // [DISCARDED] 다중 샤드 리밸런서 부하 스냅샷 전용 — 단일 룸 P2P 리슨 서버 전환으로 미사용
// // public readonly struct ShardLoadSnapshot
// // {
// //     public readonly long TickSweepEmaUs;       // 틱 스윕 비용 EMA (μs)
// //     public readonly long TotalOverrunCnt;      // 누적 오버런 횟수
// //     public readonly int ConsecutiveOverrunCnt; // 연속 오버런 횟수
// //     public readonly int QueueDepth;            // 작업 큐 깊이 (샘플 시점)
// //     public readonly long ProcessedJobCnt;      // 누적 처리 작업 수
// //
// //     public ShardLoadSnapshot(long tickSweepEmaUs, long totalOverrunCnt, int consecutiveOverrunCnt, int queueDepth, long processedJobCnt)
// //     {
// //         TickSweepEmaUs = tickSweepEmaUs;
// //         TotalOverrunCnt = totalOverrunCnt;
// //         ConsecutiveOverrunCnt = consecutiveOverrunCnt;
// //         QueueDepth = queueDepth;
// //         ProcessedJobCnt = processedJobCnt;
// //     }
// // }
