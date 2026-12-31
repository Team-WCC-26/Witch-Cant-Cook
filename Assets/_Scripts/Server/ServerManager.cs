using System;
using System.Globalization;
using System.Threading;
using Cysharp.Threading.Tasks;
using MemoryPack;
using Protocol;
using UnityEngine;
using Wcc.P2P;

// 직접 씬에 배치하지 말 것 (Inspector에서 P2P 설정을 오버라이드할 때만 씬에 배치 가능).
namespace Server
{
    public enum SteamJoinResult
    {
        Success = 0,
        PasswordRequired = 1,
        Failed = 2,
    }

    public enum RoomCodeJoinStatus
    {
        Success = 0,
        PasswordRequired = 1,
        NotFound = 2,
        Failed = 3,
    }

    /// <summary>
    /// 방 코드 조회(FindRoomByCodeAsync) 및 코드 입장 요청(JoinByRoomCodeAsync) 결과.
    /// HasPassword로 비밀번호 필요 여부를 확인할 수 있으며, 공개 여부(IsPublic)와는 완전히 독립이다.
    /// </summary>
    public sealed class RoomCodeJoinOutcome
    {
        public RoomCodeJoinStatus Status { get; set; }
        public string RoomId { get; set; } = string.Empty;
        public string RoomName { get; set; } = string.Empty;
        public bool IsPublic { get; set; } = true;
        public bool HasPassword { get; set; }
        public ulong SteamLobbyId { get; set; }
        public string ErrorMessage { get; set; } = string.Empty;
    }

    public class ServerManager : Singleton<ServerManager>
    {
        [Header("P2P / 로컬 테스트 설정")]
        [Tooltip("SteamP2P: Steam 로비 + Steam SDR P2P 멀티플레이\nLocalDevTcp: 1PC 다중 클라이언트 개발 테스트 (127.0.0.1:4040)")]
        [SerializeField] private NetworkTransportMode _transportMode = NetworkTransportMode.SteamP2P;

        [Tooltip("호스트 포함 최대 플레이어 수 (기본 2인, 1~8인 확장 가능)")]
        [SerializeField, Range(1, 8)] private int _maxPlayers = 2;

        [Tooltip("LocalDevTcp 모드에서 호스트가 바인드하고 게스트가 접속할 로컬 포트")]
        [SerializeField] private int _localTcpPort = 4040;

        [Tooltip("LocalDevTcp 모드 접속 대상 호스트 IP (기본 127.0.0.1)")]
        [SerializeField] private string _localTcpHost = "127.0.0.1";

        [Tooltip("SteamP2P 로비 생성 시 친구 전용(FriendsOnly) 여부 (false면 공개 로비)")]
        [SerializeField] private bool _friendsOnlyLobby = false;

        [Tooltip("Steam SDR P2P 가상 포트 (기본 0)")]
        [SerializeField] private int _steamVirtualPort = 0;

        [Tooltip("true이면 Assets/Resources/Json/P2PNetworkSettings.json 설정을 자동 로드해 모든 씬/가상 플레이어/빌드에서 동일한 모드를 사용한다.")]
        [SerializeField] private bool _loadSettingsFromResources = true;

        // 재접속 시퀀스 on/off 토글 - 코드에서 직접 변경한다.
        public bool UseReconnectSequence = true;

        public NetworkTransportMode TransportMode
        {
            get
            {
                EnsureSettingsLoaded();
                return _transportMode;
            }
            set
            {
                EnsureSettingsLoaded();
                _transportMode = value;
            }
        }

        public int MaxPlayers
        {
            get
            {
                EnsureSettingsLoaded();
                return _maxPlayers;
            }
            set
            {
                EnsureSettingsLoaded();
                _maxPlayers = Mathf.Clamp(value, 1, 8);
            }
        }

        public int LocalTcpPort
        {
            get
            {
                EnsureSettingsLoaded();
                return _localTcpPort;
            }
            set
            {
                EnsureSettingsLoaded();
                _localTcpPort = value;
            }
        }

        public string LocalTcpHost
        {
            get
            {
                EnsureSettingsLoaded();
                return _localTcpHost;
            }
            set
            {
                EnsureSettingsLoaded();
                _localTcpHost = string.IsNullOrWhiteSpace(value) ? "127.0.0.1" : value.Trim();
            }
        }

        public bool FriendsOnlyLobby
        {
            get
            {
                EnsureSettingsLoaded();
                return _friendsOnlyLobby;
            }
            set
            {
                EnsureSettingsLoaded();
                _friendsOnlyLobby = value;
            }
        }

        public WorldStateRouter Router { get; } = new();
        public bool IsEnterRoom = false;
        public bool IsConnected => _transport != null && _transport.IsConnected;
        public bool IsLocalLoopback => _transport != null && _transport.IsLocalLoopback;
        public bool IsHosting => _localHost != null && _localHost.IsHosting;
        public string ActiveHostRoomId => _localHost?.HostRoomId ?? string.Empty;
        public string CurrentRoomId { get; private set; } = string.Empty;
        public int ActiveLocalTcpPort => _localHost?.ActiveLocalTcpPort ?? 0;

