namespace Server;

// 예외 ToString()이 실패하는 경우(COMException)에도 로그 출력이 프로세스를 죽이지 않게 보호한다
public static class ServerLog
{
    public static void Guarded(string tag, object? detail)
    {
        try
        {
            Console.WriteLine($"{tag} {detail}");
        }
        catch (Exception)
        {
            // 로그 출력 실패는 무시
        }
    }
}
