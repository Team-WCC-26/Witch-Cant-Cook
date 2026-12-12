using System.Globalization;
using System.Runtime.InteropServices;

namespace TestClient;

// 콘솔 출력: 대화형 모드는 고정 영역을 매초 다시 그리고 입력 줄을 유지한다, 배치 모드는 초당 한 줄
public sealed class ConsoleDashboard
{
    private const int MaxLogLines = 5;
    private const int MaxPacketRows = 10;
    private const int MaxLogEntries = 40;

    private const int StdInputHandle = -10;
    private const uint EnableQuickEditMode = 0x0040;
    private const uint EnableExtendedFlags = 0x0080;

    [DllImport("kernel32.dll")]
    private static extern nint GetStdHandle(int handle);

    [DllImport("kernel32.dll")]
    private static extern bool GetConsoleMode(nint handle, out uint mode);

    [DllImport("kernel32.dll")]
    private static extern bool SetConsoleMode(nint handle, uint mode);

    private readonly Action<string> _onCommand;
    private readonly bool _interactive;

    // 화면 구성(_top/_shownHeight/_input/_log)은 이 락으로 보호한다 (통계 스레드가 그리고 입력 스레드가 입력 줄을 고친다)
    private readonly object _renderLock = new();
    private readonly Queue<string> _log = new();

    private int _top;         // 고정 영역 첫 줄의 버퍼 좌표
    private int _width;       // 직전 출력 시점의 버퍼 너비
    private int _shownHeight; // 직전에 그린 고정 영역 줄 수 (0 = 아직 기준점 없음)
    private string _input = string.Empty;
    private int _showPackets = 1;
    private bool _finished;
    private uint _originalConsoleMode;
    private bool _consoleModeChanged;

    public ConsoleDashboard(bool interactive, Action<string> onCommand)
    {
        _interactive = interactive;
        _onCommand = onCommand;

        if (interactive) DisableQuickEdit();
    }

    public void WriteLine(string line)
    {
        if (!_interactive || _finished)
        {
            Console.WriteLine(line);
            return;
        }

        lock (_renderLock)
        {
            _log.Enqueue(line);

            while (_log.Count > MaxLogEntries) _log.Dequeue();
        }
    }

    public void TogglePackets()
    {
        Volatile.Write(ref _showPackets, Volatile.Read(ref _showPackets) ^ 1);
    }

    // 초별 화면 갱신
    public void Render(TesterStats stats)
    {
        if (!_interactive)
        {
            Console.WriteLine(FormatLine(stats));
            return;
        }

        lock (_renderLock)
        {
            try
            {
                List<string> lines = BuildLines(stats, Console.BufferHeight - 1);
                int previousTop = _top;
                int previousHeight = _shownHeight;

                EnsureAnchored(lines.Count);

                for (int i = 0; i < lines.Count; i++)
                {
                    Console.SetCursorPosition(0, _top + i);
                    Console.Write(Fit(lines[i]));
                }

                // 영역이 줄었으면(패널 접기) 남은 줄을 지운다
                if (previousHeight > lines.Count && previousTop == _top)
                {
                    for (int i = lines.Count; i < previousHeight; i++)
                    {
                        Console.SetCursorPosition(0, _top + i);
                        Console.Write(Fit(string.Empty));
                    }
                }

                WriteInputLine();
            }
            catch (Exception)
            {
                // 콘솔 크기 변경 등으로 고정 영역을 쓸 수 없으면 다음 초에 기준점을 다시 잡는다
                _shownHeight = 0;
            }
        }
    }

    // 고정 영역이 화면 버퍼에 들어가도록 기준점을 잡는다 (Render의 _renderLock 안에서 호출)
    private void EnsureAnchored(int height)
    {
        int bufferWidth = Console.BufferWidth;
        int bufferHeight = Console.BufferHeight;

        _width = bufferWidth;

        if (_shownHeight != 0 && _top >= 0 && _top + height - 1 < bufferHeight)
        {
            _shownHeight = height;
            return;
        }

        // 커서 아래에 새 영역을 확보한다 (버퍼가 스크롤되어도 마지막 커서 위치 기준으로 기준점을 잡는다)
        for (int i = 0; i < height; i++)
        {
            Console.WriteLine();
        }

        _top = Console.CursorTop - height;
        _shownHeight = height;
    }

