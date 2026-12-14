using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using System.Collections.Concurrent;
using SuperSocket.Server.Abstractions.Session;
using SuperSocket.Server.Host;
using SuperSocket.Server.Abstractions;
using SuperSocket.Server.Abstractions.Connections;
using Protocol;

namespace Server;

class Program
{
    // 모든 접속 세션 저장
    static ConcurrentDictionary<string, IAppSession> sessions = new();

    static async Task Main(string[] args)
    {
        // 미관찰 Task 예외/최상위 예외를 로그로 남긴다 (로그 실패가 프로세스를 죽이지 않도록 가드)
        TaskScheduler.UnobservedTaskException += static (_, e) =>
        {
            e.SetObserved();
            LogGuarded("[UnobservedTaskException]", e.Exception);
        };

        AppDomain.CurrentDomain.UnhandledException += static (_, e) =>
        {
            LogGuarded("[UnhandledException]", e.ExceptionObject);
        };

        // 콜드 스타트에서 수용/수신 경로가 스레드풀 기아에 걸리지 않도록 최소 스레드를 미리 확보한다
        ThreadPool.GetMinThreads(out int minWorker, out int minIo);

        int targetMinWorker = Math.Max(minWorker, 64);
        int targetMinIo = Math.Max(minIo, 64);

        ThreadPool.SetMinThreads(targetMinWorker, targetMinIo);

        Console.WriteLine($"[Startup] processors={Environment.ProcessorCount}, threadPool min={targetMinWorker}/{targetMinIo}");

        ServerMetrics.Start();

        PacketDispatcher.RegisterAll();

        await ServerContext.Instance.DataBase.Init();

        // 세션 레지스트리 시작 (하트비트 감시 / 재접속 유예 / 스냅샷 ACK 타임아웃 타이머)
        ServerContext.Instance.SessionRegistry.Start();

        var host = SuperSocketHostBuilder
            .Create<PacketPackageInfo, PacketPipelineFilter>()

            .UseSession<Session>()
            .UseSessionHandler(
                onConnected: (session) =>
                {
                    sessions[session.SessionID] = session;
                    Console.WriteLine($"Client connected: {session.SessionID}");
                    return ValueTask.CompletedTask;
                },
                onClosed: (session, reason) =>
                {
                    sessions.TryRemove(session.SessionID, out _);
                    Console.WriteLine($"Client disconnected: {session.SessionID}, reason: {reason.Reason}");
                    return ValueTask.CompletedTask;
                })

            .UsePackageDecoder<PacketPackageDecoder>()
            .UsePackageHandler(async (session, package) =>
            {
                // 지연 설정 세션은 큐잉, 미설정 세션은 내부에서 기존 Dispatch 직행
                await LatencySimulator.ReceiveAsync(session, package);
            })

            .ConfigureServices((context, services) =>
            {
                // SuperSocket은 패킷/세션 이벤트를 ILogger로 남긴다.
                // 기본 수준에서는 패킷 처리 로그가 대량으로 쌓여 할당과 콘솔 I/O가 커지므로 Warning으로 올린다.
                services.AddLogging(logging => logging.SetMinimumLevel(LogLevel.Warning));

                // 연결별 출력 파이프 세그먼트를 1KB로 줄인 커스텀 커넥션 팩토리를 사용한다
                services.AddSingleton<IConnectionFactoryBuilder, SmallOutputPipeConnectionFactoryBuilder>();
            })

            .ConfigureSuperSocket(options =>
            {
                options.Name = "ChatServer";
                options.Listeners = new List<ListenOptions>
                {
                new ListenOptions
                {
                    Ip = "Any",
                    Port = 4040,
                    BackLog = 10000,

                    // 50ms 틱마다 작은 프레임을 보내므로 Nagle 지연(최대 200ms)을 끈다.
                    // 전송이 밀리면 배치 버퍼가 해제되지 않아 힙이 증가하고 GC가 폭주한다.
                    NoDelay = true,
                }
                };
            })
            //.UseUdp()
            .Build();

        try
        {
            await host.RunAsync();
        }
        finally
        {
            ServerMetrics.Stop();
            ServerContext.Instance.SessionRegistry.Stop();
        }
    }

    // 콘솔 출력 자체가 예외를 던져도 예외 처리기에서 다시 터지지 않도록 감싼다
    private static void LogGuarded(string tag, object? detail)
    {
        ServerLog.Guarded(tag, detail);
    }
}
