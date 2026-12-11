using System.Globalization;

namespace TestClient;

// 부하 테스터 실행 옵션 (명령줄 인자)
public sealed class LoadTestOptions
{
    // MainScene 기준 고정 도구 등록 목록: 솥 1 · 조리대 8 · 점프대 1 · 오븐 1 · 쓰레기통 1 · 제출구 1
    public static readonly int[] DefaultRegisterTools =
    {
        40,
        60, 60, 60, 60, 60, 60, 60, 60,
        70,
        80,
        90,
        100
    };

    public string Host { get; set; } = "127.0.0.1";
    public int Port { get; set; } = 4040;
    public int InitialClients { get; set; }
    public int RampPerSecond { get; set; } = 200;
    public int DurationSeconds { get; set; }
    public int MoveIntervalMs { get; set; } = 60;
    public int PingIntervalMs { get; set; } = 5000;
    public bool SendPingResult { get; set; }
    public float ActionScale { get; set; } = 1f;
    public int Stage { get; set; } = 1;
    public int[] RegisterTools { get; set; } = DefaultRegisterTools;
    public float LobbyMinSeconds { get; set; } = 3f;
    public float LobbyMaxSeconds { get; set; } = 10f;
    public float ChatHz { get; set; }
    public bool UseHello { get; set; } = true;
    public bool SendGetRoom { get; set; }
    public bool DropOnQuit { get; set; }
    public bool Batch { get; set; }
    public string? CsvPath { get; set; }
    public int TraceBotId { get; set; } = -1;
    public int Seed { get; set; } = Environment.TickCount;

    // 파싱 실패 사유 (null이면 정상)
    public string? Error { get; set; }

    public static bool IsUsageRequest(string[] args)
    {
        return args.Any(arg => arg is "--help" or "-?" or "help");
    }

    public static LoadTestOptions Parse(string[] args)
    {
        LoadTestOptions options = new();

        for (int i = 0; i < args.Length; i++)
        {
            string arg = args[i];

            if (int.TryParse(arg, out int bareClients))
            {
                options.InitialClients = Math.Max(0, bareClients);
                continue;
            }

            switch (arg)
            {
                case "-h":
                case "--host":
                    options.Host = Take(args, ref i, options);
                    break;

                case "-p":
                case "--port":
                    options.Port = Math.Max(1, TakeInt(args, ref i, options));
                    break;

                case "-n":
                case "--clients":
                    options.InitialClients = Math.Max(0, TakeInt(args, ref i, options));
                    break;

                case "--ramp":
                    options.RampPerSecond = Math.Max(1, TakeInt(args, ref i, options));
                    break;

                case "--duration":
                    options.DurationSeconds = Math.Max(0, TakeInt(args, ref i, options));
                    break;

                case "--move-ms":
                    options.MoveIntervalMs = Math.Max(10, TakeInt(args, ref i, options));
                    break;

                case "--ping-ms":
                    options.PingIntervalMs = Math.Max(100, TakeInt(args, ref i, options));
                    break;

                case "--ping-result":
                    options.SendPingResult = true;
                    break;

                case "--actions":
                    options.ActionScale = Math.Max(0f, TakeFloat(args, ref i, options));
                    break;

                case "--stage":
                    options.Stage = Math.Max(1, TakeInt(args, ref i, options));
                    break;

                case "--tools":
                    options.RegisterTools = ParseTools(Take(args, ref i, options), options);
                    break;

                case "--lobby":
                    ParseLobby(Take(args, ref i, options), options);
                    break;

                case "--chat-hz":
                    options.ChatHz = Math.Max(0f, TakeFloat(args, ref i, options));
                    break;

                case "--getroom":
                    options.SendGetRoom = true;
                    break;

                case "--no-hello":
                    options.UseHello = false;
                    break;

                case "--drop":
                    options.DropOnQuit = true;
                    break;

                case "--batch":
                    options.Batch = true;
                    break;

                case "--csv":
                    options.CsvPath = Take(args, ref i, options);
                    break;

                case "--trace":
                    options.TraceBotId = Math.Max(0, TakeInt(args, ref i, options));
                    break;

                case "--seed":
                    options.Seed = TakeInt(args, ref i, options);
                    break;

                default:
                    options.Error = $"Unknown argument: {arg}";
                    return options;
            }
        }

        options.LobbyMaxSeconds = Math.Max(options.LobbyMinSeconds, options.LobbyMaxSeconds);

        // 패킷 추적 로그는 대화형 화면을 깨뜨리지 않는 한 줄 출력 모드에서만 쓴다
        if (options.TraceBotId >= 0) options.Batch = true;

        return options;
    }

