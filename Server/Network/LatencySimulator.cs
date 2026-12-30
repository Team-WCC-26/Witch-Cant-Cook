using System.Buffers;
using System.Collections.Concurrent;
using Protocol;

namespace Server;

/// <summary>
/// 테스트용 지연 시뮬레이터.
/// 세션별로 수신(RX)/송신(TX) 지연(ms)을 독립 적용해 동기화 문제를 재현한다.
/// 지연이 설정된 세션의 패킷은 소유 복사 후 전용 큐를 거친다. (지연 0이어도 큐 경유로 enqueue 순서=FIFO 보장)
/// 미설정 세션은 기존 직접 경로(PacketDispatcher.Dispatch / Session.SendAsync)를 그대로 유지한다.
/// </summary>
public static class LatencySimulator
{
    // 지연 상한(ms)
    public const int MaxDelayMs = 60000;

    // 방향별 큐 개수 상한: 최대 지연 60초 + 틱(50ms)당 월드 상태 배치 스트림에서 포화되지 않는 여유값
    private const int MaxQueueCount = 4096;

    // 방향별 큐 바이트 상한: 소형 패킷 다수로 개수 상한만 회피하는 경우를 잡는다
    private const int MaxQueueBytes = 16 * 1024 * 1024;

    private static readonly ConcurrentDictionary<string, SimulatedSession> _sessions = new();

    // 세션 상태 lifecycle(생성(지연 완전 설정)→등록→소비자 시작 / 제거)을 전역으로 원자화하는 lock
    // 동시 TrySetLatency의 중복 생성/덮어쓰기와 RemoveAsync 이후 재생성 누수를 막는다
    private static readonly object _lifecycleLock = new();

    /// <summary>
    /// 세션의 수신/송신 지연을 설정한다. (음수 또는 상한 초과, 닫힌/제거 중 세션은 false, 예외 없음)
    /// 신규 생성 시 지연값이 완전히 설정된 상태로 만들어 등록한다. (공개 직후 다른 RX/TX가 지연 0으로 직행 우회 방지)
    /// </summary>
    public static bool TrySetLatency(Session session, int receiveDelayMs, int sendDelayMs)
    {
        if (receiveDelayMs is < 0 or > MaxDelayMs) return false;
        if (sendDelayMs is < 0 or > MaxDelayMs) return false;

        SimulatedSession sim;

        // 전역 lifecycle lock: 닫힘 검사→생성(지연 완전 설정)→등록→소비자 시작을 원자화한다.
        // RemoveAsync와의 경합에서 제거된 세션 상태가 재생성되어 고아화(누수)되지 않게 한다.
        lock (_lifecycleLock)
        {
            // 닫힌 세션에는 상태를 만들지 않는다.
            if (session.IsClosed) return false;

            sim = GetOrCreate(session, receiveDelayMs, sendDelayMs, out bool existing);

            // 제거 경합 중인 상태에는 지연을 적용하지 않는다
            if (sim.Stopping) return false;

            // ApplyDelay는 기존 상태 갱신 경로에만 사용한다 (신규 생성분은 생성자에서 이미 설정됨)
            if (existing)
            {
                lock (sim.Lock)
                {
                    ApplyDelay(sim.Receive, receiveDelayMs);
                    ApplyDelay(sim.Send, sendDelayMs);
                }
            }

            // 등록이 확정된 상태에 한해 소비자 시작 (생성자에서 시작하지 않는다)
            sim.StartConsumers();
        }

        Console.WriteLine($"[LatencySimulator] latency set: session={session.SessionID}, receive={receiveDelayMs}ms, send={sendDelayMs}ms");

        return true;
    }

    /// <summary>
    /// 세션의 현재 수신/송신 지연값을 조회한다 (지연 미설정 세션은 false, 예외 없음)
    /// </summary>
    public static bool TryGetLatency(Session session, out int receiveDelayMs, out int sendDelayMs)
    {
        SimulatedSession? sim = Find(session.SessionID, session);

        if (sim == null)
        {
            receiveDelayMs = 0;
            sendDelayMs = 0;

            return false;
        }

        lock (sim.Lock)
        {
            receiveDelayMs = sim.Receive.DelayMs;
            sendDelayMs = sim.Send.DelayMs;
        }

        return true;
    }

