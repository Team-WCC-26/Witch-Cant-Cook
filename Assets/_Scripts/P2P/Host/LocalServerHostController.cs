using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Server;
using UnityEngine;

namespace Wcc.P2P.Host
{
    /// <summary>
    /// Unity 클라이언트 내부에서 Server.ServerHost를 기동/종료하는 셀프 호스팅 컨트롤러.
    /// <para/> SteamP2P 모드에서는 Unity 메인 스레드에서 SteamSocketsApiAdapter를 생성해 주입하고,
    /// LocalDevTcp 모드에서는 Steam 없이 127.0.0.1 TCP 서버를 구동한다.
    /// 시작 진행 중 PlayMode 종료나 StopHost()가 호출되더라도 스레드/포트가 누수되지 않도록
    /// 사전 등록 + 세대(generation) 기반 취소 및 즉시 롤백을 보장한다.
    /// </summary>
    public sealed class LocalServerHostController : ILocalServerHostController
    {
        private static readonly object ActiveLock = new();
        private static readonly HashSet<LocalServerHostController> ActiveControllers = new();
        private static bool _hooksRegistered;

        public bool IsHosting
        {
            get
            {
                ServerHost host = _host;
                return host != null && host.IsRunning;
            }
        }

        public string HostRoomId => _host?.HostRoom?.Id ?? string.Empty;
        public int ActiveLocalTcpPort => _host?.ActiveLocalTcpPort ?? 0;

        private readonly object _lock = new();
        private ServerHost _host;
        private IDisposable _steamAdapter;
        private CancellationTokenSource _startupCts;
        private int _startupGeneration;
        private bool _disposed;

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        private static void RegisterRuntimeFactory()
        {
            RegisterBridges();
            EnsureShutdownHooks();
        }

#if UNITY_EDITOR
        [UnityEditor.InitializeOnLoadMethod]
        private static void RegisterEditorHooks()
        {
            RegisterBridges();
            EnsureShutdownHooks();
        }
#endif

        private static void RegisterBridges()
        {
            LocalServerHostRegistry.Register(() => new LocalServerHostController());
            LocalServerHostRegistry.RegisterDataBaseHandlers(PreloadDataBaseBridgeAsync, ExportServerDataBridgeAsync);
        }

        private static async Task PreloadDataBaseBridgeAsync(string explicitDirectory, bool forceReload, CancellationToken ct)
        {
            // Application.streamingAssetsPath는 메인 스레드에서 먼저 해석한다
            string resolvedDir = ResolveDataDirectory(explicitDirectory);
            await Task.Run(() => ServerContext.PreloadDataBaseAsync(resolvedDir, forceReload, ct), ct);
        }

        private static async Task ExportServerDataBridgeAsync(string outputDirectory, CancellationToken ct)
        {
            string targetDir = string.IsNullOrWhiteSpace(outputDirectory)
                ? Path.Combine(Application.streamingAssetsPath, "ServerData")
                : outputDirectory;

            DataBase savedDb = await Task.Run(
                () => DataBase.FetchAndSaveToDirectoryAsync(targetDir, ct),
                ct);

            // 방금 검증·저장한 최신 DB를 즉시 메모리 캐시에도 반영한다
            ServerContext.CacheDataBase(savedDb);
        }

        private static void EnsureShutdownHooks()
        {
            lock (ActiveLock)
            {
                if (_hooksRegistered) return;
                _hooksRegistered = true;
            }

            AppDomain.CurrentDomain.ProcessExit += OnProcessExit;

#if UNITY_EDITOR
            UnityEditor.EditorApplication.playModeStateChanged += OnPlayModeStateChanged;
#endif
        }

        private static void OnProcessExit(object sender, EventArgs e)
        {
            StopAllActiveHosts("Process exit");
        }

#if UNITY_EDITOR
        private static void OnPlayModeStateChanged(UnityEditor.PlayModeStateChange state)
        {
            if (state == UnityEditor.PlayModeStateChange.ExitingPlayMode)
            {
                StopAllActiveHosts("Editor exiting play mode");
            }
        }
#endif

        private static void StopAllActiveHosts(string reason)
        {
            LocalServerHostController[] snapshot;

            lock (ActiveLock)
            {
                if (ActiveControllers.Count == 0) return;

                snapshot = new LocalServerHostController[ActiveControllers.Count];
                ActiveControllers.CopyTo(snapshot);
            }

            for (int i = 0; i < snapshot.Length; i++)
            {
                try
                {
                    snapshot[i].StopHost(ClientCloseReasons.HostShutdown, reason);
                }
                catch (Exception ex)
                {
                    Debug.LogWarning($"[LocalServerHost] 자동 정리 중 예외 무시: {ex.Message}");
                }
            }
        }

