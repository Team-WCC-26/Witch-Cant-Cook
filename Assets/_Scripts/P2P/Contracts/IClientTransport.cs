using System;
using System.Threading;
using System.Threading.Tasks;

namespace Wcc.P2P
{
    /// <summary>
    /// 클라이언트 및 셀프 호스팅 서버의 전송 계층 모드.
    /// SteamP2P: Steam SDR + Steam Lobby 기반 실제 P2P 멀티플레이.
    /// LocalDevTcp: 1PC 다중 클라이언트 개발 테스트용 로컬 TCP(127.0.0.1:4040).
    /// </summary>
    public enum NetworkTransportMode
    {
        SteamP2P = 0,
        LocalDevTcp = 1,
    }

    /// <summary>
    /// 클라이언트 전송 계층 공통 종료 사유 코드.
    /// 1001/1002는 Server.TransportCloseReason 및 Steam SDR 앱 종료 사유 범위와 일치한다.
    /// </summary>
    public static class ClientCloseReasons
    {
        public const int Normal = 0;
        public const int LocalClosing = 1;
        public const int RemoteClosed = 2;
        public const int Timeout = 3;
        public const int SendError = 4;
        public const int ProtocolError = 5;
        public const int HostShutdown = 1001;
        public const int ServerFull = 1002;

        public static bool IsTerminalHostReason(int reason)
        {
            return reason == HostShutdown || reason == ServerFull;
        }
    }

    /// <summary>
    /// Unity 클라이언트 내부 ServerHost 기동 설정.
    /// </summary>
    public sealed class P2PHostLaunchConfig
    {
        public NetworkTransportMode Mode { get; set; } = NetworkTransportMode.SteamP2P;
        public int MaxPlayers { get; set; } = 2;
        public int? DoorRequiredPlayers { get; set; }
        public string RoomId { get; set; }
        public string RoomName { get; set; } = "Host Room";
        public string RoomPassword { get; set; } = string.Empty;
        public bool IsPublic { get; set; } = true;
        public ulong HostSteamId { get; set; }
        public int VirtualPort { get; set; } = 0;
        public int LocalTcpPort { get; set; } = 4040;
        public string LocalTcpBindAddress { get; set; } = "127.0.0.1";
        public string DataDirectory { get; set; }
        public bool AutoCreateRoomOnStart { get; set; } = true;
    }

    /// <summary>
    /// 클라이언트 측 프레임 기반 전송 추상화 (Loopback / Steam SDR P2P / LocalDevTcp 공용).
    /// 모든 이벤트(OnMessageReceived, OnDisconnected)는 Unity 메인 스레드 Poll()에서 발행된다.
    /// </summary>
    public interface IClientTransport : IDisposable
    {
        bool IsConnected { get; }
        bool IsLocalLoopback { get; }
        int LastCloseReason { get; }

        event Action<ReadOnlyMemory<byte>> OnMessageReceived;
        event Action<int, string> OnDisconnected;

        Task ConnectAsync(CancellationToken ct = default);
        void Poll();
        Task SendAsync(ReadOnlyMemory<byte> payload, CancellationToken ct = default);
        bool TrySendSync(ReadOnlyMemory<byte> payload, bool flush = false);
        void Close(int reason = ClientCloseReasons.Normal, string debug = null, bool linger = false);
        void SimulateDrop(bool abrupt);
    }

    /// <summary>
    /// 임베드 ServerHost 수명주기 제어 인터페이스.
    /// Assembly-CSharp는 이 계약만 참조해 Server.dll과의 네임스페이스/심볼 충돌을 완전히 격리한다.
    /// </summary>
    public interface ILocalServerHostController : IDisposable
    {
        bool IsHosting { get; }
        string HostRoomId { get; }
        int ActiveLocalTcpPort { get; }

        Task<IClientTransport> StartHostAsync(P2PHostLaunchConfig config, CancellationToken ct = default);
        void StopHost(int closeReason = ClientCloseReasons.HostShutdown, string debug = "Host shutting down");
    }

    /// <summary>
    /// Wcc.LocalServerHost 어셈블리가 등록하는 호스트 컨트롤러 팩토리 브리지.
    /// </summary>
    public static class LocalServerHostRegistry
    {
        private static Func<ILocalServerHostController> _factory;
        private static Func<string, bool, CancellationToken, Task> _preloadDataBaseHandler;
        private static Func<string, CancellationToken, Task> _exportServerDataHandler;

        public static bool IsRegistered => _factory != null;

        public static void Register(Func<ILocalServerHostController> factory)
        {
            _factory = factory ?? throw new ArgumentNullException(nameof(factory));
        }

        public static void RegisterDataBaseHandlers(
            Func<string, bool, CancellationToken, Task> preloadHandler,
            Func<string, CancellationToken, Task> exportHandler)
        {
            _preloadDataBaseHandler = preloadHandler ?? throw new ArgumentNullException(nameof(preloadHandler));
            _exportServerDataHandler = exportHandler ?? throw new ArgumentNullException(nameof(exportHandler));
        }

        public static ILocalServerHostController Create()
        {
            if (_factory == null)
            {
                throw new InvalidOperationException(
                    "ILocalServerHostController 팩토리가 등록되지 않았습니다. Wcc.LocalServerHost 어셈블리가 로드되었는지 확인하세요.");
            }

            return _factory();
        }

        public static Task PreloadServerDataAsync(
            string dataDirectory = null,
            bool forceReload = false,
            CancellationToken ct = default)
        {
            if (_preloadDataBaseHandler == null)
            {
                throw new InvalidOperationException(
                    "서버 DB 프리로드 핸들러가 등록되지 않았습니다. Wcc.LocalServerHost 어셈블리가 로드되었는지 확인하세요.");
            }

            return _preloadDataBaseHandler(dataDirectory, forceReload, ct);
        }

        public static Task ExportServerDataJsonAsync(
            string outputDirectory,
            CancellationToken ct = default)
        {
            if (_exportServerDataHandler == null)
            {
                throw new InvalidOperationException(
                    "서버 DB JSON 저장 핸들러가 등록되지 않았습니다. Wcc.LocalServerHost 어셈블리가 로드되었는지 확인하세요.");
            }

            return _exportServerDataHandler(outputDirectory, ct);
        }
    }
}