    /// <summary>
    /// 수신 경로 진입점. 지연 설정 세션은 항상 큐잉 후 FIFO dispatch (지연 0 포함),
    /// 미설정 세션은 기존 직접 dispatch.
    /// </summary>
    public static ValueTask ReceiveAsync(Session session, PacketPackageInfo package)
    {
        SimulatedSession? sim = Find(session.SessionID, session);

        // 지연 미설정 세션(상태 없음): 기존 직접 경로
        if (sim == null)
        {
            PacketDispatcher.Dispatch(session, (PacketId)package.Id, package);
            return default;
        }

        DirectionState<ReceiveItem> dir = sim.Receive;
        bool overflow = false;

        // enqueue와 설정 변경을 같은 lock으로 선형화
        lock (sim.Lock)
        {
            if (sim.Stopping || dir.Completed) return default; // 제거 진행 중: 드랍

            if ((long)dir.PendingCount >= MaxQueueCount || (long)dir.PendingBytes + package.Body.Length > MaxQueueBytes)
            {
                // 큐 포화: 드랍 + 세션 종료 요청
                overflow = true;
            }
            else
            {
                // 원본 버퍼 재사용과 무관하도록 큐에는 소유 복사본만 보관
                byte[] body = new byte[package.Body.Length];
                package.Body.CopyTo(body);

                // 항상 큐 경유: enqueue 시점 순서가 곧 dispatch 순서 (지연 0이면 DueAt=now)
                ReceiveItem item = new(session, (PacketId)package.Id, body, TimeUtil.NowMs() + dir.DelayMs, body.Length);

                dir.Queue.Enqueue(item);
                dir.PendingCount++;
                dir.PendingBytes += body.Length;
                dir.SignalArrival();
            }
        }

        if (overflow)
        {
            Console.WriteLine($"[LatencySimulator] receive queue overflow, drop packet (session={session.SessionID})");
            return RequestCloseAsync(session);
        }

        return default;
    }

    /// <summary>
    /// 송신 경로 진입점. 지연 설정 세션은 항상 큐잉 후 FIFO 전송 (지연 0 포함),
    /// 미설정 세션은 기존 직접 전송.
    /// </summary>
    public static ValueTask SendAsync(Session session, ReadOnlyMemory<byte> packet)
    {
        SimulatedSession? sim = Find(session.SessionID, session);

        // 지연 미설정 세션(상태 없음): 기존 직접 경로 (복사/큐 오버헤드 없음)
        if (sim == null) return session.SendAsync(packet);

        // 상태 세션은 지연이 0이어도 항상 큐 경유: enqueue 시점 순서가 곧 전송 순서 (결정론적 FIFO)
        bool overflow = false;

        // enqueue와 설정 변경을 같은 lock으로 선형화
        lock (sim.Lock)
        {
            if (sim.Stopping || sim.Send.Completed) return default; // 제거 진행 중: 드랍

            if (!TryEnqueueSend(sim, packet))
            {
                // 큐 포화: 새 패킷은 버림 (게임 로직/Room.Tick 절대 블로킹 금지)
                overflow = true;
            }
        }

        if (overflow)
        {
            Console.WriteLine($"[LatencySimulator] send queue overflow, drop packet (session={session.SessionID})");
        }

        return default;
    }

    /// <summary>
    /// 세션 종료 시 지연 시뮬 상태를 정리한다. (동일 SessionID 재사용 대비 identity 검사)
    /// </summary>
    public static async ValueTask RemoveAsync(string sessionId, Session session)
    {
        SimulatedSession? sim;

        lock (_lifecycleLock)
        {
            if (!_sessions.TryGetValue(sessionId, out var existing) || !ReferenceEquals(existing.Session, session))
            {
                // 지연 미설정 세션(상태 없음) 또는 ID 재사용으로 다른 세션: 정리 대상 아님
                return;
            }

            ShutdownSessionState(sessionId, existing);
            sim = existing;
        }

        await CleanupSessionStateAsync(sessionId, sim).ConfigureAwait(false);
    }

    /// <summary>
    /// 서버 종료/재시작 시 남아 있는 모든 지연 시뮬 상태를 정리한다.
    /// </summary>
    public static void ResetAll()
    {
        List<(string SessionId, SimulatedSession Sim)>? snapshot = null;

        lock (_lifecycleLock)
        {
            if (_sessions.IsEmpty) return;

            snapshot = new List<(string, SimulatedSession)>(_sessions.Count);

            foreach (var pair in _sessions)
            {
                ShutdownSessionState(pair.Key, pair.Value);
                snapshot.Add((pair.Key, pair.Value));
            }
        }

        foreach (var (sessionId, sim) in snapshot)
        {
            try
            {
                CleanupSessionStateAsync(sessionId, sim).GetAwaiter().GetResult();
            }
            catch (Exception ex)
            {
                ServerLog.Guarded($"[LatencySimulator] reset cleanup error (session={sessionId}):", ex);
            }
        }
    }