        /// <summary>
        /// 현재 참가/호스팅 중인 방 ID(SteamP2P에서는 Steam LobbyId)를 클립보드에 복사하고 복사된 ID를 반환한다.
        /// </summary>
        public string CopyRoomIdToClipboard()
        {
            string roomId = !string.IsNullOrEmpty(CurrentRoomId) ? CurrentRoomId : ActiveHostRoomId;
            if (string.IsNullOrEmpty(roomId)) return string.Empty;

            GUIUtility.systemCopyBuffer = roomId;
            Debug.Log($"[ServerManager] 방 ID를 클립보드에 복사했습니다: {roomId}");
            return roomId;
        }

        public void SetCurrentRoomId(string roomId)
        {
            CurrentRoomId = roomId ?? string.Empty;
        }

        // 마지막 ReconnectTransportAsync 실패 시 전송 계층이 전달한 종료 사유 (1001 HostShutdown / 1002 ServerFull 판별용)
        public int LastReconnectCloseReason { get; private set; } = ClientCloseReasons.Normal;

        // 재접속 완료 후 SessionReconnector가 감시 대상(새 수신 인스턴스)을 갱신할 때 사용한다
        public PacketReceiver CurrentReceiver => _packetReceiver;
        public PacketReceiver ActiveReceiver => _packetReceiver;

        // 연결 끊김 테스트 도구(DisconnectTestTools)가 현재 전송 계층을 제어할 때 사용한다
        public IClientTransport ActiveTransport => _transport;

        public string SessionToken => _reconnector.ReconnectToken;
        public string PlayerId => _reconnector.StablePlayerId;

        private IClientTransport _transport;
        private ILocalServerHostController _localHost;
        private bool _sendFailedLogged;

        // 마지막 원격 접속 대상 (SessionReconnector 재접속 및 로컬 타깃 변경 감지용)
        private NetworkTransportMode _activeRemoteMode = NetworkTransportMode.LocalDevTcp;
        private ulong _activeRemoteHostSteamId;
        private string _activeRemoteHostIp = "127.0.0.1";
        private int _activeRemotePort = 4040;

        private PacketReceiver _packetReceiver = new();
        private PacketDispatcher _packetDispatcher = new();
        private JobWorker _jobWorker = new();
        private SessionReconnector _reconnector = new();

        private CancellationTokenSource _cts;
        private bool _initialized;
        private bool _settingsLoaded;
        private SteamLobbyManager _subscribedLobbyManager;
        private UniTaskCompletionSource<GetRoomPacket> _pendingCodeProbeTcs;

        [Serializable]
        private sealed class P2PNetworkSettingsDto
        {
            public string transportMode = "LocalDevTcp";
            public int maxPlayers = 2;
            public string localTcpHost = "127.0.0.1";
            public int localTcpPort = 4040;
            public bool friendsOnlyLobby = false;
            public int steamVirtualPort = 0;
        }

        private void EnsureSettingsLoaded()
        {
            if (_settingsLoaded) return;
            _settingsLoaded = true;

            if (!_loadSettingsFromResources) return;

            TextAsset asset = Resources.Load<TextAsset>("Json/P2PNetworkSettings");
            if (asset == null || string.IsNullOrWhiteSpace(asset.text)) return;

            try
            {
                P2PNetworkSettingsDto dto = JsonUtility.FromJson<P2PNetworkSettingsDto>(asset.text);
                if (dto == null) return;

                if (Enum.TryParse(dto.transportMode, ignoreCase: true, out NetworkTransportMode parsedMode))
                {
                    _transportMode = parsedMode;
                }

                if (dto.maxPlayers >= 1 && dto.maxPlayers <= 8)
                {
                    _maxPlayers = dto.maxPlayers;
                }

                if (!string.IsNullOrWhiteSpace(dto.localTcpHost))
                {
                    _localTcpHost = dto.localTcpHost.Trim();
                }

                if (dto.localTcpPort > 0 && dto.localTcpPort <= 65535)
                {
                    _localTcpPort = dto.localTcpPort;
                }

                _friendsOnlyLobby = dto.friendsOnlyLobby;
                _steamVirtualPort = dto.steamVirtualPort;

                Debug.Log($"[ServerManager] P2PNetworkSettings 로드 완료 (mode={_transportMode}, maxPlayers={_maxPlayers}, localTcp={_localTcpHost}:{_localTcpPort})");
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"[ServerManager] P2PNetworkSettings.json 파싱 실패: {ex.Message}");
            }
        }

        private void Start()
        {
            Initialize();
        }

        private void Update()
        {
            _transport?.Poll();
        }

