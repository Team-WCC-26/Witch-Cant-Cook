using System;
using System.Net.Sockets;
using UnityEngine;

namespace Server
{
    /// <summary>
    /// 연결 끊김/재접속 테스트 도구. UI가 없으며 사용자가 버튼 OnClick에 정적 메서드를 직접 연결한다.
    /// 실제 게임 로직/회복 플로우는 변경하지 않고, 기존 ServerManager/SessionReconnector의 공개 경로만 호출한다.
    /// 전제조건: 서버 SessionRegistry.EnableReconnect/EnableHeartbeat = true,
    /// 클라 ServerManager.UseReconnectSequence = true (GetDebugState로 확인 가능).
    /// </summary>
    public class DisconnectTestTools : MonoBehaviour
    {
        /// <summary>
        /// 정상 TCP 종료(FIN) 시뮬레이션 - 현재 TcpClient(와 스트림)를 닫는다.
        /// 서버는 RemoteClosing으로 인식해 유예를 시작하고, 클라는 FIN 감지를 통해 SessionReconnector 회복 플로우로
        /// 자동 진입한다(재접속 요청 → 스냅샷 적용 → ACK). 이 호출 자체는 끊기만 수행한다.
        /// </summary>
        public void ForceGracefulClose()
        {
            ServerManager manager = ServerManager.Instance;
            if (manager == null) return;

            TcpClient client = manager.ActiveClient;
            if (client == null) return;

            try
            {
                // 스트림을 먼저 닫아 수신 루프가 종료(FIN/예외)를 감지하게 한다 (TcpClient.Close도 스트림을 닫는다)
                client.GetStream()?.Close();
            }
            catch (Exception)
            {
                // 이미 끊긴 소켓 - 무시
            }

            try
            {
                client.Close();
            }
            catch (Exception)
            {
                // 이미 끊긴 소켓 - 무시
            }

            Debug.Log("[DisconnectTest] 정상 종료(FIN) 요청 - SessionReconnector가 자동 재접속을 시도합니다");
        }

        /// <summary>
        /// 강제 단절(RST) 시뮬레이션 - SO_LINGER(0)을 설정한 뒤 소켓을 닫아 커널 버퍼를 버리고 RST를 보낸다.
        /// 인터넷 단절/프로세스 크래시에 가까운 하드 드롭 테스트이며, 서버는 비정상 종료로 인식한다.
        /// </summary>
        public void ForceAbruptDrop()
        {
            ServerManager manager = ServerManager.Instance;
            if (manager == null) return;

            TcpClient client = manager.ActiveClient;
            if (client == null) return;

            try
            {
                // SO_LINGER(enable=true, seconds=0): Close 시 남은 데이터를 보내지 않고 즉시 RST를 전송한다
                client.Client.LingerState = new LingerOption(true, 0);
            }
            catch (Exception)
            {
                // 이미 끊긴 소켓 - 무시
            }

            try
            {
                // 스트림을 먼저 닫으면 FIN이 나갈 수 있으므로 여기서는 클라이언트를 바로 닫는다
                client.Close();
            }
            catch (Exception)
            {
                // 이미 끊긴 소켓 - 무시
            }

            Debug.Log("[DisconnectTest] 강제 단절(RST) 요청 - SessionReconnector가 자동 재접속을 시도합니다");
        }

        /// <summary>
        /// 소켓을 실제로 끊지 않고 회복 플로우만 강제 진입시키는 빠른 테스트.
        /// SessionReconnector.NotifyConnectionLost의 토글/세대/멱등 가드를 그대로 통과하므로,
        /// 진행 중에 반복 호출해도 1회만 수용된다. 실제 네트워크 이슈 없이
        /// Teardown → 새 소켓 → C_ReconnectRequest → 스냅샷 적용 → ACK 전체 사이클을 검증할 수 있다.
        /// </summary>
        public void TriggerRecoveryWithoutDrop()
        {
            ServerManager manager = ServerManager.Instance;

            if (manager == null) return;

            if (!manager.UseReconnectSequence)
            {
                Debug.LogWarning("[DisconnectTest] UseReconnectSequence=false - 회복 플로우를 시작할 수 없습니다");
                return;
            }

            SessionReconnector reconnector = SessionReconnector.Current;

            if (reconnector == null)
            {
                Debug.LogWarning("[DisconnectTest] SessionReconnector.Current 없음 - ServerManager.Initialize 이후에 호출하세요");
                return;
            }

            reconnector.DebugTriggerConnectionLost();

            Debug.Log("[DisconnectTest] 회복 플로우 강제 진입 요청 (실제 소켓 유지)");
        }

        /// <summary>
        /// 서버 하트비트 타임아웃 테스트용 keepalive 일시정지.
        /// true면 RunKeepAliveLoopAsync가 C_Ping 전송을 건너뛰고(루프/딜레이는 유지),
        /// HandleHeartbeat의 서버 프로브 에코도 보내지 않는다(테스트용 완전 무전송).
        /// false로 되돌리면 다음 주기부터 재개된다. 클라발 트래픽이 멈추면 EnableHeartbeat=true인 서버가
        /// 설정된 타임아웃(기본 45초) 후 연결을 종료(FIN)하고, 클라의 자동 재접속 흐름을 검증할 수 있다.
        /// 워치독은 수신 기반이라 이 플래그와 무관하다 - 서버가 실제로 끊어 FIN이 도착해야 회복이 시작된다.
        /// 플레이어 이동 패킷 등 다른 게임플레이 트래픽은 이 플래그와 무관하게 계속 전송될 수 있으므로,
        /// 45초 타임아웃 테스트는 해당 트래픽이 없는 상태에서 사용한다.
        /// </summary>
        public void SetKeepAlivePaused(bool paused)
        {
            SessionReconnector reconnector = SessionReconnector.Current;
            if (reconnector == null)
            {
                Debug.LogWarning("[DisconnectTest] SessionReconnector.Current 없음 - ServerManager.Initialize 이후에 호출하세요");
                return;
            }

            reconnector.KeepAlivePaused = paused;

            Debug.Log($"[DisconnectTest] keepalive {(paused ? "일시정지" : "재개")}");
        }

        /// <summary>
        /// 버튼 라벨/디버그 표시용 한 줄 상태 문자열.
        /// 재접속 토글, 티켓 보유/대략 남은 만료 시간, 회복 진행 여부, 소켓 연결 상태, keepalive 일시정지 여부를 담는다.
        /// </summary>
        public string GetDebugState()
        {
            ServerManager manager = ServerManager.Instance;

            if (manager == null) return "[DisconnectTest] ServerManager 없음";

            SessionReconnector reconnector = SessionReconnector.Current;

            string ticketText = "no";

            if (reconnector != null && reconnector.HasTicket)
            {
                long remainingMs = reconnector.TokenExpiresAtMs - DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

                if (remainingMs < 0)
                {
                    remainingMs = 0;
                }

                ticketText = $"yes({remainingMs / 1000}s)";
            }

            bool recovering = reconnector != null && reconnector.IsRecovering;
            bool keepAlivePaused = reconnector != null && reconnector.KeepAlivePaused;

            return $"[DisconnectTest] reconnect={manager.UseReconnectSequence}, ticket={ticketText}, " +
                   $"recovering={recovering}, connected={manager.IsConnected}, keepAlivePaused={keepAlivePaused}";
        }
    }
}