        public async Task<IClientTransport> StartHostAsync(P2PHostLaunchConfig config, CancellationToken ct = default)
        {
            if (config == null) throw new ArgumentNullException(nameof(config));

            // 기존 호스트/진행 중 시작을 먼저 정상 종료한다
            StopHost(ClientCloseReasons.HostShutdown, "Restarting host");

            CancellationTokenSource startupCts;
            int myGeneration;

            lock (_lock)
            {
                if (_disposed)
                {
                    throw new ObjectDisposedException(nameof(LocalServerHostController));
                }

                myGeneration = ++_startupGeneration;
                startupCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                _startupCts = startupCts;
            }

            // Task.Run 진입 전에 활성 컨트롤러 집합에 먼저 등록해, 기동 중 PlayMode 종료 시 즉시 취소되도록 보장한다
            lock (ActiveLock)
            {
                ActiveControllers.Add(this);
            }

            CancellationToken linkedCt = startupCts.Token;
            ServerHost host = new();
            IDisposable steamAdapter = null;

            try
            {
                linkedCt.ThrowIfCancellationRequested();

                string dataDirectory = ResolveDataDirectory(config.DataDirectory);

                P2PServerConfig serverConfig = new()
                {
                    MaxPlayers = config.MaxPlayers,
                    DoorRequiredPlayers = config.DoorRequiredPlayers,
                    RoomId = config.RoomId,
                    RoomName = string.IsNullOrWhiteSpace(config.RoomName) ? P2PServerConfig.DefaultRoomName : config.RoomName,
                    RoomPassword = config.RoomPassword ?? string.Empty,
                    IsPublic = config.IsPublic,
                    AutoCreateRoomOnStart = config.AutoCreateRoomOnStart,
                    VirtualPort = config.VirtualPort,
                    EnableLoopback = true,
                    HostPlatformId = config.HostSteamId,
                    DataDirectory = dataDirectory,
                    PreserveDataBaseOnRestart = true,
                };

                ServerHostOptions options = new()
                {
                    Config = serverConfig,
                };

                if (config.Mode == NetworkTransportMode.SteamP2P)
                {
#if WCC_STEAMWORKS && !DISABLESTEAMWORKS
                    // Callback<SteamNetConnectionStatusChangedCallback_t>는 반드시 Unity 메인 스레드에서 생성한다
                    linkedCt.ThrowIfCancellationRequested();
                    SteamSocketsApiAdapter adapter = new(evt => host.OnSteamConnectionStatusChanged(evt));
                    steamAdapter = adapter;
                    options.SteamSocketsApi = adapter;
#else
                    throw new InvalidOperationException(
                        "Steamworks.NET이 비활성화되어 SteamP2P 호스트를 시작할 수 없습니다. " +
                        "LocalDevTcp 모드로 전환하거나 Steamworks.NET 패키지를 활성화하세요.");
#endif
                }
                else
                {
                    options.EnableLocalTcp = true;
                    options.LocalTcpPort = config.LocalTcpPort;
                    options.LocalTcpBindAddress = string.IsNullOrWhiteSpace(config.LocalTcpBindAddress)
                        ? LocalTcpTransportServer.DefaultBindAddress
                        : config.LocalTcpBindAddress;
                }

                // DataBase 초기화(HTTP 또는 로컬 파일)와 서버 기동을 백그라운드 스레드에서 수행해 프레임 드랍을 막는다
                await Task.Run(() => host.StartAsync(options), linkedCt);

                LoopbackTransportClient loopbackClient = host.LoopbackClient
                    ?? throw new InvalidOperationException("ServerHost의 LoopbackClient 생성에 실패했습니다.");

                bool abortedDuringStartup = false;

                lock (_lock)
                {
                    if (_disposed || myGeneration != _startupGeneration || linkedCt.IsCancellationRequested)
                    {
                        abortedDuringStartup = true;
                    }
                    else
                    {
                        _host = host;
                        _steamAdapter = steamAdapter;

                        if (ReferenceEquals(_startupCts, startupCts))
                        {
                            _startupCts = null;
                        }
                    }
                }

                if (abortedDuringStartup)
                {
                    CleanupServerAndAdapter(host, steamAdapter, "Host startup aborted by StopHost/ExitingPlayMode");
                    throw new OperationCanceledException("호스트 시작 도중 종료가 요청되어 즉시 롤백했습니다.");
                }

                Debug.Log(
                    $"[LocalServerHost] 호스트 시작 완료 (mode={config.Mode}, maxPlayers={serverConfig.MaxPlayers}, " +
                    $"roomId={host.HostRoom?.Id ?? "none"}, tcpPort={host.ActiveLocalTcpPort})");

                return new LoopbackClientTransport(loopbackClient);
            }
            catch
            {
                bool shouldRemoveFromActive;

                lock (_lock)
                {
                    if (ReferenceEquals(_startupCts, startupCts))
                    {
                        _startupCts = null;
                    }

                    shouldRemoveFromActive = _host == null && _startupCts == null;
                }

                if (shouldRemoveFromActive)
                {
                    lock (ActiveLock)
                    {
                        ActiveControllers.Remove(this);
                    }
                }

                CleanupServerAndAdapter(host, steamAdapter, "Host startup failed or cancelled");
                throw;
            }
            finally
            {
                try
                {
                    startupCts.Dispose();
                }
                catch (ObjectDisposedException)
                {
                    // StopHost 경합으로 이미 Dispose됨
                }
            }
        }