    private List<string> BuildLines(TesterStats s, int maxHeight)
    {
        List<string> lines = new();
        TrafficSnapshot traffic = s.Traffic;

        // 기본 줄은 80열 콘솔에도 잘리지 않도록 짧게 유지한다
        lines.Add(Inv(
            $"Witch-Cant-Cook load tester  {FormatElapsed(s.ElapsedSeconds)}  target {s.Target:N0}"));
        lines.Add(Inv(
            $"clients  online {s.Online:N0}  lobby {s.Lobby:N0}  kitchen {s.Kitchen:N0}  result {s.StageResult:N0}"));
        lines.Add(Inv(
            $"rooms    {s.Rooms:N0}  connecting {s.Connecting:N0}  restarting {s.Restarting:N0}  waiting-retry {s.DeadRooms:N0}"));
        lines.Add(Inv(
            $"up       {traffic.SentPacketsPerSecond:N0} p/s  {traffic.SentKBps:F1} KB/s  ({PerClient(traffic.SentPacketsPerSecond, s.Online)} p/s per client)"));
        lines.Add(Inv(
            $"down     {traffic.ReceivedPacketsPerSecond:N0} p/s  {traffic.ReceivedKBps / 1024:F2} MB/s  ({PerClient(traffic.ReceivedPacketsPerSecond, s.Online)} p/s per client)"));
        lines.Add($"ping 10s  {FormatLatency(s.PingWindow)}");
        lines.Add($"ping level {FormatLatency(s.PingLevel)}");
        lines.Add($"move 10s  {FormatLatency(s.MoveWindow)}");
        lines.Add($"move level {FormatLatency(s.MoveLevel)}");

        if (s.ChatLevel.Count > 0)
        {
            lines.Add($"chat level {FormatLatency(s.ChatLevel)}");
        }

        lines.Add(Inv(
            $"stages {s.StagesStarted:N0}/{s.StagesEnded:N0} (started/ended)  cycles done {s.CyclesDone:N0} skipped {s.CyclesSkipped:N0} aborted {s.CyclesAborted:N0}"));
        lines.Add(Inv(
            $"errors connect {s.ConnectFailures:N0} dropped {s.Drops:N0} protocol {s.ProtocolErrors:N0} restarts {s.Restarts:N0}"));
        lines.Add(Inv(
            $"tester cpu {s.CpuPercent:F1}% threads {s.ThreadCount:N0} gc gen0 {s.Gen0Collections:N0} gen2 {s.Gen2Collections:N0} pause {s.GcPauseMs:F1} ms"));
        lines.Add(Inv(
            $"scheduler {s.Ticks:N0} ticks/s  lag {s.AvgTickLagMs:F2}/{s.MaxTickLagMs:F1} ms  work {s.AvgTickWorkMs:F2}/{s.MaxTickWorkMs:F2} ms (avg/max)"));

        // 남는 줄 수를 패킷 목록과 로그에 나눈다 (입력 줄 한 줄은 남긴다)
        int available = maxHeight - 1 - lines.Count;
        int packetRows = 0;

        if (Volatile.Read(ref _showPackets) != 0)
        {
            packetRows = Math.Clamp((available - 2 - MaxLogLines) / 2, 0, MaxPacketRows);
        }

        if (packetRows > 0)
        {
            lines.Add("packets  last 1s (p: hide)");
            AppendPacketLines(lines, "C->S", traffic.Sent, packetRows);
            AppendPacketLines(lines, "S->C", traffic.Received, packetRows);

            available -= 1 + packetRows * 2;
        }

        int logLines = Math.Clamp(available - 1, 0, MaxLogLines);

        if (logLines > 0)
        {
            lines.Add("log  (h: commands)");

            int skip = _log.Count - logLines;

            foreach (string entry in _log)
            {
                if (skip-- > 0) continue;

                lines.Add("  " + entry);
            }
        }

        return lines;
    }

    private static void AppendPacketLines(List<string> lines, string direction, List<PacketRate> rates, int rows)
    {
        int count = Math.Min(rows, rates.Count);

        for (int i = 0; i < count; i++)
        {
            PacketRate rate = rates[i];

            lines.Add(string.Create(CultureInfo.InvariantCulture,
                $"  {direction} {rate.Name,-26} {rate.Pps,9:N0} p/s {rate.KBps,8:F1} KB/s"));
        }
    }