        private void OnApplicationQuit()
        {
            StopSessionAndHost();
            _reconnector.Shutdown();

            SteamBootstrap.OnBeforeSteamShutdown -= StopSessionAndHost;
            DetachLobbyEvents();

            CancellationTokenSource cts = _cts;
            _cts = null;

            try
            {
                cts?.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // 이미 Dispose됨
            }

            cts?.Dispose();
            _initialized = false;
        }

        public void Initialize()
        {
            EnsureSettingsLoaded();

            if (_initialized) return;
            _initialized = true;

            _cts = new CancellationTokenSource();
            Router.Initialize();
            _jobWorker.Initialize();
            _reconnector.Initialize();

            _ = _jobWorker.StartProcess(_cts.Token);

            SteamBootstrap.OnBeforeSteamShutdown -= StopSessionAndHost;
            SteamBootstrap.OnBeforeSteamShutdown += StopSessionAndHost;
            AttachLobbyEventsIfAvailable();
        }

        /// <summary>
        /// 서버 전용 DataBase를 사전에 비동기 로드해 메모리 캐시에 올려둔다.
        /// Assets/StreamingAssets/ServerData가 있으면 로컬 JSON을 즉시(수 ms) 읽고,
        /// 없으면 Google Sheets 8종을 Task.WhenAll로 병렬 fetch한다.
        /// </summary>
        public async UniTask PreloadServerDataAsync(bool forceReload = false, CancellationToken ct = default)
        {
            if (!LocalServerHostRegistry.IsRegistered) return;

            try
            {
                await LocalServerHostRegistry.PreloadServerDataAsync(null, forceReload, ct);
                Debug.Log("[ServerManager] 서버 DataBase 사전 로드 완료.");
            }
            catch (OperationCanceledException)
            {
                // 종료 중 취소는 무시한다
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"[ServerManager] 서버 DataBase 사전 로드 실패 (방 생성 시 재시도됨): {ex.Message}");
            }
        }

        /// <summary>
        /// 셀프 호스팅 시작 플로우 (SteamP2P / LocalDevTcp 공용).
        /// <paramref name="isPublic"/>은 방 목록 노출 여부이며 <paramref name="password"/>와 완전히 독립적으로 동작한다.
        /// 비공개방(isPublic=false)도 6자리 방 코드(ActiveHostRoomId)나 Steam 초대로 입장할 수 있다.
        /// </summary>
        public async UniTask<bool> StartHostingAsync(
            string roomName,
            string password,
            bool isPublic = true,
            CancellationToken ct = default)
        {
            if (!_initialized) Initialize();

            StopSessionAndHost();

            string normalizedName = string.IsNullOrWhiteSpace(roomName) ? "Host Room" : roomName.Trim();
            string normalizedPassword = password ?? string.Empty;
            bool hasPassword = !string.IsNullOrEmpty(normalizedPassword);

            try
            {
                ulong hostSteamId = 0;
                string fixedRoomId = null;

                if (_transportMode == NetworkTransportMode.SteamP2P)
                {
                    if (!SteamBootstrap.EnsureInitialized())
                    {
                        Debug.LogError("[ServerManager] Steam 초기화 실패로 SteamP2P 호스팅을 시작할 수 없습니다.");
                        return false;
                    }

                    SteamLobbyManager lobbyManager = SteamLobbyManager.EnsureCreated();
                    AttachLobbyEventsIfAvailable();

                    ulong createdLobbyId = await lobbyManager.CreateLobbyAsync(
                        _maxPlayers,
                        normalizedName,
                        hasPassword,
                        isPublic,
                        _friendsOnlyLobby,
                        ct);
                    hostSteamId = SteamBootstrap.LocalSteamId;
                    // SteamP2P에서는 Steam LobbyId를 서버 Room.Id로 그대로 사용해 전체 ID를 하나로 통일한다
                    fixedRoomId = createdLobbyId.ToString(CultureInfo.InvariantCulture);
                }

                ILocalServerHostController hostController = LocalServerHostRegistry.Create();
                _localHost = hostController;

                P2PHostLaunchConfig launchConfig = new()
                {
                    Mode = _transportMode,
                    MaxPlayers = _maxPlayers,
                    DoorRequiredPlayers = null,
                    RoomId = fixedRoomId,
                    RoomName = normalizedName,
                    RoomPassword = normalizedPassword,
                    IsPublic = isPublic,
                    HostSteamId = hostSteamId,
                    VirtualPort = _steamVirtualPort,
                    LocalTcpPort = _localTcpPort,
                    LocalTcpBindAddress = _localTcpHost,
                    AutoCreateRoomOnStart = true,
                };

                IClientTransport loopbackTransport = await hostController.StartHostAsync(launchConfig, ct);

                await AttachAndConnectTransportAsync(loopbackTransport, sendHello: true, ct);

                CreateRoomPacket createRoomPacket = new()
                {
                    RoomName = normalizedName,
                    RoomPassword = normalizedPassword,
                };
                await SendData(PacketSerializer.Serialize(createRoomPacket));

                CurrentRoomId = hostController.HostRoomId;

                if (_transportMode == NetworkTransportMode.SteamP2P && SteamLobbyManager.Instance != null)
                {
                    SteamLobbyManager.Instance.MarkLobbyJoinable(hostController.HostRoomId);
                }

                Debug.Log($"[ServerManager] 호스팅 시작 완료 (mode={_transportMode}, isPublic={isPublic}, hasPassword={hasPassword}, roomId={hostController.HostRoomId}, tcpPort={hostController.ActiveLocalTcpPort})");
                return true;
            }
            catch (Exception ex)
            {
                Debug.LogError($"[ServerManager] 호스팅 시작 실패: {ex.Message}");
                StopSessionAndHost();
                return false;
            }
        }

        /// <summary>
        /// 방 ID(SteamP2P에서는 Steam LobbyId, LocalDevTcp에서는 로컬 RoomId)로
        /// 공개/비공개 여부와 무관하게 방 정보를 직접 조회한다.
        /// 반환된 outcome.HasPassword로 비밀번호 필요 여부를 입장 전에 바로 확인할 수 있다.
        /// </summary>
        public async UniTask<RoomCodeJoinOutcome> FindRoomByCodeAsync(
            string roomId,
            CancellationToken ct = default)
        {
            if (!_initialized) Initialize();

            if (string.IsNullOrWhiteSpace(roomId))
            {
                return new RoomCodeJoinOutcome
                {
                    Status = RoomCodeJoinStatus.NotFound,
                    ErrorMessage = "RoomId가 비어 있습니다.",
                };
            }

            string trimmedId = roomId.Trim();

            if (TransportMode == NetworkTransportMode.SteamP2P)
            {
                if (!ulong.TryParse(trimmedId, NumberStyles.None, CultureInfo.InvariantCulture, out ulong lobbyId) ||
                    lobbyId == 0)
                {
                    return new RoomCodeJoinOutcome
                    {
                        Status = RoomCodeJoinStatus.NotFound,
                        RoomId = trimmedId,
                        ErrorMessage = "유효한 Steam LobbyId 형식이 아닙니다.",
                    };
                }

                try
                {
                    if (!SteamBootstrap.EnsureInitialized())
                    {
                        return new RoomCodeJoinOutcome
                        {
                            Status = RoomCodeJoinStatus.Failed,
                            ErrorMessage = "Steam 초기화에 실패했습니다.",
                        };
                    }

                    SteamLobbyManager lobbyManager = SteamLobbyManager.EnsureCreated();
                    SteamLobbyInfo info = await lobbyManager.FindLobbyByIdAsync(lobbyId, ct);

                    if (info == null)
                    {
                        return new RoomCodeJoinOutcome
                        {
                            Status = RoomCodeJoinStatus.NotFound,
                            RoomId = trimmedId,
                            ErrorMessage = "해당 Steam LobbyId의 방을 찾을 수 없습니다.",
                        };
                    }

                    return new RoomCodeJoinOutcome
                    {
                        Status = RoomCodeJoinStatus.Success,
                        RoomId = info.RoomId,
                        RoomName = string.IsNullOrWhiteSpace(info.RoomName) ? "Host Room" : info.RoomName,
                        IsPublic = info.IsPublic,
                        HasPassword = info.HasPassword,
                        SteamLobbyId = info.LobbyId,
                    };
                }
                catch (Exception ex)
                {
                    return new RoomCodeJoinOutcome
                    {
                        Status = RoomCodeJoinStatus.Failed,
                        RoomId = trimmedId,
                        ErrorMessage = ex.Message,
                    };
                }
            }

            string normalizedCode = trimmedId.ToUpperInvariant();

            // LocalDevTcp 모드: 로컬 호스트에 C_GetRoom(RoomDatas=[{Id=code}]) 조회를 보내 공개 여부와 무관하게 비밀번호 여부를 확인한다
            try
            {
                bool connected = await ConnectLocalHostForLobbyQueryAsync(ct: ct);
                if (!connected)
                {
                    return new RoomCodeJoinOutcome
                    {
                        Status = RoomCodeJoinStatus.Failed,
                        RoomId = normalizedCode,
                        ErrorMessage = "로컬 호스트에 연결할 수 없습니다.",
                    };
                }

                GetRoomPacket response = await ProbeLocalRoomByCodeAsync(normalizedCode, ct);
                if (response == null || response.RoomDatas == null || response.RoomDatas.Count == 0)
                {
                    return new RoomCodeJoinOutcome
                    {
                        Status = RoomCodeJoinStatus.NotFound,
                        RoomId = normalizedCode,
                        ErrorMessage = "해당 코드의 방을 찾을 수 없습니다.",
                    };
                }

                RoomData roomData = response.RoomDatas[0];

                return new RoomCodeJoinOutcome
                {
                    Status = RoomCodeJoinStatus.Success,
                    RoomId = roomData.Id ?? normalizedCode,
                    RoomName = string.IsNullOrWhiteSpace(roomData.Name) ? "Host Room" : roomData.Name,
                    IsPublic = true,
                    HasPassword = roomData.BIsPrivate,
                };
            }
            catch (Exception ex)
            {
                return new RoomCodeJoinOutcome
                {
                    Status = RoomCodeJoinStatus.Failed,
                    RoomId = normalizedCode,
                    ErrorMessage = ex.Message,
                };
            }
        }

        /// <summary>
        /// 6자리 RoomId로 공개/비공개 여부와 무관하게 입장을 시도한다.
        /// promptIfPasswordRequired가 true이고 비밀번호가 필요한 방에 빈 비밀번호로 요청하면
        /// 실제 입장 전 Status = PasswordRequired(HasPassword = true)와 방 메타데이터를 반환한다.
        /// </summary>
        public async UniTask<RoomCodeJoinOutcome> JoinByRoomCodeAsync(
            string roomId,
            string password = "",
            bool promptIfPasswordRequired = true,
            CancellationToken ct = default)
        {
            RoomCodeJoinOutcome info = await FindRoomByCodeAsync(roomId, ct);
            if (info.Status != RoomCodeJoinStatus.Success)
            {
                return info;
            }

            if (promptIfPasswordRequired && info.HasPassword && string.IsNullOrEmpty(password))
            {
                info.Status = RoomCodeJoinStatus.PasswordRequired;
                return info;
            }

            if (TransportMode == NetworkTransportMode.SteamP2P)
            {
                var outcome = await JoinSteamLobbyWithResultAsync(
                    info.SteamLobbyId,
                    password ?? string.Empty,
                    promptIfPasswordRequired: false,
                    ct);

                info.Status = outcome.Result == SteamJoinResult.Success
                    ? RoomCodeJoinStatus.Success
                    : RoomCodeJoinStatus.Failed;
                return info;
            }

            bool sent = await JoinLocalHostAsync(
                LocalTcpHost,
                LocalTcpPort,
                info.RoomId,
                password ?? string.Empty,
                ct);

            info.Status = sent ? RoomCodeJoinStatus.Success : RoomCodeJoinStatus.Failed;
            return info;
        }

        private async UniTask<GetRoomPacket> ProbeLocalRoomByCodeAsync(string normalizedCode, CancellationToken ct)
        {
            UniTaskCompletionSource<GetRoomPacket> tcs = new();
            _pendingCodeProbeTcs = tcs;

            try
            {
                GetRoomPacket query = new();
                query.RoomDatas.Add(new RoomData { Id = normalizedCode });
                await SendData(PacketSerializer.Serialize(query));

                using CancellationTokenSource timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeoutCts.CancelAfter(5000);

                var (isCanceled, result) = await tcs.Task.AttachExternalCancellation(timeoutCts.Token).SuppressCancellationThrow();
                return isCanceled ? null : result;
            }
            finally
            {
                if (ReferenceEquals(_pendingCodeProbeTcs, tcs))
                {
                    _pendingCodeProbeTcs = null;
                }
            }
        }

        /// <summary>
        /// Steam 로비에 참가하고 호스트 SteamID로 SDR P2P 연결을 수립한 뒤 C_JoinRoom을 전송한다.
        /// </summary>
        public async UniTask<bool> JoinSteamLobbyAsync(ulong lobbyId, string password = "", CancellationToken ct = default)
        {
            var outcome = await JoinSteamLobbyWithResultAsync(lobbyId, password, promptIfPasswordRequired: false, ct);
            return outcome.Result == SteamJoinResult.Success;
        }

        /// <summary>
        /// 초대(+connect_lobby / GameLobbyJoinRequested_t) 등 비밀번호 여부를 모르는 진입 경로를 지원한다.
        /// promptIfPasswordRequired가 true이고 비밀번호가 설정된 로비에 빈 비밀번호로 진입하면
        /// 로비 메타데이터를 반환하고 SteamJoinResult.PasswordRequired를 돌려줘 비밀번호 모달을 띄울 수 있게 한다.
        /// </summary>
        public async UniTask<(SteamJoinResult Result, SteamLobbyInfo LobbyInfo)> JoinSteamLobbyWithResultAsync(
            ulong lobbyId,
            string password,
            bool promptIfPasswordRequired,
            CancellationToken ct = default)
        {
            if (!_initialized) Initialize();

            StopSessionAndHost();

            try
            {
                if (!SteamBootstrap.EnsureInitialized())
                {
                    Debug.LogError("[ServerManager] Steam 초기화 실패로 로비에 참가할 수 없습니다.");
                    return (SteamJoinResult.Failed, null);
                }

                SteamLobbyManager lobbyManager = SteamLobbyManager.EnsureCreated();
                AttachLobbyEventsIfAvailable();

                SteamLobbyInfo info = await lobbyManager.JoinLobbyAsync(lobbyId, ct);

                if (promptIfPasswordRequired && info.HasPassword && string.IsNullOrEmpty(password))
                {
                    // 비밀번호 입력 전에는 로비 점유를 잠시 비워 두고 메타데이터만 UI로 전달한다
                    lobbyManager.LeaveLobby();
                    return (SteamJoinResult.PasswordRequired, info);
                }

                _activeRemoteMode = NetworkTransportMode.SteamP2P;
                _activeRemoteHostSteamId = info.HostSteamId;

                SteamClientTransport steamTransport = new(info.HostSteamId, _steamVirtualPort);
                await AttachAndConnectTransportAsync(steamTransport, sendHello: true, ct);

                JoinRoomPacket joinPacket = new()
                {
                    RoomId = info.RoomId ?? string.Empty,
                    RoomPassword = password ?? string.Empty,
                };
                await SendData(PacketSerializer.Serialize(joinPacket));

                Debug.Log($"[ServerManager] Steam 로비 참가 및 P2P 접속 완료 (lobby={lobbyId}, host={info.HostSteamId}, room={info.RoomId})");
                return (SteamJoinResult.Success, info);
            }
            catch (Exception ex)
            {
                Debug.LogError($"[ServerManager] Steam 로비 참가 실패 (lobby={lobbyId}): {ex.Message}");
                StopSessionAndHost();
                return (SteamJoinResult.Failed, null);
            }
        }

        /// <summary>
        /// LocalDevTcp 모드에서 로비 목록 조회(C_GetRoom) 등을 위해 로컬 호스트 TCP 연결만 수립한다.
        /// 이미 연결된 상태라도 대상 IP/포트가 변경되었으면 기존 연결과 세션 상태를 정리하고 새로 접속한다.
        /// </summary>
        public async UniTask<bool> ConnectLocalHostForLobbyQueryAsync(
            string hostIp = null,
            int? port = null,
            CancellationToken ct = default)
        {
            if (!_initialized) Initialize();

            string targetHost = string.IsNullOrWhiteSpace(hostIp) ? _localTcpHost : hostIp.Trim();
            int targetPort = port ?? _localTcpPort;

            if (IsConnected &&
                !IsLocalLoopback &&
                _activeRemoteMode == NetworkTransportMode.LocalDevTcp &&
                string.Equals(_activeRemoteHostIp, targetHost, StringComparison.OrdinalIgnoreCase) &&
                _activeRemotePort == targetPort)
            {
                return true;
            }

            _reconnector.ResetSessionState();
            TeardownConnection(linger: false);

            try
            {
                _activeRemoteMode = NetworkTransportMode.LocalDevTcp;
                _activeRemoteHostIp = targetHost;
                _activeRemotePort = targetPort;

                LocalTcpClientTransport tcpTransport = new(targetHost, targetPort);
                await AttachAndConnectTransportAsync(tcpTransport, sendHello: true, ct);
                return true;
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"[ServerManager] 로컬 호스트({targetHost}:{targetPort}) 연결 실패: {ex.Message}");
                _reconnector.ResetSessionState();
                TeardownConnection(linger: false);
                return false;
            }
        }

        /// <summary>
        /// LocalDevTcp 모드에서 로컬 호스트(기본 127.0.0.1:4040)에 접속해 C_JoinRoom을 전송한다.
        /// </summary>
        public async UniTask<bool> JoinLocalHostAsync(
            string hostIp,
            int port,
            string roomId = "",
            string password = "",
            CancellationToken ct = default)
        {
            if (!_initialized) Initialize();

            StopSessionAndHost();

            string targetHost = string.IsNullOrWhiteSpace(hostIp) ? _localTcpHost : hostIp.Trim();
            int targetPort = port > 0 ? port : _localTcpPort;

            try
            {
                _activeRemoteMode = NetworkTransportMode.LocalDevTcp;
                _activeRemoteHostIp = targetHost;
                _activeRemotePort = targetPort;

                LocalTcpClientTransport tcpTransport = new(targetHost, targetPort);
                await AttachAndConnectTransportAsync(tcpTransport, sendHello: true, ct);

                JoinRoomPacket joinPacket = new()
                {
                    RoomId = roomId ?? string.Empty,
                    RoomPassword = password ?? string.Empty,
                };
                await SendData(PacketSerializer.Serialize(joinPacket));

                Debug.Log($"[ServerManager] 로컬 호스트 참가 요청 완료 ({targetHost}:{targetPort}, roomId='{roomId}')");
                return true;
            }
            catch (Exception ex)
            {
                Debug.LogError($"[ServerManager] 로컬 호스트 참가 실패 ({targetHost}:{targetPort}): {ex.Message}");
                StopSessionAndHost();
                return false;
            }
        }

        /// <summary>
        /// SessionReconnector가 기존 원격 호스트로 새 전송 연결을 수립할 때 호출한다 (Hello 미전송).
        /// 실패 시 LastReconnectCloseReason에 전송 종료 사유(예: 1001 HostShutdown / 1002 ServerFull)를 보존한다.
        /// </summary>
        public async UniTask<bool> ReconnectTransportAsync(CancellationToken ct = default)
        {
            LastReconnectCloseReason = ClientCloseReasons.Normal;

            if (IsHosting || IsLocalLoopback) return false;

            IClientTransport nextTransport;

            if (_activeRemoteMode == NetworkTransportMode.SteamP2P)
            {
                if (_activeRemoteHostSteamId == 0 || !SteamBootstrap.IsInitialized) return false;
                nextTransport = new SteamClientTransport(_activeRemoteHostSteamId, _steamVirtualPort);
            }
            else
            {
                if (_activeRemotePort <= 0) return false;
                nextTransport = new LocalTcpClientTransport(_activeRemoteHostIp, _activeRemotePort);
            }

            try
            {
                await AttachAndConnectTransportAsync(nextTransport, sendHello: false, ct);
                return true;
            }
            catch (Exception ex)
            {
                LastReconnectCloseReason = nextTransport.LastCloseReason;
                Debug.LogWarning($"[ServerManager] 재접속 전송 수립 실패 (reason={LastReconnectCloseReason}): {ex.Message}");
                TeardownConnection(linger: false);
                return false;
            }
        }

        /// <summary>
        /// 현재 연결만 정리한다 (로컬 ServerHost와 Steam 로비는 유지 - SessionReconnector 재접속 시도용).
        /// </summary>
        public void TeardownConnection(bool linger = false)
        {
            PacketReceiver receiver = _packetReceiver;

            if (receiver != null)
            {
                receiver.IsClosing = true;
            }

            IClientTransport transport = _transport;
            _transport = null;

            if (transport != null)
            {
                transport.OnMessageReceived -= HandleTransportMessage;
                transport.OnDisconnected -= HandleTransportDisconnected;

                try
                {
                    transport.Close(ClientCloseReasons.LocalClosing, "TeardownConnection", linger);
                }
                catch (Exception)
                {
                    // 닫기 예외 무시
                }

                try
                {
                    transport.Dispose();
                }
                catch (Exception)
                {
                    // Dispose 예외 무시
                }
            }
        }

        /// <summary>
        /// 순서 보장 전체 종료: C_Disconnect(동기 플러시) -> 클라이언트 전송 정리(linger) -> 로컬 ServerHost 중지 -> Steam 로비 퇴장 -> 세션 상태 초기화.
        /// </summary>
        public void StopSessionAndHost()
        {
            bool gracefulRemoteDisconnect = !IsHosting && IsConnected && !IsLocalLoopback;

            if (gracefulRemoteDisconnect)
            {
                SendDisconnectFrameIfOpen();
            }

            _reconnector.ResetSessionState();
            TeardownConnection(linger: gracefulRemoteDisconnect);

            ILocalServerHostController host = _localHost;
            _localHost = null;

            if (host != null)
            {
                try
                {
                    host.StopHost(ClientCloseReasons.HostShutdown, "Host stopped session");
                }
                catch (Exception ex)
                {
                    Debug.LogWarning($"[ServerManager] 로컬 호스트 중지 예외: {ex.Message}");
                }

                try
                {
                    host.Dispose();
                }
                catch (Exception)
                {
                    // Dispose 예외 무시
                }
            }

            if (SteamLobbyManager.Instance != null)
            {
                SteamLobbyManager.Instance.LeaveLobby();
            }

            IsEnterRoom = false;
            CurrentRoomId = string.Empty;
        }

        /// <summary>
        /// 아직 열려 있는 원격 전송에 C_Disconnect 원시 프레임(6바이트 헤더: 길이 0 + C_Disconnect ID)을
        /// 동기 송신 + 플러시해 소켓 종료 직전 서버에 확실히 도달하도록 한다.
        /// </summary>
        public void SendDisconnectFrameIfOpen()
        {
            IClientTransport transport = _transport;
            if (transport == null || !transport.IsConnected) return;

            byte[] frame = new byte[6];
            BitConverter.GetBytes(0).CopyTo(frame, 0);
            BitConverter.GetBytes((ushort)PacketId.C_Disconnect).CopyTo(frame, 4);

            if (!transport.TrySendSync(frame, flush: true))
            {
                Debug.LogWarning("[ServerManager] C_Disconnect 프레임 동기 전송 실패(무시)");
            }
        }

        public void PushJob(Action job)
        {
            _jobWorker.Push(job);
        }

        public async UniTask SendData(byte[] data)
        {
            if (data == null || data.Length == 0) return;

            IClientTransport transport = _transport;

            if (transport == null || !transport.IsConnected)
            {
                if (!_sendFailedLogged)
                {
                    _sendFailedLogged = true;
                    Debug.LogWarning("[ServerManager] 전송 계층이 연결되어 있지 않아 송신을 건너뜁니다.");
                }

                return;
            }

            try
            {
                await transport.SendAsync(data);
            }
            catch (Exception ex)
            {
                if (!_sendFailedLogged)
                {
                    _sendFailedLogged = true;
                    Debug.LogWarning($"[ServerManager] 송신 실패 (연결 끊김 추정) - {ex.GetType().Name}: {ex.Message}");
                }
            }
        }

        #region Packet Dispatcher

        public void RegisterHandler(PacketId id, Action<ReadOnlyMemory<byte>> action)
        {
            _packetDispatcher.Register(id, action);
        }

        public void UnRegisterHandler(PacketId id)
        {
            _packetDispatcher.UnRegister(id);
        }

        public void DispatchPacket(PacketId id, ReadOnlyMemory<byte> data)
        {
            if (id == PacketId.S_GetRoom)
            {
                UniTaskCompletionSource<GetRoomPacket> probe = _pendingCodeProbeTcs;
                if (probe != null)
                {
                    _pendingCodeProbeTcs = null;
                    try
                    {
                        GetRoomPacket parsed = MemoryPackSerializer.Deserialize<GetRoomPacket>(data.Span);
                        probe.TrySetResult(parsed);
                    }
                    catch (Exception ex)
                    {
                        probe.TrySetException(ex);
                    }

                    return;
                }
            }

            _packetDispatcher.Dispatch(id, data);
        }

        #endregion

        public void CreateRoom()
        {
            StartHostingAsync("Host Room", string.Empty).Forget();
        }

        public void EnterRoom(string id)
        {
            if (IsEnterRoom) return;

            JoinRoomPacket joinRoomPacket = new()
            {
                RoomId = id,
            };
            _ = SendData(PacketSerializer.Serialize(joinRoomPacket));
        }

        public void GetRooms()
        {
            GetRoomPacket getRoomPacket = new();
            _ = SendData(PacketSerializer.Serialize(getRoomPacket));
        }

        public void ExitRoom()
        {
            ExitRoomAsync().Forget();
        }

        public async UniTask ExitRoomAsync()
        {
            if (IsConnected)
            {
                await SendData(PacketSerializer.Serialize(new LeaveRoomPacket()));
            }

            IsEnterRoom = false;
            CurrentRoomId = string.Empty;
        }

        private async UniTask AttachAndConnectTransportAsync(
            IClientTransport transport,
            bool sendHello,
            CancellationToken ct)
        {
            TeardownConnection(linger: false);
            _sendFailedLogged = false;

            PacketReceiver receiver = new();
            receiver.Bind(_reconnector.NotifyConnectionLost);

            _packetReceiver = receiver;
            _transport = transport;

            transport.OnMessageReceived += HandleTransportMessage;
            transport.OnDisconnected += HandleTransportDisconnected;

            try
            {
                await transport.ConnectAsync(ct);
            }
            catch
            {
                TeardownConnection(linger: false);
                throw;
            }

            if (sendHello && UseReconnectSequence)
            {
                SessionHelloPacket helloPacket = new()
                {
                    ProtocolVersion = 1,
                    Capabilities = (int)(SessionCapability.Reconnect | SessionCapability.ServerHeartbeat),
                    RequestId = TimeUtil.NowMs(),
                };
                await SendData(PacketSerializer.Serialize(helloPacket));
            }

            if (sendHello)
            {
                _reconnector.BeginSession(receiver);
            }
        }

        private void HandleTransportMessage(ReadOnlyMemory<byte> message)
        {
            _packetReceiver?.ProcessMessage(message);
        }

        private void HandleTransportDisconnected(int closeReason, string debug)
        {
            _packetReceiver?.NotifyTransportClosed(closeReason, debug);
        }

        private void AttachLobbyEventsIfAvailable()
        {
            SteamLobbyManager current = SteamLobbyManager.Instance;
            if (current == null || ReferenceEquals(_subscribedLobbyManager, current)) return;

            DetachLobbyEvents();

            _subscribedLobbyManager = current;
            _subscribedLobbyManager.OnOriginalHostLeft += HandleOriginalHostLeft;
        }

        private void DetachLobbyEvents()
        {
            if (_subscribedLobbyManager != null)
            {
                _subscribedLobbyManager.OnOriginalHostLeft -= HandleOriginalHostLeft;
                _subscribedLobbyManager = null;
            }
        }

        private void HandleOriginalHostLeft(ulong hostSteamId, string reason)
        {
            _reconnector.NotifyHostLeftLobby(reason);
        }
    }
}
