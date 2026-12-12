using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;

namespace TestClient;

// Windows 기본 타이머 해상도(약 15.6ms)에서는 Thread.Sleep이 최소 한 틱만큼 쉬어 5ms 스케줄을 못 지킨다 → 1ms로 올린다
internal static class TimerResolution
{
    private const uint PeriodMs = 1;

    [DllImport("winmm.dll")]
    private static extern uint timeBeginPeriod(uint period);

    [DllImport("winmm.dll")]
    private static extern uint timeEndPeriod(uint period);

    private static bool _raised;

    public static void Raise()
    {
        if (!OperatingSystem.IsWindows() || _raised) return;

        // 0 = 성공 (타이머 지원이 없는 환경에서는 기본 해상도로 동작한다)
        _raised = timeBeginPeriod(PeriodMs) == 0;
    }

    public static void Restore()
    {
        if (!_raised) return;

        timeEndPeriod(PeriodMs);
        _raised = false;
    }
}

// 1초마다 만드는 통계 스냅샷 (대시보드와 CSV가 같은 값을 쓴다)
public sealed class TesterStats
{
    public double ElapsedSeconds { get; init; }
    public int Target { get; init; }
    public int Online { get; init; }
    public int Connecting { get; init; }
    public int Lobby { get; init; }
    public int Kitchen { get; init; }
    public int StageResult { get; init; }
    public int Rooms { get; init; }
    public int Restarting { get; init; }
    public int DeadRooms { get; init; }
    public TrafficSnapshot Traffic { get; init; } = TrafficSnapshot.Empty;
    public LatencyStats PingWindow { get; init; }
    public LatencyStats PingLevel { get; init; }
    public LatencyStats MoveWindow { get; init; }
    public LatencyStats MoveLevel { get; init; }
    public LatencyStats ChatLevel { get; init; }
    public long StagesStarted { get; init; }
    public long StagesEnded { get; init; }
    public long CyclesDone { get; init; }
    public long CyclesSkipped { get; init; }
    public long CyclesAborted { get; init; }
    public long ConnectFailures { get; init; }
    public long Drops { get; init; }
    public long ProtocolErrors { get; init; }
    public long Restarts { get; init; }
    public double CpuPercent { get; init; }
    public int ThreadCount { get; init; }
    public int Gen0Collections { get; init; }
    public int Gen2Collections { get; init; }
    public double GcPauseMs { get; init; }
    public int Ticks { get; init; }
    public double AvgTickLagMs { get; init; }
    public double MaxTickLagMs { get; init; }
    public double AvgTickWorkMs { get; init; }
    public double MaxTickWorkMs { get; init; }
}

// 부하 테스터 본체: 목표 인원 유지(투입/제거/재시작), 공유 스케줄러, 초별 통계
public sealed class LoadTester
{
    private const int TickIntervalMs = 5;
    private const int ReconcileIntervalMs = 20;
    private const int StatsIntervalMs = 1000;
    private const int MaxRestartPerPair = 3;
    private const int DeadRetryMs = 10_000;
    private const int ShutdownWaitMs = 5000;
    private const int MaxLogsPerSecond = 20;

    private static long _startTimestamp = Stopwatch.GetTimestamp();

    // 프로세스 시작부터의 경과 시간 (모든 봇 타이머의 기준)
    public static long NowUs => (long)((Stopwatch.GetTimestamp() - _startTimestamp) * 1_000_000.0 / Stopwatch.Frequency);

    public static long NowMs => NowUs / 1000;

    private enum Counter
    {
        StageStarted,
        StageEnded,
        CycleDone,
        CycleSkipped,
        CycleAborted,
        ConnectFailure,
        Dropped,
        ProtocolError,
        Restart,
        Count
    }

    private readonly LoadTestOptions _options;
    private readonly ConsoleDashboard _dashboard;

    // _pairs/_bots 보호: 스케줄러 스레드가 수정하고 통계 스레드가 읽는다
    private readonly object _stateLock = new();
    private readonly List<BotPair> _pairs = new();

    // 종료되지 않은 모든 봇 (재시작으로 세대가 바뀐 옛 봇도 소켓이 닫힐 때까지 남는다)
    private readonly List<BotClient> _bots = new();

    private readonly long[] _phaseCounts = new long[Enum.GetValues<BotPhase>().Length];
    private readonly long[] _counters = new long[(int)Counter.Count];
    private readonly Process _process = Process.GetCurrentProcess();
    private readonly TaskCompletionSource _stopped = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private int _target;
    private int _stop;
    private double _rampCredit;
    private long _rampAt;