    // 줄을 버퍼 너비 - 1에 맞춘다 (마지막 열에 쓰면 콘솔이 자동으로 줄을 바꿔 화면이 밀린다)
    private string Fit(string line)
    {
        int width = Math.Max(1, _width - 1);

        if (line.Length > width) return line[..width];

        return line.Length == width ? line : line + new string(' ', width - line.Length);
    }

    private void WriteInputLine()
    {
        if (_shownHeight == 0) return;

        Console.SetCursorPosition(0, _top + _shownHeight - 1);
        Console.Write(Fit("> " + _input));
    }

    // 종료: 커서를 고정 영역 아래로 보내 요약이 이어서 출력되게 한다
    public void Finish()
    {
        if (!_interactive) return;

        lock (_renderLock)
        {
            _finished = true;

            try
            {
                if (_shownHeight != 0)
                {
                    Console.SetCursorPosition(0, _top + _shownHeight - 1);
                    Console.WriteLine();
                }
            }
            catch (Exception)
            {
                // 콘솔이 이미 닫혔다
            }

            _shownHeight = 0;
            RestoreConsoleMode();
        }
    }

    // === 입력 ===

    public void StartInput()
    {
        Thread thread = new(InputLoop)
        {
            IsBackground = true,
            Name = "load-input"
        };

        thread.Start();
    }

    private void InputLoop()
    {
        if (_interactive)
        {
            InteractiveInputLoop();
        }
        else
        {
            LineInputLoop();
        }
    }

    // 대화형: 키를 가로채서 입력 줄에 직접 보여준다
    private void InteractiveInputLoop()
    {
        try
        {
            while (true)
            {
                ConsoleKeyInfo key = Console.ReadKey(true);
                string? command = null;

                lock (_renderLock)
                {
                    if (key.Key == ConsoleKey.Enter)
                    {
                        command = _input;
                        _input = string.Empty;
                    }
                    else if (key.Key == ConsoleKey.Backspace)
                    {
                        if (_input.Length > 0) _input = _input[..^1];
                    }
                    else if (key.Key == ConsoleKey.Escape)
                    {
                        _input = string.Empty;
                    }
                    else if (key.KeyChar != '\0' && !char.IsControl(key.KeyChar))
                    {
                        _input += key.KeyChar;
                    }

                    WriteInputLine();
                }

                if (command != null) _onCommand(command.Trim());
            }
        }
        catch (Exception)
        {
            // Ctrl+C, 콘솔 닫힘, 입력 리다이렉션
        }
    }

    // 배치: stdin 한 줄이 명령 하나 (파이프로 명령을 넣을 수 있다)
    private void LineInputLoop()
    {
        try
        {
            while (true)
            {
                string? line = Console.ReadLine();

                if (line == null) return;

                _onCommand(line.Trim());
            }
        }
        catch (Exception)
        {
            // Ctrl+C, stdin 닫힘
        }
    }

    // 콘솔 창을 마우스로 클릭하면 선택 모드로 걸려 출력이 멈춘다 (QuickEdit) → 끈다
    private void DisableQuickEdit()
    {
        try
        {
            nint handle = GetStdHandle(StdInputHandle);

            if (!GetConsoleMode(handle, out uint mode)) return;

            _originalConsoleMode = mode;
            _consoleModeChanged = SetConsoleMode(handle, (mode & ~EnableQuickEditMode) | EnableExtendedFlags);
        }
        catch (Exception)
        {
            // 콘솔 핸들을 얻을 수 없는 환경
        }
    }

    private void RestoreConsoleMode()
    {
        if (!_consoleModeChanged) return;

        SetConsoleMode(GetStdHandle(StdInputHandle), _originalConsoleMode);
        _consoleModeChanged = false;
    }

    // === 서식 ===

    // 숫자 서식을 문화권과 무관하게 고정한다 (문화권별 쉼표/소수점 차이를 없앤다)
    private static string Inv(FormattableString text)
    {
        return text.ToString(CultureInfo.InvariantCulture);
    }