    #region 내부 헬퍼

    // 동일 세션 객체(identity)가 보유한 상태만 반환
    private static SimulatedSession? Find(string sessionId, Session session)
    {
        if (_sessions.TryGetValue(sessionId, out var sim) && ReferenceEquals(sim.Session, session))
        {
            return sim;
        }

        return null;
    }

    // 지연 설정 세션을 위한 상태 생성/재사용 — 반드시 _lifecycleLock 보호 하에 호출한다.
    private static SimulatedSession GetOrCreate(Session session, int receiveDelayMs, int sendDelayMs, out bool existing)
    {
        if (_sessions.TryGetValue(session.SessionID, out var registeredSession))
        {
            if (ReferenceEquals(registeredSession.Session, session))
            {
                existing = true;
                return registeredSession;
            }

            // SessionID 재사용 안전망: 기존 상태를 정리하고 새 상태로 교체한다.
            ShutdownSessionState(session.SessionID, registeredSession);
            _ = CleanupSessionStateAsync(session.SessionID, registeredSession);
        }

        SimulatedSession sim = new(session, receiveDelayMs, sendDelayMs);

        if (!_sessions.TryAdd(session.SessionID, sim))
        {
            SimulatedSession registered = _sessions[session.SessionID];
            sim.Discard();
            existing = true;
            return registered;
        }

        existing = false;
        return sim;
    }

    // 세션 상태 종료 1단계 — 반드시 _lifecycleLock 보호 하에 호출한다.
    // Stopping 표시 → 등록 해제 → 취소 → 큐 완료 → 깨움 (이후 모든 경합 enqueue는 차단된다)
    private static void ShutdownSessionState(string sessionId, SimulatedSession sim)
    {
        sim.Stopping = true;

        if (_sessions.TryGetValue(sessionId, out var current) && ReferenceEquals(current, sim))
        {
            _sessions.TryRemove(sessionId, out _);
        }

        sim.Cts.Cancel();

        lock (sim.Lock)
        {
            sim.Receive.Complete();
            sim.Send.Complete();
        }
    }

    // 세션 상태 종료 2단계 — _lifecycleLock 밖에서 소비자 종료 대기 후 자원 해제한다.
    private static async Task CleanupSessionStateAsync(string sessionId, SimulatedSession sim)
    {
        try
        {
            Task rxTask = sim.Receive.ConsumerTask ?? Task.CompletedTask;
            Task txTask = sim.Send.ConsumerTask ?? Task.CompletedTask;

            await Task.WhenAll(rxTask, txTask).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[LatencySimulator] consumer stop error (session={sessionId}): {ex.Message}");
        }

        sim.Cts.Dispose();
        sim.Receive.WakeTimer.Dispose();
        sim.Send.WakeTimer.Dispose();
    }

    // TX 큐 인큐 — 반드시 sim.Lock 보유 중 호출 (포화 시 false: 게임 로직/Room.Tick 블로킹 없이 드랍)
    private static bool TryEnqueueSend(SimulatedSession sim, ReadOnlyMemory<byte> packet)
    {
        DirectionState<SendItem> dir = sim.Send;

        if ((long)dir.PendingCount >= MaxQueueCount || (long)dir.PendingBytes + packet.Length > MaxQueueBytes) return false;

        // 송신 원본은 호출자(월드 상태 배치 버퍼 등)가 재사용할 수 있어 큐에는 소유 복사본만 보관
        byte[] buffer = packet.ToArray();
        SendItem item = new(sim.Session, buffer, TimeUtil.NowMs() + dir.DelayMs, buffer.Length, sim.Cts.Token);

        dir.Queue.Enqueue(item);
        dir.PendingCount++;
        dir.PendingBytes += buffer.Length;
        dir.SignalArrival();

        return true;
    }

    // 방향별 지연 적용 (기존 항목 DueAt은 유지, 0 전환 시 drain)
    private static void ApplyDelay<T>(DirectionState<T> dir, int delayMs) where T : QueuedItem
    {
        if (dir.DelayMs == delayMs) return;

        dir.DelayMs = delayMs;

        // 지연 0 전환: 대기 항목을 FIFO 유지한 채 남은 지연 없이 처리 / 양수 재설정 시 비활성화
        dir.Draining = delayMs == 0 && (dir.PendingCount > 0 || dir.Draining);

        // 변경 즉시 반영을 위해 대기 중 소비자를 깨움
        dir.WakeNow();
    }