    // 스케줄러 → 통계 스레드로 넘기는 초별 지연/작업 시간 (마이크로초, 최댓값과 합계)
    private long _tickLagUs;
    private long _tickLagSumUs;
    private int _tickCount;
    private long _tickWorkUs;
    private long _tickWorkSumUs;

    private int _logBudget;

    private StreamWriter? _csv;
    private TesterStats? _lastStats;

    public LoadTestOptions Options => _options;
    public TrafficStats Traffic { get; } = new();
    public LatencyWindow PingRtt { get; } = new();
    public LatencyWindow MoveRtt { get; } = new();
    public LatencyWindow ChatRtt { get; } = new();

    public LoadTester(LoadTestOptions options)
    {
        _options = options;

        bool interactive = !options.Batch && !Console.IsInputRedirected && !Console.IsOutputRedirected;

        _dashboard = new ConsoleDashboard(interactive, ExecuteCommand);
    }

    public static async Task<int> RunAsync(LoadTestOptions options)
    {
        LoadTester tester = new(options);

        return await tester.RunAsync();
    }

    private async Task<int> RunAsync()
    {
        PrintBanner();

        TimerResolution.Raise();

        Console.CancelKeyPress += HandleCancelKeyPress;

        _target = _options.InitialClients;
        _rampAt = NowMs;

        if (_options.CsvPath != null) OpenCsv(_options.CsvPath);

        StartThread(SchedulerLoop, "load-scheduler");
        StartThread(StatsLoop, "load-stats");
        _dashboard.StartInput();

        await _stopped.Task;

        Console.CancelKeyPress -= HandleCancelKeyPress;
        TimerResolution.Restore();

        if (_csv != null) await _csv.DisposeAsync();

        _dashboard.Finish();
        _dashboard.WriteSummary(_lastStats, Traffic.GetTotals(), _options);

        return 0;
    }

    // === 스케줄러 ===

    // 전 봇을 5ms마다 한 번에 돈다 (봇마다 스레드/타이머를 두지 않는다)
    private void SchedulerLoop()
    {
        long nextTickUs = NowUs;
        long nextReconcileAt = nextTickUs / 1000;

        try
        {
            while (_stop == 0)
            {
                long tickUs = NowUs;
                long lagUs = tickUs - nextTickUs;

                UpdateMax(ref _tickLagUs, lagUs);
                Interlocked.Add(ref _tickLagSumUs, lagUs);
                Interlocked.Increment(ref _tickCount);

                long now = tickUs / 1000;

                for (int i = 0; i < _bots.Count; i++)
                {
                    _bots[i].Tick(now);
                }

                if (now >= nextReconcileAt)
                {
                    Reconcile(now);
                    nextReconcileAt = now + ReconcileIntervalMs;
                }

                long tickEndUs = NowUs;

                UpdateMax(ref _tickWorkUs, tickEndUs - tickUs);
                Interlocked.Add(ref _tickWorkSumUs, tickEndUs - tickUs);

                // 다음 틱은 격자 위의 다음 주기다 (일찍 깨어도 주기가 당겨지지 않는다).
                // 한 바퀴가 주기보다 오래 걸리면 몰아서 돌지 않고 다시 기준을 잡는다.
                nextTickUs += TickIntervalMs * 1000;

                if (nextTickUs <= tickEndUs) nextTickUs = tickEndUs + 1000;

                WaitUntil(nextTickUs);
            }
        }
        catch (Exception ex)
        {
            Log($"scheduler error: {ex.GetType().Name}: {ex.Message}");
            Volatile.Write(ref _stop, 1);
        }
        finally
        {
            DisconnectAll();
            _stopped.TrySetResult();
        }
    }

    // 남은 시간이 1ms 미만이 될 때까지 잔다 (잠에서 깨는 오차는 매번 다시 계산한다)
    private static void WaitUntil(long targetUs)
    {
        long remainingUs;

        while ((remainingUs = targetUs - NowUs) >= 2000)
        {
            Thread.Sleep((int)(remainingUs / 1000) - 1);
        }

        if (remainingUs >= 1000) Thread.Sleep(1);
    }

    private static void UpdateMax(ref long target, long value)
    {
        long seen;

        do
        {
            seen = Volatile.Read(ref target);

            if (value <= seen) return;
        }
        while (Interlocked.CompareExchange(ref target, value, seen) != seen);
    }

