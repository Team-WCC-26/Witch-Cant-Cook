// [DISCARDED] 데디케이티드 서버 다중 샤드/부하 테스트 전용 — 단일 룸 P2P 리슨 서버 전환으로 미사용
//
// namespace Server;
//
// public class ShardManager
// {
//     // 기본 샤드 수. VPS 코어 수에 맞춰 WCC_SHARD_COUNT 환경변수로 덮어쓸 수 있다.
//     // (2코어 VPS에서 8샤드는 컨텍스트 스위칭만 늘어나므로 4 이하를 권장)
//     private const int DefaultShardCnt = 8;
//
//     private readonly int _shardCnt;
//     private readonly Shard[] _shards;
//     private readonly Thread[] _shardThreads;
//     private readonly ShardRebalancer _rebalancer;
//     private readonly Thread _rebalancerThread;
//
//     private int _stopped;
//
//     private static int ReadShardCount()
//     {
//         if (int.TryParse(Environment.GetEnvironmentVariable("WCC_SHARD_COUNT"), out int configured) && configured > 0 && configured <= 64)
//         {
//             return configured;
//         }
//
//         return DefaultShardCnt;
//     }
//
//     // 리밸런서가 샤드 목록을 순회하기 위한 읽기 전용 뷰
//     public IReadOnlyList<Shard> Shards => _shards;
//
//     public ShardManager(int? shardCount = null)
//     {
//         _shardCnt = shardCount.HasValue
//             ? Math.Max(1, Math.Min(64, shardCount.Value))
//             : ReadShardCount();
//
//         _shards = new Shard[_shardCnt];
//         _shardThreads = new Thread[_shardCnt];
//
//         Console.WriteLine($"[ShardManager] shards={_shardCnt}, processors={Environment.ProcessorCount}");
//
//         for (int i = 0; i < _shardCnt; i++)
//         {
//             Shard shard = new();
//
//             // 샤드 루프는 전용 스레드로 분리한다 (스레드풀 기아 방지)
//             Thread thread = new(shard.StartProcess)
//             {
//                 IsBackground = true,
//                 Name = $"shard-{i}",
//             };
//
//             thread.Start();
//
//             _shards[i] = shard;
//             _shardThreads[i] = thread;
//         }
//
//         // 리밸런서 시작 (Enabled는 주기마다 다시 검사하므로 실행 중 변경 가능)
//         _rebalancer = new(this);
//
//         _rebalancerThread = new(_rebalancer.RunLoop)
//         {
//             IsBackground = true,
//             Name = "shard-rebalancer",
//         };
//
//         _rebalancerThread.Start();
//     }
//
//     // 호스트 종료/재시작 시 모든 샤드 스레드와 리밸런서 스레드를 정상 종료한다
//     public void Stop(int joinTimeoutMs = 2000)
//     {
//         if (Interlocked.Exchange(ref _stopped, 1) != 0) return;
//
//         _rebalancer.Stop();
//
//         for (int i = 0; i < _shards.Length; i++)
//         {
//             _shards[i].Stop();
//         }
//
//         JoinThreadSafely(_rebalancerThread, joinTimeoutMs);
//
//         if (!_rebalancerThread.IsAlive)
//         {
//             _rebalancer.Dispose();
//         }
//
//         for (int i = 0; i < _shardThreads.Length; i++)
//         {
//             JoinThreadSafely(_shardThreads[i], joinTimeoutMs);
//
//             if (!_shardThreads[i].IsAlive)
//             {
//                 _shards[i].Dispose();
//             }
//         }
//     }
//
//     private static void JoinThreadSafely(Thread thread, int timeoutMs)
//     {
//         if (ReferenceEquals(Thread.CurrentThread, thread)) return;
//
//         try
//         {
//             if (thread.IsAlive)
//             {
//                 thread.Join(timeoutMs);
//             }
//         }
//         catch (Exception ex)
//         {
//             ServerLog.Guarded($"[ShardManager] thread join error ({thread.Name}):", ex);
//         }
//     }
//
//     public void RegisterRoom(Room room)
//     {
//         GetShard().RegisterRoom(room);
//     }
//
//     // 룸을 다른 샤드로 재배치 (리밸런서 전용)
//     // 마이그레이션 작업 M을 소스 샤드에 push한다. M은 소스 샤드 스레드에서 실행되므로
//     // 해당 룸의 기존 작업들 및 Tick과 직렬화된다 (작업 유실/중복/동시 실행 없음).
//     public void MoveRoom(Room room, Shard target)
//     {
//         Shard source = room.GetShard();
//
//         if (ReferenceEquals(source, target)) return;
//
//         source.Push(() =>
//         {
//             // 소멸된 룸은 이동하지 않는다
//             if (room.IsDestroyed) return;
//
//             // 소스가 이미 바뀌어 있으면(이중 이동 등) 무시 - BeginMigration 이전에 검사
//             if (!ReferenceEquals(room.GetShard(), source)) return;
//
//             // 실제 이동이 수락된 경우에만 쿨다운 기록
//             room.MarkMoved();
//
//             // 1) 이 순간부터 새로 Push되는 작업은 target 샤드를 executor로 사용한다 (무주속 방지)
//             room.BeginMigration(target);
//
//             // 2) 소스 샤드에서 동기 제거 (타깃 등록보다 먼저 - 이중 Tick 방지, 멱등)
//             source.TryRemoveRoom(room.Id);
//
//             // 3) 타깃 샤드 스레드에서 등록 (소멸된 룸은 등록 생략)
//             target.Push(() => target.TryAddRoom(room));
//         });
//     }
//
//     // 초기 배치용 샤드 선택
//     // 측정된 틱 비용 합이 가장 낮은 샤드를 선호하고, 측정값이 모두 0이면(서버 초기 상태) 종전처럼 룸 수 기준으로 선택
//     private Shard GetShard()
//     {
//         if (_shards.All(s => s.EstimateTickLoadUs() == 0))
//         {
//             return _shards.OrderBy(s => s.RoomCnt).First();
//         }
//
//         return _shards.OrderBy(s => s.EstimateTickLoadUs()).First();
//     }
// }
