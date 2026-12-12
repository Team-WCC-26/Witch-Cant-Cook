using SuperSocket.Connection;
using SuperSocket.Server.Abstractions;
using SuperSocket.Server.Abstractions.Session;

namespace Server;

/// <summary>
/// fire-and-forget 전송의 결과 관찰과 조용한 세션 종료를 공통 처리한다.
/// 전송 실패를 unobserved 예외로 남기지 않고, 세션을 닫아 해당 연결의 자원을 회수한다.
/// </summary>
public static class SendObserver
{
    // 완료된 전송은 동기적으로 결과를 확정하고, 미완료 전송만 비동기 관찰한다
    public static void Observe(ValueTask sendTask, IAppSession? session)
    {
        if (sendTask.IsCompletedSuccessfully)
        {
            sendTask.GetAwaiter().GetResult();
            return;
        }

        _ = ObserveCoreAsync(sendTask, session);
    }

    // 전송 실패 기록 + 세션 종료 요청 (세션 미바인딩 상태에서도 안전하다)
    public static void ReportFailure(Exception exception, IAppSession? session)
    {
        try
        {
            Console.WriteLine($"[SendObserver] send failed: session={session?.SessionID}\n{exception}");
        }
        catch (Exception)
        {
            // 로그 출력 실패는 무시
        }

        _ = CloseSessionAsync(session);
    }

    // 세션 종료 요청 (이미 닫힌 세션/종료 실패는 무시)
    public static async ValueTask CloseSessionAsync(IAppSession? session)
    {
        if (session == null) return;

        try
        {
            if (session.State != SessionState.Closed)
            {
                await session.CloseAsync(CloseReason.LocalClosing).ConfigureAwait(false);
            }
        }
        catch (Exception)
        {
            // 종료 요청 실패는 무시
        }
    }

    private static async Task ObserveCoreAsync(ValueTask sendTask, IAppSession? session)
    {
        try
        {
            await sendTask.ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            ReportFailure(ex, session);
        }
    }
}
