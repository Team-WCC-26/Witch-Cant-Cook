using System.Collections.Concurrent;
using System.Reflection;
using Protocol;
using SuperSocket.Server.Abstractions.Session;

namespace Server;

public static class PacketDispatcher
{
    // 핸들러 시그니처가 (Session, PacketPackageInfo)로 고정이므로 등록 시점에 델리게이트로 변환해 캐시한다.
    // 기존에는 패킷마다 MethodInfo.Invoke를 호출해 인자 배열 할당과 리플렉션 비용이 발생했다.
    private static readonly ConcurrentDictionary<PacketId, Action<Session, PacketPackageInfo>> _handlers = new();

    public static void RegisterAll()
    {
        var types = Assembly.GetExecutingAssembly().GetTypes();

        foreach (var type in types)
        {
            if (!typeof(PacketHandlerBase).IsAssignableFrom(type)) continue;

            foreach (var method in type.GetMethods(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic))
            {
                var attr = method.GetCustomAttribute<PacketHandlerAttribute>();

                if (attr == null) continue;

                var parameters = method.GetParameters();

                if (parameters.Length != 2)
                {
                    throw new Exception($"Invalid handler signature: {method.Name}");
                }

                // 델리게이트 변환은 첫 인자가 Session일 때만 성립한다 (시그니처 위반은 기동 시점에 실패)
                if (parameters[0].ParameterType != typeof(Session))
                {
                    throw new Exception($"Invalid handler session parameter: {method.Name}");
                }

                Action<Session, PacketPackageInfo> handler = method.CreateDelegate<Action<Session, PacketPackageInfo>>();

                _handlers[attr.PacketId] = handler;
            }
        }
    }

    public static void Dispatch(IAppSession session, PacketId id, PacketPackageInfo package)
    {
        if (((ushort)id & 1) > 0) // 클라 패킷이 아닐 경우
        {
            Console.WriteLine($"Wrong Packet Id: {id}");
            return;
        }

        if (session is not Session gameSession)
        {
            Console.WriteLine($"Unsupported session type: {session.GetType().Name}");
            return;
        }

        // 모든 수신 경로(직접/지연 시뮬 포함)의 단일 진입점에서 수신 시각을 갱신한다 (하트비트 타임아웃 판정용)
        gameSession.LastReceivedAtMs = Environment.TickCount64;

        // 세션 협상/연결 상태 게이팅: 허용되지 않은 패킷은 폐기한다
        if (!gameSession.AllowDispatch(id)) return;

        if (_handlers.TryGetValue(id, out var handler))
        {
            // 핸들러 예외가 리시버 루프로 새어 나가지 않도록 잡고 세션을 닫는다 (재시도 없음)
            try
            {
                handler(gameSession, package);
            }
            catch (Exception ex)
            {
                ServerLog.Guarded($"[PacketDispatcher] handler exception: packet={id}, session={gameSession.SessionID}", ex);
                _ = SendObserver.CloseSessionAsync(gameSession);
            }
        }
        else
        {
            Console.WriteLine($"Unhandled packet: {id}");
        }
    }
}