    private static Thread StartThread(ThreadStart start, string name)
    {
        Thread thread = new(start) { IsBackground = true, Name = name };

        thread.Start();

        return thread;
    }

    // 목표 인원에 맞춘다: 실패한 방 재시작, 종료된 봇 정리, 투입/제거 (스케줄러 스레드 전용)
    private void Reconcile(long now)
    {
        lock (_stateLock)
        {
            for (int i = _bots.Count - 1; i >= 0; i--)
            {
                if (_bots[i].IsTerminal) _bots.RemoveAt(i);
            }

            int population = 0;

            for (int i = 0; i < _pairs.Count; i++)
            {
                BotPair pair = _pairs[i];

                if (pair.Retired) continue;

                // 재시작 한도를 넘은 방은 일정 시간 뒤 다시 시도한다 (그동안 목표 인원에 포함되어 새 방을 만들지 않는다)
                if (pair.Dead)
                {
                    if (pair.IsRetryDue(now))
                    {
                        pair.Revive();
                    }
                    else
                    {
                        population += pair.LiveCount;
                        continue;
                    }
                }

                if (pair.Broken) RestartPair(pair, now);

                population += pair.LiveCount;
            }

            for (int i = _pairs.Count - 1; i >= 0; i--)
            {
                BotPair pair = _pairs[i];

                if (pair.Retired && IsFullyClosed(pair)) _pairs.RemoveAt(i);
            }

            int target = _target;

            // 휴지 시간 동안의 크레딧은 1초 분까지만 쌓인다 (증원 직후 최대 1초 분이 한 번에 투입된다)
            _rampCredit = Math.Min(_rampCredit + (now - _rampAt) / 1000.0 * Math.Max(1, _options.RampPerSecond), Math.Max(1, _options.RampPerSecond));
            _rampAt = now;

            if (population < target)
            {
                // 홀수 방(게스트만 빠진 방)부터 채운다. 스테이지 진행 중인 방은 서버가 입장을 받지 않으므로 로비의 방만 대상으로 한다
                for (int i = 0; i < _pairs.Count && population < target && _rampCredit >= 1; i++)
                {
                    BotPair pair = _pairs[i];

                    if (pair.Retired || pair.Dead || pair.Broken || pair.Guest != null) continue;
                    if (pair.Host == null || pair.Host.Phase != BotPhase.Lobby) continue;

                    BotClient guest = new(this, pair, false);

                    pair.AttachGuest(guest);
                    _bots.Add(guest);
                    guest.Start();

                    population++;
                    _rampCredit -= 1;
                }

                while (population < target && _rampCredit >= 1)
                {
                    bool withGuest = population + 1 < target;

                    CreatePair(withGuest);

                    population += withGuest ? 2 : 1;
                    _rampCredit -= 1;
                }
            }
            else if (population > target)
            {
                // 연결이 없는 재시도 대기 방부터 치운다
                for (int i = _pairs.Count - 1; i >= 0 && population > target; i--)
                {
                    BotPair pair = _pairs[i];

                    if (pair.Retired || !pair.Dead) continue;

                    population -= pair.LiveCount;
                    pair.Retire();
                }

                // 최신 방부터 줄인다 (1명만 빼야 하면 최신 방의 게스트만 뺀다)
                for (int i = _pairs.Count - 1; i >= 0 && population > target; i--)
                {
                    BotPair pair = _pairs[i];

                    if (pair.Retired || pair.Dead || pair.Broken) continue;

                    if (population - target == 1 && pair.Guest != null)
                    {
                        BotClient? guest = pair.DetachGuest();

                        if (guest == null) continue;

                        RetireGuest(guest);

                        population--;
                    }
                    else
                    {
                        population -= pair.LiveCount;

                        pair.Retire();
                        pair.Host?.BeginDisconnect(_options.DropOnQuit);
                        pair.Guest?.BeginDisconnect(_options.DropOnQuit);
                    }
                }
            }
        }
    }

    private void CreatePair(bool withGuest)
    {
        BotPair pair = new();
        BotClient host = new(this, pair, true);
        BotClient? guest = withGuest ? new BotClient(this, pair, false) : null;

        pair.Initialize(host, guest);
        _pairs.Add(pair);

        _bots.Add(host);
        host.Start();

        if (guest != null)
        {
            _bots.Add(guest);
            guest.Start();
        }
    }