        public void StopHost(int closeReason = ClientCloseReasons.HostShutdown, string debug = "Host shutting down")
        {
            ServerHost host;
            IDisposable steamAdapter;
            CancellationTokenSource startupCts;

            lock (_lock)
            {
                // 진행 중인 StartHostAsync의 세대를 무효화해 완료 직후 자동 롤백되도록 강제한다
                _startupGeneration++;

                startupCts = _startupCts;
                _startupCts = null;

                host = _host;
                _host = null;

                steamAdapter = _steamAdapter;
                _steamAdapter = null;
            }

            lock (ActiveLock)
            {
                ActiveControllers.Remove(this);
            }

            if (startupCts != null)
            {
                try
                {
                    startupCts.Cancel();
                }
                catch (ObjectDisposedException)
                {
                    // 이미 Dispose됨
                }
            }

            if (host != null)
            {
                try
                {
                    host.Stop(MapCloseReason(closeReason), debug);
                }
                catch (Exception ex)
                {
                    Debug.LogWarning($"[LocalServerHost] ServerHost.Stop 예외: {ex.Message}");
                }

                try
                {
                    host.Dispose();
                }
                catch (Exception ex)
                {
                    Debug.LogWarning($"[LocalServerHost] ServerHost.Dispose 예외: {ex.Message}");
                }
            }

            if (steamAdapter != null)
            {
                try
                {
                    steamAdapter.Dispose();
                }
                catch (Exception ex)
                {
                    Debug.LogWarning($"[LocalServerHost] SteamSocketsApiAdapter.Dispose 예외: {ex.Message}");
                }
            }
        }

        public void Dispose()
        {
            lock (_lock)
            {
                if (_disposed) return;
                _disposed = true;
            }

            StopHost(ClientCloseReasons.HostShutdown, "LocalServerHostController disposed");
        }

        private static void CleanupServerAndAdapter(ServerHost host, IDisposable steamAdapter, string reason)
        {
            if (host != null)
            {
                try
                {
                    host.Stop(TransportCloseReason.HostShutdown, reason);
                }
                catch (Exception)
                {
                    // 롤백 중 예외 무시
                }

                try
                {
                    host.Dispose();
                }
                catch (Exception)
                {
                    // 롤백 중 예외 무시
                }
            }

            if (steamAdapter != null)
            {
                try
                {
                    steamAdapter.Dispose();
                }
                catch (Exception)
                {
                    // 롤백 중 예외 무시
                }
            }
        }

        private static string ResolveDataDirectory(string explicitDirectory)
        {
            if (!string.IsNullOrWhiteSpace(explicitDirectory) && Directory.Exists(explicitDirectory))
            {
                return explicitDirectory;
            }

            string streamingCandidate = Path.Combine(Application.streamingAssetsPath, "ServerData");
            if (Directory.Exists(streamingCandidate))
            {
                return streamingCandidate;
            }

            // 로컬 디렉터리가 없으면 Server.DataBase의 기본 HTTP 시트 로드로 자동 폴백한다
            return null;
        }

        private static TransportCloseReason MapCloseReason(int reason)
        {
            switch (reason)
            {
                case ClientCloseReasons.HostShutdown:
                    return TransportCloseReason.HostShutdown;

                case ClientCloseReasons.ServerFull:
                    return TransportCloseReason.ServerFull;

                case ClientCloseReasons.LocalClosing:
                    return TransportCloseReason.LocalClosing;

                case ClientCloseReasons.RemoteClosed:
                    return TransportCloseReason.PeerClosed;

                case ClientCloseReasons.Timeout:
                    return TransportCloseReason.Timeout;

                case ClientCloseReasons.ProtocolError:
                    return TransportCloseReason.ProtocolError;

                default:
                    return TransportCloseReason.Normal;
            }
        }
    }
}