    public static void PrintUsage()
    {
        Console.WriteLine(
            "Witch-Cant-Cook Load Tester\n" +
            "\n" +
            "Usage:\n" +
            "  TestClient [options] [clients]   run the load tester\n" +
            "  TestClient db                    dump the Google Sheet data (legacy)\n" +
            "\n" +
            "Options:\n" +
            "  -h, --host <ip>         server address (default 127.0.0.1)\n" +
            "  -p, --port <n>          server port (default 4040)\n" +
            "  -n, --clients <n>       initial client count (default 0)\n" +
            "      --ramp <n>          connects per second (default 200)\n" +
            "      --duration <s>      stop after s seconds (default: run until quit)\n" +
            "      --move-ms <ms>      C_PlayerMove interval (default 60, the real client's rate)\n" +
            "      --ping-ms <ms>      C_Ping interval (default 5000, the real keepalive)\n" +
            "      --ping-result       send C_PingResult on every pong like the Ping UI (default off)\n" +
            "      --actions <x>       cooking speed multiplier (default 1, 0 disables cooking)\n" +
            "      --stage <n>         stage selected in the first lobby (default 1)\n" +
            "      --tools <spec>      fixed tools registered on kitchen entry (default 40,60x8,70,80,90,100)\n" +
            "      --lobby <min>-<max> lobby dwell in seconds (default 3-10)\n" +
            "      --chat-hz <hz>      legacy chat echo RTT probe per client (default 0 = off)\n" +
            "      --getroom           guests send C_GetRoom before joining\n" +
            "      --no-hello          connect without SessionHello (legacy path)\n" +
            "      --drop              close sockets without C_Disconnect (simulates crashes)\n" +
            "      --batch             one line per second instead of the interactive dashboard\n" +
            "      --csv <path>        append per-second stats to a CSV file\n" +
            "      --trace <botId>     log every packet of one bot (implies --batch)\n" +
            "      --seed <n>          random seed\n" +
            "\n" +
            "Interactive commands: <N> set clients | +N add | -N remove | r reset stats | p toggle packets | q quit\n" +
            "  The same commands can be piped to stdin in --batch mode.\n" +
            "\n" +
            "Measured:\n" +
            "  ping RTT  C_Ping -> S_Pong (network + server dispatch)\n" +
            "  move RTT  C_PlayerMove -> my position echoed in S_WorldState (shard queue + tick + send)\n" +
            "  10s       last 10 seconds      level: since the last client count change or 'r'\n" +
            "  cycles    cooking cycles done / skipped (nothing to cook) / aborted (timed out)\n" +
            "  errors    connect failures / dropped connections / protocol errors");
    }

    private static string Take(string[] args, ref int i, LoadTestOptions options)
    {
        if (i + 1 >= args.Length)
        {
            options.Error = $"Missing value for {args[i]}";
            return string.Empty;
        }

        return args[++i];
    }

    private static int TakeInt(string[] args, ref int i, LoadTestOptions options)
    {
        string arg = args[i];
        string value = Take(args, ref i, options);

        if (!int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int result))
        {
            options.Error = $"Invalid number for {arg}: {value}";
        }

        return result;
    }

    private static float TakeFloat(string[] args, ref int i, LoadTestOptions options)
    {
        string arg = args[i];
        string value = Take(args, ref i, options);

        if (!float.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out float result))
        {
            options.Error = $"Invalid number for {arg}: {value}";
        }

        return result;
    }

    // "40,60x8,70" 형식: 쉼표로 구분, `idX개수`로 반복
    private static int[] ParseTools(string spec, LoadTestOptions options)
    {
        List<int> tools = new();

        foreach (string part in spec.Split(',', StringSplitOptions.RemoveEmptyEntries))
        {
            string[] pieces = part.ToLowerInvariant().Split('x');
            int count = 1;

            if (pieces.Length > 1 && (!int.TryParse(pieces[1], out count) || count < 1 || count > 64))
            {
                options.Error = $"Invalid tool count in --tools: {part}";
                return DefaultRegisterTools;
            }

            if (!int.TryParse(pieces[0], out int toolId) || toolId <= 0)
            {
                options.Error = $"Invalid tool id in --tools: {part}";
                return DefaultRegisterTools;
            }

            for (int i = 0; i < count; i++)
            {
                tools.Add(toolId);
            }
        }

        return tools.Count > 0 ? tools.ToArray() : Array.Empty<int>();
    }

    // "3-10" 또는 "5" 형식의 로비 대기 시간 범위
    private static void ParseLobby(string spec, LoadTestOptions options)
    {
        string[] pieces = spec.Split('-');

        if (!float.TryParse(pieces[0], NumberStyles.Float, CultureInfo.InvariantCulture, out float min))
        {
            options.Error = $"Invalid --lobby value: {spec}";
            return;
        }

        float max = min;

        if (pieces.Length > 1 && !float.TryParse(pieces[1], NumberStyles.Float, CultureInfo.InvariantCulture, out max))
        {
            options.Error = $"Invalid --lobby value: {spec}";
            return;
        }

        options.LobbyMinSeconds = Math.Max(0f, min);
        options.LobbyMaxSeconds = Math.Max(0f, max);
    }
}