    public static string FormatElapsed(double seconds)
    {
        return TimeSpan.FromSeconds(seconds).ToString(@"hh\:mm\:ss", CultureInfo.InvariantCulture);
    }

    public static string FormatLatency(LatencyStats s)
    {
        if (s.Count == 0) return "n=0";

        // 백분위수가 한계값 이상이면 실제 값을 알 수 없다 (초과분 버킷): ">512"처럼 표시한다
        return Inv(
            $"n={s.Count:N0} avg {s.AvgMs:F2} p50 {Percentile(s.P50Ms)} p95 {Percentile(s.P95Ms)} p98 {Percentile(s.P98Ms)} p99 {Percentile(s.P99Ms)} max {s.MaxMs:F2} ms");
    }

    private static string Percentile(double ms)
    {
        return ms >= LatencyTracker.OverflowMs ? $">{LatencyTracker.OverflowMs:F0}" : ms.ToString("F2", CultureInfo.InvariantCulture);
    }

    private static string PerClient(double pps, int clients)
    {
        return clients > 0 ? (pps / clients).ToString("F1", CultureInfo.InvariantCulture) : "-";
    }

    public static string FormatLine(TesterStats s)
    {
        return Inv(
            $"[{FormatElapsed(s.ElapsedSeconds)}] target {s.Target:N0} online {s.Online:N0} (lobby {s.Lobby:N0} kitchen {s.Kitchen:N0} result {s.StageResult:N0}) connecting {s.Connecting:N0} rooms {s.Rooms:N0}")
            + Inv($" | up {s.Traffic.SentPacketsPerSecond:N0} p/s {s.Traffic.SentKBps:F1} KB/s down {s.Traffic.ReceivedPacketsPerSecond:N0} p/s {s.Traffic.ReceivedKBps / 1024:F2} MB/s")
            + Inv($" | ping {FormatLatency(s.PingWindow)} | move {FormatLatency(s.MoveWindow)}")
            + Inv($" | stages {s.StagesStarted:N0}/{s.StagesEnded:N0} cycles {s.CyclesDone:N0}/{s.CyclesSkipped:N0}/{s.CyclesAborted:N0}")
            + Inv($" | err {s.ConnectFailures:N0}/{s.Drops:N0}/{s.ProtocolErrors:N0} restarts {s.Restarts:N0} | cpu {s.CpuPercent:F1}% | tick {s.Ticks:N0}/s lag {s.AvgTickLagMs:F2}/{s.MaxTickLagMs:F1} work {s.AvgTickWorkMs:F2}/{s.MaxTickWorkMs:F2} gc {s.GcPauseMs:F1} ms");
    }

    // 종료 요약 (레벨 통계 기준)
    public void WriteSummary(TesterStats? stats, TrafficTotals totals, LoadTestOptions options)
    {
        if (stats == null)
        {
            WriteLine("no stats collected");
            return;
        }

        WriteLine(Inv(
            $"=== summary  elapsed {FormatElapsed(stats.ElapsedSeconds)}  target {stats.Target:N0}  online {stats.Online:N0} ==="));
        WriteLine(Inv(
            $"sent      {totals.SentPackets:N0} packets  {totals.SentBytes / 1024.0 / 1024.0:F1} MB"));
        WriteLine(Inv(
            $"received  {totals.ReceivedPackets:N0} packets  {totals.ReceivedBytes / 1024.0 / 1024.0:F1} MB"));
        WriteLine($"ping RTT (level)  {FormatLatency(stats.PingLevel)}");
        WriteLine($"move RTT (level)  {FormatLatency(stats.MoveLevel)}");

        if (options.ChatHz > 0f)
        {
            WriteLine($"chat RTT (level)  {FormatLatency(stats.ChatLevel)}");
        }

        WriteLine(Inv(
            $"stages started {stats.StagesStarted:N0}  ended {stats.StagesEnded:N0}   cooking cycles done {stats.CyclesDone:N0}  skipped {stats.CyclesSkipped:N0}  aborted {stats.CyclesAborted:N0}"));
        WriteLine(Inv(
            $"errors  connect failures {stats.ConnectFailures:N0}  dropped {stats.Drops:N0}  protocol {stats.ProtocolErrors:N0}  restarts {stats.Restarts:N0}"));
    }
}