    private void RestartPair(BotPair pair, long now)
    {
        // 살아 남은 쪽도 새 세대와 함께 새 방으로 간다 (옛 봇은 소켓이 닫힐 때까지 스케줄러가 계속 돈다)
        if (pair.Host != null && !pair.Host.IsTerminal) pair.Host.BeginDisconnect(_options.DropOnQuit);
        if (pair.Guest != null && !pair.Guest.IsTerminal) pair.Guest.BeginDisconnect(_options.DropOnQuit);

        if (pair.RestartCount >= MaxRestartPerPair)
        {
            pair.MarkDead(now, DeadRetryMs);
            return;
        }

        BotClient host = new(this, pair, true);
        BotClient? guest = pair.Guest != null ? new BotClient(this, pair, false) : null;

        pair.Restart(host, guest);
        Interlocked.Increment(ref _counters[(int)Counter.Restart]);

        _bots.Add(host);
        host.Start();

        if (guest != null)
        {
            _bots.Add(guest);
            guest.Start();
        }
    }

    // 방에서 뺀 게스트 한 명을 종료 대상으로 감싼다 (종료되면 다른 제거 방과 같이 치워진다)
    private void RetireGuest(BotClient guest)
    {
        BotPair pair = new();

        pair.Initialize(guest, null);
        pair.Retire();
        _pairs.Add(pair);

        guest.BeginDisconnect(_options.DropOnQuit);
    }

    private static bool IsFullyClosed(BotPair pair)
    {
        return (pair.Host == null || pair.Host.IsTerminal)
            && (pair.Guest == null || pair.Guest.IsTerminal);
    }

    // 살아 있는 봇을 모두 종료시키고 소켓이 닫힐 때까지 기다린다 (스케줄러 스레드 전용)
    private void DisconnectAll()
    {
        lock (_stateLock)
        {
            for (int i = 0; i < _bots.Count; i++)
            {
                _bots[i].BeginDisconnect(_options.DropOnQuit);
            }
        }

        long deadline = NowMs + ShutdownWaitMs;

        while (NowMs < deadline)
        {
            bool allClosed = true;
            long now = NowMs;

            lock (_stateLock)
            {
                for (int i = 0; i < _bots.Count; i++)
                {
                    BotClient bot = _bots[i];

                    if (bot.IsTerminal) continue;

                    allClosed = false;
                    bot.Tick(now);
                }
            }

            if (allClosed) return;

            Thread.Sleep(5);
        }
    }

    // === 통계 ===

    private void StatsLoop()
    {
        long nextAt = NowMs + StatsIntervalMs;
        long lastAt = NowMs;
        double lastCpuSeconds = _process.TotalProcessorTime.TotalSeconds;
        int lastGen0 = GC.CollectionCount(0);
        int lastGen2 = GC.CollectionCount(2);
        double lastGcPauseMs = GC.GetTotalPauseDuration().TotalMilliseconds;

        while (true)
        {
            long now = NowMs;

            if (now < nextAt)
            {
                Thread.Sleep((int)(nextAt - now));
                continue;
            }

            now = NowMs;
            double seconds = Math.Max(0.001, (now - lastAt) / 1000.0);
            lastAt = now;

            try
            {
                PingRtt.Rotate();
                MoveRtt.Rotate();
                ChatRtt.Rotate();

                double cpuSeconds = _process.TotalProcessorTime.TotalSeconds;
                int gen0 = GC.CollectionCount(0);
                int gen2 = GC.CollectionCount(2);
                double gcPauseMs = GC.GetTotalPauseDuration().TotalMilliseconds;

                TesterStats stats = Collect(now, seconds, (cpuSeconds - lastCpuSeconds) / seconds / Environment.ProcessorCount * 100,
                    gen0 - lastGen0, gen2 - lastGen2, gcPauseMs - lastGcPauseMs, _process.Threads.Count);

                lastCpuSeconds = cpuSeconds;
                lastGen0 = gen0;
                lastGen2 = gen2;
                lastGcPauseMs = gcPauseMs;

                _lastStats = stats;
                _dashboard.Render(stats);
                WriteCsv(stats);

                int used = Interlocked.Exchange(ref _logBudget, 0);

                if (used > MaxLogsPerSecond) _dashboard.WriteLine($"... {used - MaxLogsPerSecond} more log lines suppressed");
            }
            catch (Exception ex)
            {
                // 통계·출력 오류로 측정이 멈추지 않게 한다 (봇은 계속 돈다)
                Console.WriteLine($"[{ConsoleDashboard.FormatElapsed(now / 1000.0)}] stats error: {ex.GetType().Name}: {ex.Message}");
            }

            if (_stop != 0) return;

            if (_options.DurationSeconds > 0 && now >= (long)_options.DurationSeconds * 1000)
            {
                Log($"duration {_options.DurationSeconds}s reached, stopping");
                RequestStop();
                return;
            }

            nextAt += StatsIntervalMs;

            if (nextAt <= now) nextAt = now + StatsIntervalMs;
        }
    }

