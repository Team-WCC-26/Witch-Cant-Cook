using System;
using UnityEngine;
using Wcc.P2P;

namespace Server
{
    /// <summary>
    /// 연결 끊김/재접속 테스트 도구. UI가 없으며 사용자가 버튼 OnClick에 메서드를 직접 연결한다.
    /// SteamClientTransport 및 LocalTcpClientTransport 모두 IClientTransport.SimulateDrop으로 동일하게 테스트한다.
    /// </summary>
    public class DisconnectTestTools : MonoBehaviour
    {
        /// <summary>
        /// 정상 종료(FIN / Steam graceful close) 시뮬레이션.
        /// 원격 피어에서는 SessionReconnector가 자동 재접속을 시도한다.
        /// </summary>
        public void ForceGracefulClose()
        {
            ServerManager manager = ServerManager.Instance;
            if (manager == null) return;

            IClientTransport transport = manager.ActiveTransport;
            if (transport == null) return;

            if (transport.IsLocalLoopback)
            {
                Debug.LogWarning("[DisconnectTest] 호스트 로컬 루프백 연결은 원격 재접속 테스트 대상이 아닙니다 (게스트 클라이언트에서 실행하세요).");
                return;
            }

            transport.SimulateDrop(abrupt: false);
            Debug.Log("[DisconnectTest] 정상 종료 시뮬레이션 요청 - SessionReconnector가 자동 재접속을 시도합니다");
        }

        /// <summary>
        /// 강제 단절(TCP RST / Steam abrupt drop) 시뮬레이션.
        /// </summary>
        public void ForceAbruptDrop()
        {
            ServerManager manager = ServerManager.Instance;
            if (manager == null) return;

            IClientTransport transport = manager.ActiveTransport;
            if (transport == null) return;

            if (transport.IsLocalLoopback)
            {
                Debug.LogWarning("[DisconnectTest] 호스트 로컬 루프백 연결은 원격 재접속 테스트 대상이 아닙니다 (게스트 클라이언트에서 실행하세요).");
                return;
            }

            transport.SimulateDrop(abrupt: true);
            Debug.Log("[DisconnectTest] 강제 단절 시뮬레이션 요청 - SessionReconnector가 자동 재접속을 시도합니다");
        }

        /// <summary>
        /// 전송을 실제로 끊지 않고 회복 플로우만 강제 진입시키는 빠른 테스트.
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

            if (manager.IsLocalLoopback)
            {
                Debug.LogWarning("[DisconnectTest] 호스트 로컬 루프백에서는 원격 재접속을 수행하지 않습니다.");
                return;
            }

            SessionReconnector reconnector = SessionReconnector.Current;

            if (reconnector == null)
            {
                Debug.LogWarning("[DisconnectTest] SessionReconnector.Current 없음 - ServerManager.Initialize 이후에 호출하세요");
                return;
            }

            reconnector.DebugTriggerConnectionLost();
            Debug.Log("[DisconnectTest] 회복 플로우 강제 진입 요청 (실제 전송 유지)");
        }

        /// <summary>
        /// 서버 하트비트 타임아웃 테스트용 keepalive 일시정지.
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
                if (remainingMs < 0) remainingMs = 0;
                ticketText = $"yes({remainingMs / 1000}s)";
            }

            bool recovering = reconnector != null && reconnector.IsRecovering;
            bool keepAlivePaused = reconnector != null && reconnector.KeepAlivePaused;

            return $"[DisconnectTest] mode={manager.TransportMode}, hosting={manager.IsHosting}, loopback={manager.IsLocalLoopback}, " +
                   $"reconnect={manager.UseReconnectSequence}, ticket={ticketText}, " +
                   $"recovering={recovering}, connected={manager.IsConnected}, keepAlivePaused={keepAlivePaused}";
        }
    }
}
