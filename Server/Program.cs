#if NET9_0_OR_GREATER

namespace Server;

/// <summary>
/// Standalone 개발/스모크 실행용 진입점.
/// 실제 게임 서비스(Unity 6 리슨 서버)는 netstandard2.1 라이브러리로서 ServerHost를 직접 구동한다.
/// </summary>
class Program
{
    static async Task Main(string[] args)
    {
        // 미관찰 Task 예외/최상위 예외를 로그로 남긴다 (로그 실패가 프로세스를 죽이지 않도록 가드)
        TaskScheduler.UnobservedTaskException += static (_, e) =>
        {
            e.SetObserved();
            ServerLog.Guarded("[UnobservedTaskException]", e.Exception);
        };

        AppDomain.CurrentDomain.UnhandledException += static (_, e) =>
        {
            ServerLog.Guarded("[UnhandledException]", e.ExceptionObject);
        };

        // 콜드 스타트에서 스레드풀 기아를 방지하기 위해 최소 스레드를 미리 확보한다
        ThreadPool.GetMinThreads(out int minWorker, out int minIo);

        int targetMinWorker = Math.Max(minWorker, 64);
        int targetMinIo = Math.Max(minIo, 64);

        ThreadPool.SetMinThreads(targetMinWorker, targetMinIo);

        Console.WriteLine($"[Startup] processors={Environment.ProcessorCount}, threadPool min={targetMinWorker}/{targetMinIo}");

        ServerHostOptions options = ParseOptions(args);

        using ServerHost host = new();
        using ManualResetEventSlim exitEvent = new(false);

        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            exitEvent.Set();
        };

        await host.StartAsync(options);

        Console.WriteLine(
            $"[Startup] Single-Room P2P ServerHost running (maxPlayers={host.ActiveConfig.MaxPlayers}, room={host.HostRoom?.Id ?? "none"}). Press Ctrl+C to stop.");

        exitEvent.Wait();

        host.Stop(TransportCloseReason.HostShutdown, "Standalone host shutdown");
    }

    private static ServerHostOptions ParseOptions(string[] args)
    {
        P2PServerConfig config = new();

        // 1단계: --config가 있으면 JSON 설정 파일을 먼저 로드한다 (이후 CLI 인자가 우선 덮어쓴다)
        for (int i = 0; i < args.Length; i++)
        {
            if (args[i] == "--config" && i + 1 < args.Length)
            {
                config = P2PServerConfig.LoadFromFile(args[++i]);
                break;
            }
        }

        // 2단계: CLI 오버라이드 적용
        for (int i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--config":
                    i++;
                    break;

                case "--max-players":
                    if (i + 1 < args.Length && int.TryParse(args[++i], out int maxPlayers))
                    {
                        config.MaxPlayers = maxPlayers;
                    }

                    break;

                case "--skip-db":
                    config.SkipDataBaseInit = true;
                    break;

                case "--data-dir":
                    if (i + 1 < args.Length)
                    {
                        config.DataDirectory = args[++i];
                    }

                    break;
            }
        }

        config.Validate();

        return new ServerHostOptions
        {
            Config = config,
        };
    }
}

#endif