    private TesterStats Collect(long now, double seconds, double cpuPercent, int gen0, int gen2, double gcPauseMs, int threadCount)
    {
        int rooms = 0;
        int restarting = 0;
        int deadRooms = 0;

        lock (_stateLock)
        {
            for (int i = 0; i < _pairs.Count; i++)
            {
                BotPair pair = _pairs[i];

                if (pair.Retired) continue;

                if (pair.Dead)
                {
                    deadRooms++;
                }
                else if (pair.Broken)
                {
                    restarting++;
                }

                if (pair.Host != null && pair.Host.Phase is BotPhase.Lobby or BotPhase.Kitchen or BotPhase.StageResult) rooms++;
            }
        }

        return new TesterStats
        {
            ElapsedSeconds = now / 1000.0,
            Target = _target,
            Online = Phase(BotPhase.Lobby) + Phase(BotPhase.Kitchen) + Phase(BotPhase.StageResult),
            Connecting = Phase(BotPhase.Pending) + Phase(BotPhase.Connecting) + Phase(BotPhase.Handshaking)
                + Phase(BotPhase.CreatingRoom) + Phase(BotPhase.WaitingRoom) + Phase(BotPhase.Joining),
            Lobby = Phase(BotPhase.Lobby),
            Kitchen = Phase(BotPhase.Kitchen),
            StageResult = Phase(BotPhase.StageResult),
            Rooms = rooms,
            Restarting = restarting,
            DeadRooms = deadRooms,
            Traffic = Traffic.TakeSnapshot(seconds),
            PingWindow = PingRtt.Window,
            PingLevel = PingRtt.Level,
            MoveWindow = MoveRtt.Window,
            MoveLevel = MoveRtt.Level,
            ChatLevel = ChatRtt.Level,
            StagesStarted = GetCounter(Counter.StageStarted),
            StagesEnded = GetCounter(Counter.StageEnded),
            CyclesDone = GetCounter(Counter.CycleDone),
            CyclesSkipped = GetCounter(Counter.CycleSkipped),
            CyclesAborted = GetCounter(Counter.CycleAborted),
            ConnectFailures = GetCounter(Counter.ConnectFailure),
            Drops = GetCounter(Counter.Dropped),
            ProtocolErrors = GetCounter(Counter.ProtocolError),
            Restarts = GetCounter(Counter.Restart),
            CpuPercent = cpuPercent,
            ThreadCount = threadCount,
            Gen0Collections = gen0,
            Gen2Collections = gen2,
            GcPauseMs = gcPauseMs,
            MaxTickLagMs = Math.Max(0, Interlocked.Exchange(ref _tickLagUs, 0) / 1000.0),
            AvgTickLagMs = Math.Max(0, Interlocked.Exchange(ref _tickLagSumUs, 0) / 1000.0 / Math.Max(1, Volatile.Read(ref _tickCount))),
            MaxTickWorkMs = Math.Max(0, Interlocked.Exchange(ref _tickWorkUs, 0) / 1000.0),
            AvgTickWorkMs = Interlocked.Exchange(ref _tickWorkSumUs, 0) / 1000.0 / Math.Max(1, Volatile.Read(ref _tickCount)),
            Ticks = Interlocked.Exchange(ref _tickCount, 0)
        };
    }

    private int Phase(BotPhase phase)
    {
        return (int)Interlocked.Read(ref _phaseCounts[(int)phase]);
    }

    private long GetCounter(Counter counter)
    {
        return Interlocked.Read(ref _counters[(int)counter]);
    }

    public void AddPhaseCount(BotPhase phase, int delta)
    {
        Interlocked.Add(ref _phaseCounts[(int)phase], delta);
    }

    public void RecordStageStarted()
    {
        Interlocked.Increment(ref _counters[(int)Counter.StageStarted]);
    }