    // 포화된 RX 세션 종료 요청 (드랍+로그 이후 서버 보호 목적)
    private static async ValueTask RequestCloseAsync(Session session)
    {
        try
        {
            await session.CloseAsync(TransportCloseReason.LocalClosing, "Latency queue overflow").ConfigureAwait(false);
        }
        catch (Exception)
        {
            // 이미 닫힌 세션 등 종료 요청 실패는 무시
        }
    }

    // RX 큐 항목을 기존 dispatch 경로로 위임
    private static ValueTask DeliverReceiveItem(ReceiveItem item)
    {
        PacketDispatcher.Dispatch(item.Session, item.Id, new PacketPackageInfo()
        {
            Id = (ushort)item.Id,
            Body = new ReadOnlySequence<byte>(item.Body),
        });

        return default;
    }

    // TX 큐 항목을 기존 session 전송 경로로 위임 (취소 토큰 전달: 세션 정체 시에도 CTS 취소로 탈출)
    private static ValueTask DeliverSendItem(SendItem item)
    {
        return item.Session.SendAsync(new ReadOnlyMemory<byte>(item.Buffer), TransportSendMode.ReliableNoNagle, item.Token);
    }

    // 방향별 전용 소비자 루프 (RX/TX 분리로 방향 독립성 유지)
    private static async Task RunConsumerLoop<T>(SimulatedSession sim, DirectionState<T> dir, Func<T, ValueTask> deliver) where T : QueuedItem
    {
        try
        {
            while (true)
            {
                T? head = null;
                Task? arrivalTask = null;
                Task? wakeTask = null;

                lock (sim.Lock)
                {
                    if (sim.Stopping || dir.Completed || sim.Cts.IsCancellationRequested) break;

                    if (dir.Queue.Count == 0)
                    {
                        var arrival = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                        dir.Arrival = arrival;
                        arrivalTask = arrival.Task;
                    }
                    else
                    {
                        T peeked = dir.Queue.Peek();
                        long remaining = peeked.DueAtMs - TimeUtil.NowMs();

                        // enqueue 시 고정된 DueAt만 본다 (이후 지연 변경은 기존 항목 DueAt 유지)
                        if (remaining > 0 && !dir.Draining)
                        {
                            var wake = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                            dir.Wake = wake;
                            dir.WakeTimer.Change(remaining, Timeout.Infinite);
                            wakeTask = wake.Task;
                        }
                        else
                        {
                            head = dir.Queue.Dequeue();
                        }
                    }
                }

                if (arrivalTask != null)
                {
                    await arrivalTask.ConfigureAwait(false);
                    continue;
                }

                if (wakeTask != null)
                {
                    try
                    {
                        await wakeTask.ConfigureAwait(false);
                    }
                    finally
                    {
                        dir.WakeTimer.Change(Timeout.Infinite, Timeout.Infinite);
                    }

                    continue;
                }

                if (head == null) continue;

                try
                {
                    // 전달 직전 재확인: 제거 중/세션 식별 불일치/닫힌 세션에는 오래된 패킷을 전달하지 않는다
                    if (!sim.Stopping && ReferenceEquals(sim.Session, head.Session) && !head.Session.IsClosed)
                    {
                        await deliver(head).ConfigureAwait(false);
                    }
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"[LatencySimulator] delivery error (session={sim.Session.SessionID}): {ex.Message}");
                    _ = RequestCloseAsync(head.Session);
                }
                finally
                {
                    // pending은 전달 완료까지 유지: 전달 중 신규 패킷도 큐 경유로 FIFO 보장
                    lock (sim.Lock)
                    {
                        dir.PendingCount--;
                        dir.PendingBytes -= head.Size;
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
            // 정상 종료 (세션 제거)
        }
        catch (ObjectDisposedException)
        {
            // 정상 종료 (세션 제거 경합)
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[LatencySimulator] consumer loop error (session={sim.Session.SessionID}): {ex}");
        }
    }

    #endregion

    #region 지연 큐 상태

    // 지연 큐 항목 공통 (DueAt까지 대기 후 FIFO 처리)
    private abstract class QueuedItem
    {
        public readonly Session Session;
        public readonly long DueAtMs;
        public readonly int Size; // 큐 바이트 상한 계산용

        protected QueuedItem(Session session, long dueAtMs, int size)
        {
            Session = session;
            DueAtMs = dueAtMs;
            Size = size;
        }
    }

    // RX 큐 항목: 도래 시 기존 dispatch 경로로 위임
    private sealed class ReceiveItem : QueuedItem
    {
        public readonly PacketId Id;
        public readonly byte[] Body;

        public ReceiveItem(Session session, PacketId id, byte[] body, long dueAtMs, int size)
            : base(session, dueAtMs, size)
        {
            Id = id;
            Body = body;
        }
    }

    // TX 큐 항목: 도래 시 기존 Session.SendAsync 경로로 위임
    private sealed class SendItem : QueuedItem
    {
        public readonly byte[] Buffer;
        public readonly CancellationToken Token; // 전송 취소용 (세션 제거/정체 시 CTS 취소로 탈출)

        public SendItem(Session session, byte[] buffer, long dueAtMs, int size, CancellationToken token)
            : base(session, dueAtMs, size)
        {
            Buffer = buffer;
            Token = token;
        }
    }

    // 한 방향(RX/TX)의 공통 지연 큐 상태
    private abstract class DirectionBase
    {
        // 도래 알림용 재사용 타이머 (sleep/wake 신호)
        public readonly Timer WakeTimer;
        public Task? ConsumerTask; // StartConsumers에서 1회 설정 (등록 확정 전에는 null)

        public volatile int DelayMs; // enqueue 때 당시 값 사용 (공개 후 lock 없는 읽기 가시성 보장)
        public int PendingCount;     // SimulatedSession lock 보호 (큐잉 + 전달 중 항목)
        public int PendingBytes;     // SimulatedSession lock 보호
        public bool Draining;        // SimulatedSession lock 보호 (지연 0 전환 시 대기 항목 즉시 순차 처리)
        public bool Completed;       // SimulatedSession lock 보호 (세션 종료 표시)

        // 소비자가 잠들 때 만드는 신호 (1회 소비)
        public TaskCompletionSource<bool>? Arrival;
        public TaskCompletionSource<bool>? Wake;

        protected DirectionBase()
        {
            WakeTimer = new Timer(WakeTimerCallback, this, Timeout.Infinite, Timeout.Infinite);
        }

        // 항목 도착 시 빈 큐 대기 소비자 깨우기
        public void SignalArrival()
        {
            Interlocked.Exchange(ref Arrival, null)?.TrySetResult(true);
        }

        // 지연 도래/변경 시 잠든 소비자 깨우기
        public void WakeNow()
        {
            Interlocked.Exchange(ref Wake, null)?.TrySetResult(true);
        }

        // 종료 신호: 도착 대기/지연 대기 모두 즉시 깨운다 (반드시 sim.Lock 보유 중 호출)
        public void Complete()
        {
            Completed = true;
            SignalArrival();
            WakeNow();
        }

        private static void WakeTimerCallback(object? state)
        {
            (state as DirectionBase)?.WakeNow();
        }
    }

    private sealed class DirectionState<T> : DirectionBase where T : QueuedItem
    {
        public readonly Queue<T> Queue = new();
    }

    // 세션별 지연 시뮬 상태 (지연이 설정된 세션만 생성, 두 값 모두 0이어도 종료 전까지 유지)
    private sealed class SimulatedSession
    {
        public readonly Session Session;
        public readonly object Lock = new();                 // enqueue/설정 변경 선형화
        public readonly CancellationTokenSource Cts = new(); // 세션 전역 취소 (소비자 2개 공유)
        public readonly DirectionState<ReceiveItem> Receive = new();
        public readonly DirectionState<SendItem> Send = new();

        public volatile bool Stopping; // RemoveAsync 진행 중 (enqueue 차단, 오래된 패킷 폐기)

        public SimulatedSession(Session session, int receiveDelayMs, int sendDelayMs)
        {
            Session = session;
            Receive.DelayMs = receiveDelayMs;
            Send.DelayMs = sendDelayMs;
        }

        // 등록 확정 후 소비자 시작 (lifecycle lock 보호 하에 호출, 재호출 무시)
        public void StartConsumers()
        {
            Receive.ConsumerTask ??= RunConsumerLoop(this, Receive, DeliverReceiveItem);
            Send.ConsumerTask ??= RunConsumerLoop(this, Send, DeliverSendItem);
        }

        // 소비자 시작 전 폐기(등록 경쟁 패자): 예약 자원(CTS/타이머)만 해제하면 끝난다
        public void Discard()
        {
            Cts.Dispose();
            Receive.WakeTimer.Dispose();
            Send.WakeTimer.Dispose();
        }
    }

    #endregion
}
