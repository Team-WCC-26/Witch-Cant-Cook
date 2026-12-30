using System;
using UnityEngine;
#if !DISABLESTEAMWORKS
using Steamworks;
#endif

namespace Wcc.P2P
{
    /// <summary>
    /// Steamworks.NET 초기화, 매 프레임 콜백 펌프(SteamAPI.RunCallbacks),
    /// 종료 시 순서 보장(클라이언트/호스트 정리 -> SteamAPI.Shutdown)을 담당하는 DontDestroyOnLoad 싱글톤.
    /// </summary>
    public sealed class SteamBootstrap : MonoBehaviour
    {
        public static SteamBootstrap Instance { get; private set; }
        public static bool IsInitialized { get; private set; }

        public static ulong LocalSteamId
        {
            get
            {
#if !DISABLESTEAMWORKS
                if (IsInitialized)
                {
                    return SteamUser.GetSteamID().m_SteamID;
                }
#endif
                return 0;
            }
        }

        public static string PersonaName
        {
            get
            {
#if !DISABLESTEAMWORKS
                if (IsInitialized)
                {
                    return SteamFriends.GetPersonaName();
                }
#endif
                return "LocalPlayer";
            }
        }

        /// <summary>
        /// SteamAPI.Shutdown() 직전에 호출된다. ServerManager/호스트/로비 정리를 먼저 수행하는 데 사용한다.
        /// </summary>
        public static event Action OnBeforeSteamShutdown;

        private bool _shutdownCalled;

        public static bool EnsureInitialized()
        {
            if (IsInitialized) return true;

            if (Instance == null)
            {
                SteamBootstrap existing = FindFirstObjectByType<SteamBootstrap>();

                if (existing != null)
                {
                    Instance = existing;
                }
                else
                {
                    GameObject go = new(nameof(SteamBootstrap));
                    Instance = go.AddComponent<SteamBootstrap>();
                }
            }

            return Instance.TryInitializeSteam();
        }

        private void Awake()
        {
            if (Instance != null && Instance != this)
            {
                Destroy(gameObject);
                return;
            }

            Instance = this;
            DontDestroyOnLoad(gameObject);
        }

        public bool TryInitializeSteam()
        {
            if (IsInitialized) return true;

#if !DISABLESTEAMWORKS
            try
            {
                if (!Packsize.Test())
                {
                    Debug.LogError("[SteamBootstrap] Steamworks.NET Packsize 검증 실패 (플랫폼 빌드 불일치).");
                    return false;
                }

                if (!DllCheck.Test())
                {
                    Debug.LogError("[SteamBootstrap] steam_api DLL 로드 검증 실패.");
                    return false;
                }

                if (!SteamAPI.Init())
                {
                    Debug.LogWarning(
                        "[SteamBootstrap] SteamAPI.Init() 실패. Steam 클라이언트가 실행 중인지, " +
                        "프로젝트/빌드 루트에 steam_appid.txt(480)가 있는지 확인하세요. " +
                        "(로컬 1PC 다중 테스트는 ServerManager의 TransportMode를 LocalDevTcp로 전환하면 Steam 없이 실행 가능합니다.)");
                    return false;
                }

                // Steam Datagram Relay(SDR) 네트워크 접근 사전 초기화
                SteamNetworkingUtils.InitRelayNetworkAccess();

                IsInitialized = true;
                _shutdownCalled = false;

                Debug.Log($"[SteamBootstrap] Steam 초기화 완료 (SteamID={LocalSteamId}, Name={PersonaName})");
                return true;
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"[SteamBootstrap] Steam 초기화 예외 (Steam 미실행 또는 DLL 누락): {ex.Message}");
                IsInitialized = false;
                return false;
            }
#else
            Debug.LogWarning("[SteamBootstrap] DISABLESTEAMWORKS가 정의되어 Steam 초기화가 비활성화되어 있습니다.");
            return false;
#endif
        }

        private void Update()
        {
#if !DISABLESTEAMWORKS
            if (IsInitialized)
            {
                SteamAPI.RunCallbacks();
            }
#endif
        }

        private void OnApplicationQuit()
        {
            ShutdownOrdered();
        }

        private void OnDestroy()
        {
            if (Instance == this)
            {
                ShutdownOrdered();
                Instance = null;
            }
        }

        private void ShutdownOrdered()
        {
            if (_shutdownCalled) return;
            _shutdownCalled = true;

            // 1) 클라이언트 전송 / 로컬 ServerHost / Steam 로비를 먼저 정리한다
            try
            {
                OnBeforeSteamShutdown?.Invoke();
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"[SteamBootstrap] 종료 전 정리 콜백 예외: {ex.Message}");
            }

            // 2) 마지막에 SteamAPI.Shutdown() 호출
            if (!IsInitialized) return;

            IsInitialized = false;

#if !DISABLESTEAMWORKS
            try
            {
                SteamAPI.Shutdown();
                Debug.Log("[SteamBootstrap] SteamAPI.Shutdown() 완료.");
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"[SteamBootstrap] SteamAPI.Shutdown() 예외: {ex.Message}");
            }
#endif
        }
    }
}