    public void RecordStageEnded()
    {
        Interlocked.Increment(ref _counters[(int)Counter.StageEnded]);
    }

    public void RecordCycleDone()
    {
        Interlocked.Increment(ref _counters[(int)Counter.CycleDone]);
    }

    public void RecordCycleSkipped()
    {
        Interlocked.Increment(ref _counters[(int)Counter.CycleSkipped]);
    }

    public void RecordCycleAborted()
    {
        Interlocked.Increment(ref _counters[(int)Counter.CycleAborted]);
    }

    public void RecordConnectFailure()
    {
        Interlocked.Increment(ref _counters[(int)Counter.ConnectFailure]);
    }

    public void RecordProtocolError()
    {
        Interlocked.Increment(ref _counters[(int)Counter.ProtocolError]);
    }

    public void RecordDropped()
    {
        Interlocked.Increment(ref _counters[(int)Counter.Dropped]);
    }

    // 봇·테스터 메시지: 대화형 모드는 화면의 로그 영역으로, 배치 모드는 즉시 출력 (초당 개수 제한)
    public void Log(string message)
    {
        if (Interlocked.Increment(ref _logBudget) > MaxLogsPerSecond) return;

        _dashboard.WriteLine($"[{ConsoleDashboard.FormatElapsed(NowMs / 1000.0)}] {message}");
    }

    // 패킷 추적 (--trace): 한 봇의 모든 송수신 패킷을 바로 출력한다
    public void Trace(string message)
    {
        Console.WriteLine($"[{NowMs,8} ms] {message}");
    }

    // 레벨 통계 초기화: 클라 수를 바꾸거나 r을 입력한 시점부터 다시 잰다
    private void ResetLevel()
    {
        PingRtt.ResetLevel();
        MoveRtt.ResetLevel();
        ChatRtt.ResetLevel();
        Array.Clear(_counters);
    }

    // === 명령 ===

    // "<N>" 목표 설정 · "+N"/"-N" 증감 · "r" 통계 초기화 · "p" 패킷 목록 토글 · "q" 종료
    private void ExecuteCommand(string command)
    {
        if (command.Length == 0) return;

        switch (command.ToLowerInvariant())
        {
            case "q":
            case "quit":
            case "exit":
                Log("quitting: disconnecting all clients");
                RequestStop();
                return;

            case "r":
            case "reset":
                ResetLevel();
                Log("level stats reset");
                return;

            case "p":
            case "packets":
                _dashboard.TogglePackets();
                return;

            case "h":
            case "help":
                Log("commands: <N> set clients | +N add | -N remove | r reset stats | p toggle packets | q quit");
                return;
        }

        char head = command[0];

        if (head is '+' or '-')
        {
            if (int.TryParse(command.AsSpan(1), NumberStyles.Integer, CultureInfo.InvariantCulture, out int amount) && amount >= 0)
            {
                SetTarget(head == '+' ? (long)_target + amount : (long)_target - amount);
                return;
            }
        }
        else if (int.TryParse(command, NumberStyles.Integer, CultureInfo.InvariantCulture, out int clients) && clients >= 0)
        {
            SetTarget(clients);
            return;
        }

        Log($"unknown command: {command} (commands: <N> set clients | +N add | -N remove | r reset stats | p toggle packets | q quit)");
    }

    private void SetTarget(long clients)
    {
        int target = (int)Math.Clamp(clients, 0, 1_000_000);

        Volatile.Write(ref _target, target);
        ResetLevel();

        Log($"target clients = {target}");
    }

    public void RequestStop()
    {
        Volatile.Write(ref _stop, 1);
    }

    private void HandleCancelKeyPress(object? sender, ConsoleCancelEventArgs e)
    {
        // Ctrl+C도 정상 종료 경로를 탄다 (봇 전원이 종료 프레임을 보내고 나서 프로세스가 끝난다)
        e.Cancel = true;
        RequestStop();
    }

    // === 출력 ===

    private void PrintBanner()
    {
        _dashboard.WriteLine("Witch-Cant-Cook load tester");
        _dashboard.WriteLine($"  server    {_options.Host}:{_options.Port}   clients {_options.InitialClients}   ramp {_options.RampPerSecond}/s");
        _dashboard.WriteLine($"  move {_options.MoveIntervalMs} ms   ping {_options.PingIntervalMs} ms   actions x{_options.ActionScale.ToString(CultureInfo.InvariantCulture)}   stage {_options.Stage}   seed {_options.Seed}");
        _dashboard.WriteLine("  commands  <N> set clients | +N add | -N remove | r reset stats | p toggle packets | q quit");
        _dashboard.WriteLine("  errors = connect failures / dropped / protocol   cycles = done / skipped / aborted   stages = started / ended");
    }

    private void OpenCsv(string path)
    {
        try
        {
            bool writeHeader = !File.Exists(path) || new FileInfo(path).Length == 0;

            _csv = new StreamWriter(path, append: true, new UTF8Encoding(true));

            if (writeHeader)
            {
                _csv.WriteLine("elapsed_s,target,online,connecting,lobby,kitchen,stage_result,rooms,"
                    + "sent_pps,sent_kbps,recv_pps,recv_kbps,"
                    + "ping_n,ping_avg_ms,ping_p50_ms,ping_p95_ms,ping_p98_ms,ping_p99_ms,ping_max_ms,"
                    + "move_n,move_avg_ms,move_p50_ms,move_p95_ms,move_p98_ms,move_p99_ms,move_max_ms,"
                    + "stages_started,stages_ended,cycles_done,cycles_skipped,cycles_aborted,"
                    + "connect_failures,drops,protocol_errors,restarts,tester_cpu_pct,tester_threads,gen0,gen2,gc_pause_ms,tick_lag_max_ms,tick_work_max_ms,tick_work_avg_ms,tick_rate");
            }
        }
        catch (Exception ex)
        {
            _csv = null;
            _dashboard.WriteLine($"failed to open csv '{path}': {ex.Message}");
        }
    }

    private void WriteCsv(TesterStats s)
    {
        if (_csv == null) return;

        try
        {
            StringBuilder row = new(512);

            row.Append(s.ElapsedSeconds.ToString("F1", CultureInfo.InvariantCulture)).Append(',')
                .Append(s.Target).Append(',')
                .Append(s.Online).Append(',')
                .Append(s.Connecting).Append(',')
                .Append(s.Lobby).Append(',')
                .Append(s.Kitchen).Append(',')
                .Append(s.StageResult).Append(',')
                .Append(s.Rooms).Append(',')
                .Append(F(s.Traffic.SentPacketsPerSecond)).Append(',')
                .Append(F(s.Traffic.SentKBps)).Append(',')
                .Append(F(s.Traffic.ReceivedPacketsPerSecond)).Append(',')
                .Append(F(s.Traffic.ReceivedKBps)).Append(',');

            AppendLatency(row, s.PingWindow);
            AppendLatency(row, s.MoveWindow);

            row.Append(s.StagesStarted).Append(',')
                .Append(s.StagesEnded).Append(',')
                .Append(s.CyclesDone).Append(',')
                .Append(s.CyclesSkipped).Append(',')
                .Append(s.CyclesAborted).Append(',')
                .Append(s.ConnectFailures).Append(',')
                .Append(s.Drops).Append(',')
                .Append(s.ProtocolErrors).Append(',')
                .Append(s.Restarts).Append(',')
                .Append(F(s.CpuPercent)).Append(',')
                .Append(s.ThreadCount).Append(',')
                .Append(s.Gen0Collections).Append(',')
                .Append(s.Gen2Collections).Append(',')
                .Append(F(s.GcPauseMs)).Append(',')
                .Append(F(s.MaxTickLagMs)).Append(',')
                .Append(F(s.MaxTickWorkMs)).Append(',')
                .Append(F(s.AvgTickWorkMs)).Append(',')
                .Append(s.Ticks);

            _csv.WriteLine(row.ToString());
            _csv.Flush();
        }
        catch (Exception ex)
        {
            _dashboard.WriteLine($"csv write failed, csv output stopped: {ex.Message}");

            _csv = null;
        }
    }

    private static void AppendLatency(StringBuilder row, LatencyStats s)
    {
        row.Append(s.Count).Append(',')
            .Append(F(s.AvgMs)).Append(',')
            .Append(F(s.P50Ms)).Append(',')
            .Append(F(s.P95Ms)).Append(',')
            .Append(F(s.P98Ms)).Append(',')
            .Append(F(s.P99Ms)).Append(',')
            .Append(F(s.MaxMs)).Append(',');
    }

    private static string F(double value)
    {
        return value.ToString("F2", CultureInfo.InvariantCulture);
    }
}
