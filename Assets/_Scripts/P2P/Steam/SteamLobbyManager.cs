using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using UnityEngine;
#if !DISABLESTEAMWORKS
using Steamworks;
#endif

namespace Wcc.P2P
{
    /// <summary>
    /// Steam Matchmaking 로비 1건의 메타데이터 스냅샷.
    /// </summary>
    public sealed class SteamLobbyInfo
    {
        public ulong LobbyId { get; set; }
        public ulong HostSteamId { get; set; }
        public string RoomId { get; set; } = string.Empty;
        public string RoomName { get; set; } = string.Empty;
        public bool IsPublic { get; set; } = true;
        public bool HasPassword { get; set; }
        public string State { get; set; } = string.Empty;
        public int MemberCount { get; set; }
        public int MaxMembers { get; set; }
    }

    /// <summary>
    /// Steam Matchmaking 로비 생성/검색/참가/친구 초대/원래 호스트 퇴장 감지를 관리한다.
    /// AppID 480 공용 테스트 환경에서도 다른 게임과 섞이지 않도록
    /// wcc_game="wcc2026" 필터 + Worldwide 거리 필터를 항상 적용한다.
    /// </summary>
    public sealed class SteamLobbyManager : MonoBehaviour
    {
        public const string LobbyGameFilterKey = "wcc_game";
        public const string LobbyGameFilterValue = "wcc2026";

        public const string KeyHostSteamId = "host_steam_id";
        public const string KeyRoomId = "room_id";
        public const string KeyRoomName = "room_name";
        public const string KeyIsPublic = "is_public";
        public const string KeyHasPassword = "has_password";
        public const string KeyState = "state";

        public const string StateStarting = "starting";
        public const string StateJoinable = "joinable";
        public const string StateClosing = "closing";

        private const int DefaultCallTimeoutMs = 15000;

        public static SteamLobbyManager Instance { get; private set; }

        public ulong CurrentLobbyId { get; private set; }
        public ulong OriginalHostSteamId { get; private set; }
        public bool IsLobbyHost { get; private set; }
        public ulong PendingLaunchLobbyId { get; private set; }

        /// <summary>Steam 친구 초대 수락(GameLobbyJoinRequested_t) 또는 +connect_lobby 실행 인자 수신 시 발행.</summary>
        public event Action<ulong> OnInviteLobbyJoinRequested;

        /// <summary>현재 참가 중인 로비의 원래 호스트(host_steam_id)가 퇴장하거나 로비가 종료 상태로 전환되었을 때 발행.</summary>
        public event Action<ulong, string> OnOriginalHostLeft;

        private bool _hostLeftNotified;
        private bool _launchArgsParsed;

#if !DISABLESTEAMWORKS
        private Callback<GameLobbyJoinRequested_t> _inviteCallback;
        private Callback<LobbyChatUpdate_t> _lobbyChatUpdateCallback;
        private Callback<LobbyDataUpdate_t> _lobbyDataUpdateCallback;
#endif

        public static SteamLobbyManager EnsureCreated()
        {
            if (Instance != null) return Instance;

            SteamLobbyManager existing = FindFirstObjectByType<SteamLobbyManager>();

            if (existing != null)
            {
                Instance = existing;
                return Instance;
            }

            GameObject go = new(nameof(SteamLobbyManager));
            Instance = go.AddComponent<SteamLobbyManager>();
            return Instance;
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

            ParseLaunchCommandLineOnce();
            EnsureCallbacksRegistered();
        }

        private void OnDestroy()
        {
            if (Instance == this)
            {
                LeaveLobby();
                DisposeCallbacks();
                Instance = null;
            }
        }

        /// <summary>
        /// 실행 인자(+connect_lobby &lt;lobbyId&gt;) 또는 대기 중인 초대 로비 ID가 있으면 1회 소비한다.
        /// </summary>
        public bool TryConsumePendingLaunchLobbyId(out ulong lobbyId)
        {
            ParseLaunchCommandLineOnce();

            if (PendingLaunchLobbyId == 0)
            {
                lobbyId = 0;
                return false;
            }

            lobbyId = PendingLaunchLobbyId;
            PendingLaunchLobbyId = 0;
            return true;
        }

        /// <summary>
        /// 이미 처리된 초대 로비 ID가 남아 타이틀/로비 재진입 시 재참가 루프를 일으키지 않도록 비운다.
        /// </summary>
        public void ClearPendingLaunchLobbyId()
        {
            PendingLaunchLobbyId = 0;
        }

        public void EnsureCallbacksRegistered()
        {
#if !DISABLESTEAMWORKS
            if (!SteamBootstrap.IsInitialized) return;

            _inviteCallback ??= Callback<GameLobbyJoinRequested_t>.Create(HandleGameLobbyJoinRequested);
            _lobbyChatUpdateCallback ??= Callback<LobbyChatUpdate_t>.Create(HandleLobbyChatUpdate);
            _lobbyDataUpdateCallback ??= Callback<LobbyDataUpdate_t>.Create(HandleLobbyDataUpdate);
#endif
        }

        public async Task<ulong> CreateLobbyAsync(
            int maxPlayers,
            string roomName,
            bool hasPassword,
            bool isPublic = true,
            bool friendsOnly = false,
            CancellationToken ct = default)
        {
#if !DISABLESTEAMWORKS
            if (!SteamBootstrap.EnsureInitialized())
            {
                throw new InvalidOperationException("Steam이 초기화되지 않아 로비를 생성할 수 없습니다.");
            }

            EnsureCallbacksRegistered();
            LeaveLobby();

            // 공개/비공개 여부와 무관하게 코드 검색 입장이 가능하도록 기본은 Public 로비로 생성하고
            // 목록 노출 여부는 KeyIsPublic("is_public" = "1" / "0") 메타데이터로 분리 제어한다.
            ELobbyType lobbyType = friendsOnly
                ? ELobbyType.k_ELobbyTypeFriendsOnly
                : ELobbyType.k_ELobbyTypePublic;

            int clampedMax = Mathf.Clamp(maxPlayers, 1, 8);
            TaskCompletionSource<LobbyCreated_t> tcs = new(TaskCreationOptions.RunContinuationsAsynchronously);

            using CallResult<LobbyCreated_t> callResult = CallResult<LobbyCreated_t>.Create((result, ioFailure) =>
            {
                if (ioFailure)
                {
                    tcs.TrySetException(new InvalidOperationException("Steam CreateLobby IO 오류"));
                    return;
                }

                tcs.TrySetResult(result);
            });

            SteamAPICall_t apiCall = SteamMatchmaking.CreateLobby(lobbyType, clampedMax);
            callResult.Set(apiCall);

            LobbyCreated_t created = await WaitWithTimeoutAsync(tcs.Task, DefaultCallTimeoutMs, ct);

            if (created.m_eResult != EResult.k_EResultOK || created.m_ulSteamIDLobby == 0)
            {
                throw new InvalidOperationException($"Steam CreateLobby 실패: {created.m_eResult}");
            }

            CSteamID lobbyId = new(created.m_ulSteamIDLobby);
            ulong mySteamId = SteamBootstrap.LocalSteamId;

            CurrentLobbyId = created.m_ulSteamIDLobby;
            OriginalHostSteamId = mySteamId;
            IsLobbyHost = true;
            _hostLeftNotified = false;

            // 불변 호스트 식별자, 게임 필터, 공개 여부, 비밀번호 여부를 독립 메타데이터로 기록한다
            SteamMatchmaking.SetLobbyData(lobbyId, LobbyGameFilterKey, LobbyGameFilterValue);
            SteamMatchmaking.SetLobbyData(lobbyId, KeyHostSteamId, mySteamId.ToString(CultureInfo.InvariantCulture));
            SteamMatchmaking.SetLobbyData(lobbyId, KeyRoomName, string.IsNullOrWhiteSpace(roomName) ? "Host Room" : roomName);
            SteamMatchmaking.SetLobbyData(lobbyId, KeyIsPublic, isPublic ? "1" : "0");
            SteamMatchmaking.SetLobbyData(lobbyId, KeyHasPassword, hasPassword ? "1" : "0");
            SteamMatchmaking.SetLobbyData(lobbyId, KeyRoomId, created.m_ulSteamIDLobby.ToString(CultureInfo.InvariantCulture));
            SteamMatchmaking.SetLobbyData(lobbyId, KeyState, StateStarting);

            Debug.Log($"[SteamLobbyManager] 로비 생성 완료 (lobbyId={CurrentLobbyId}, max={clampedMax}, isPublic={isPublic}, hasPassword={hasPassword}, friendsOnly={friendsOnly})");
            return CurrentLobbyId;
#else
            await Task.CompletedTask;
            throw new InvalidOperationException("DISABLESTEAMWORKS 상태에서는 Steam 로비를 생성할 수 없습니다.");
#endif
        }

        public void MarkLobbyJoinable(string roomId)
        {
#if !DISABLESTEAMWORKS
            if (!SteamBootstrap.IsInitialized || !IsLobbyHost || CurrentLobbyId == 0) return;

            CSteamID lobbyId = new(CurrentLobbyId);
            SteamMatchmaking.SetLobbyData(lobbyId, KeyRoomId, roomId ?? string.Empty);
            SteamMatchmaking.SetLobbyData(lobbyId, KeyState, StateJoinable);

            Debug.Log($"[SteamLobbyManager] 로비 참가 가능 전환 (lobbyId={CurrentLobbyId}, roomId={roomId})");
#endif
        }

        public async Task<List<SteamLobbyInfo>> RequestLobbyListAsync(CancellationToken ct = default)
        {
#if !DISABLESTEAMWORKS
            if (!SteamBootstrap.EnsureInitialized())
            {
                throw new InvalidOperationException("Steam이 초기화되지 않아 로비 목록을 조회할 수 없습니다.");
            }

            EnsureCallbacksRegistered();

            SteamMatchmaking.AddRequestLobbyListStringFilter(
                LobbyGameFilterKey,
                LobbyGameFilterValue,
                ELobbyComparison.k_ELobbyComparisonEqual);

            // 공개방 목록 조회에서는 is_public == "1" 방만 표시한다 (비공개방은 코드/초대로만 입장)
            SteamMatchmaking.AddRequestLobbyListStringFilter(
                KeyIsPublic,
                "1",
                ELobbyComparison.k_ELobbyComparisonEqual);

            SteamMatchmaking.AddRequestLobbyListDistanceFilter(
                ELobbyDistanceFilter.k_ELobbyDistanceFilterWorldwide);

            TaskCompletionSource<LobbyMatchList_t> tcs = new(TaskCreationOptions.RunContinuationsAsynchronously);

            using CallResult<LobbyMatchList_t> callResult = CallResult<LobbyMatchList_t>.Create((result, ioFailure) =>
            {
                if (ioFailure)
                {
                    tcs.TrySetException(new InvalidOperationException("Steam RequestLobbyList IO 오류"));
                    return;
                }

                tcs.TrySetResult(result);
            });

            SteamAPICall_t apiCall = SteamMatchmaking.RequestLobbyList();
            callResult.Set(apiCall);

            LobbyMatchList_t listResult = await WaitWithTimeoutAsync(tcs.Task, DefaultCallTimeoutMs, ct);

            List<SteamLobbyInfo> lobbies = new((int)listResult.m_nLobbiesMatching);

            for (int i = 0; i < listResult.m_nLobbiesMatching; i++)
            {
                CSteamID lobbyId = SteamMatchmaking.GetLobbyByIndex(i);
                SteamLobbyInfo info = ReadLobbyInfo(lobbyId);

                // 호스트 기동이 완료(joinable)되었고 공개(IsPublic)인 로비만 목록에 표시한다
                if (info.HostSteamId != 0 && info.State == StateJoinable && info.IsPublic)
                {
                    lobbies.Add(info);
                }
            }

            return lobbies;
#else
            await Task.CompletedTask;
            return new List<SteamLobbyInfo>();
#endif
        }

        /// <summary>
        /// Steam LobbyId 문자열로 공개/비공개 여부와 무관하게 로비 메타데이터를 직접 조회한다 (RequestLobbyList 검색 없음).
        /// 로비에 실제 입장하기 전에 HasPassword / IsPublic / RoomName을 즉시 확인할 수 있다.
        /// </summary>
        public Task<SteamLobbyInfo> FindLobbyByCodeAsync(string roomId, CancellationToken ct = default)
        {
            if (string.IsNullOrWhiteSpace(roomId)) return Task.FromResult<SteamLobbyInfo>(null);

            if (!ulong.TryParse(roomId.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out ulong lobbyId) ||
                lobbyId == 0)
            {
                return Task.FromResult<SteamLobbyInfo>(null);
            }

            return FindLobbyByIdAsync(lobbyId, ct);
        }

        /// <summary>
        /// Steam 64비트 LobbyId로 RequestLobbyData를 호출해 공개/비공개 여부와 무관하게 메타데이터를 직접 조회한다.
        /// </summary>
        public async Task<SteamLobbyInfo> FindLobbyByIdAsync(ulong rawLobbyId, CancellationToken ct = default)
        {
            if (rawLobbyId == 0) return null;

#if !DISABLESTEAMWORKS
            if (!SteamBootstrap.EnsureInitialized())
            {
                throw new InvalidOperationException("Steam이 초기화되지 않아 LobbyId로 로비를 조회할 수 없습니다.");
            }

            EnsureCallbacksRegistered();

            CSteamID steamLobbyId = new(rawLobbyId);
            TaskCompletionSource<bool> tcs = new(TaskCreationOptions.RunContinuationsAsynchronously);

            using Callback<LobbyDataUpdate_t> dataCb = Callback<LobbyDataUpdate_t>.Create(cb =>
            {
                if (cb.m_ulSteamIDLobby == rawLobbyId)
                {
                    tcs.TrySetResult(cb.m_bSuccess != 0);
                }
            });

            if (!SteamMatchmaking.RequestLobbyData(steamLobbyId))
            {
                return null;
            }

            bool ok = await WaitWithTimeoutAsync(tcs.Task, DefaultCallTimeoutMs, ct);
            if (!ok) return null;

            // 다른 게임(AppID 480 공용) 로비 ID를 잘못 입력한 경우 필터로 차단한다
            string gameTag = SteamMatchmaking.GetLobbyData(steamLobbyId, LobbyGameFilterKey);
            if (!string.Equals(gameTag, LobbyGameFilterValue, StringComparison.Ordinal))
            {
                return null;
            }

            SteamLobbyInfo info = ReadLobbyInfo(steamLobbyId);
            if (info.HostSteamId == 0 || info.State != StateJoinable) return null;

            return info;
#else
            await Task.CompletedTask;
            return null;
#endif
        }

        public async Task<SteamLobbyInfo> JoinLobbyAsync(ulong lobbyId, CancellationToken ct = default)
        {
#if !DISABLESTEAMWORKS
            if (!SteamBootstrap.EnsureInitialized())
            {
                throw new InvalidOperationException("Steam이 초기화되지 않아 로비에 참가할 수 없습니다.");
            }

            EnsureCallbacksRegistered();

            if (CurrentLobbyId != 0 && CurrentLobbyId != lobbyId)
            {
                LeaveLobby();
            }

            TaskCompletionSource<LobbyEnter_t> tcs = new(TaskCreationOptions.RunContinuationsAsynchronously);

            using CallResult<LobbyEnter_t> callResult = CallResult<LobbyEnter_t>.Create((result, ioFailure) =>
            {
                if (ioFailure)
                {
                    tcs.TrySetException(new InvalidOperationException("Steam JoinLobby IO 오류"));
                    return;
                }

                tcs.TrySetResult(result);
            });

            SteamAPICall_t apiCall = SteamMatchmaking.JoinLobby(new CSteamID(lobbyId));
            callResult.Set(apiCall);

            LobbyEnter_t entered = await WaitWithTimeoutAsync(tcs.Task, DefaultCallTimeoutMs, ct);

            if ((EChatRoomEnterResponse)entered.m_EChatRoomEnterResponse != EChatRoomEnterResponse.k_EChatRoomEnterResponseSuccess)
            {
                throw new InvalidOperationException($"Steam JoinLobby 실패: {(EChatRoomEnterResponse)entered.m_EChatRoomEnterResponse}");
            }

            CSteamID steamLobbyId = new(entered.m_ulSteamIDLobby);
            SteamLobbyInfo info = ReadLobbyInfo(steamLobbyId);

            if (info.HostSteamId == 0)
            {
                SteamMatchmaking.LeaveLobby(steamLobbyId);
                throw new InvalidOperationException("로비에 유효한 host_steam_id 메타데이터가 없습니다.");
            }

            CurrentLobbyId = entered.m_ulSteamIDLobby;
            OriginalHostSteamId = info.HostSteamId;
            IsLobbyHost = info.HostSteamId == SteamBootstrap.LocalSteamId;
            _hostLeftNotified = false;

            Debug.Log($"[SteamLobbyManager] 로비 참가 완료 (lobbyId={CurrentLobbyId}, host={OriginalHostSteamId}, roomId={info.RoomId})");
            return info;
#else
            await Task.CompletedTask;
            throw new InvalidOperationException("DISABLESTEAMWORKS 상태에서는 Steam 로비에 참가할 수 없습니다.");
#endif
        }

        public void LeaveLobby()
        {
#if !DISABLESTEAMWORKS
            if (CurrentLobbyId != 0 && SteamBootstrap.IsInitialized)
            {
                CSteamID lobbyId = new(CurrentLobbyId);

                if (IsLobbyHost)
                {
                    try
                    {
                        SteamMatchmaking.SetLobbyData(lobbyId, KeyState, StateClosing);
                    }
                    catch (Exception)
                    {
                        // 로비 종료 직전 메타데이터 갱신 실패는 무시
                    }
                }

                try
                {
                    SteamMatchmaking.LeaveLobby(lobbyId);
                }
                catch (Exception)
                {
                    // 퇴장 예외 무시
                }
            }
#endif
            CurrentLobbyId = 0;
            OriginalHostSteamId = 0;
            IsLobbyHost = false;
            _hostLeftNotified = false;
        }

        public void OpenInviteOverlay()
        {
#if !DISABLESTEAMWORKS
            if (!SteamBootstrap.IsInitialized || CurrentLobbyId == 0)
            {
                Debug.LogWarning("[SteamLobbyManager] 활성 Steam 로비가 없어 초대 오버레이를 열 수 없습니다.");
                return;
            }

            SteamFriends.ActivateGameOverlayInviteDialog(new CSteamID(CurrentLobbyId));
#endif
        }

        private void ParseLaunchCommandLineOnce()
        {
            if (_launchArgsParsed) return;
            _launchArgsParsed = true;

            try
            {
                string[] args = Environment.GetCommandLineArgs();

                for (int i = 0; i < args.Length - 1; i++)
                {
                    if (string.Equals(args[i], "+connect_lobby", StringComparison.OrdinalIgnoreCase) &&
                        ulong.TryParse(args[i + 1], NumberStyles.None, CultureInfo.InvariantCulture, out ulong lobbyId) &&
                        lobbyId != 0)
                    {
                        PendingLaunchLobbyId = lobbyId;
                        Debug.Log($"[SteamLobbyManager] 실행 인자에서 +connect_lobby 감지: {lobbyId}");
                        break;
                    }
                }
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"[SteamLobbyManager] 커맨드라인 파싱 실패: {ex.Message}");
            }
        }

        private void DisposeCallbacks()
        {
#if !DISABLESTEAMWORKS
            _inviteCallback?.Dispose();
            _inviteCallback = null;

            _lobbyChatUpdateCallback?.Dispose();
            _lobbyChatUpdateCallback = null;

            _lobbyDataUpdateCallback?.Dispose();
            _lobbyDataUpdateCallback = null;
#endif
        }

#if !DISABLESTEAMWORKS
        private static SteamLobbyInfo ReadLobbyInfo(CSteamID lobbyId)
        {
            string hostStr = SteamMatchmaking.GetLobbyData(lobbyId, KeyHostSteamId);
            ulong.TryParse(hostStr, NumberStyles.None, CultureInfo.InvariantCulture, out ulong hostSteamId);
            string isPublicStr = SteamMatchmaking.GetLobbyData(lobbyId, KeyIsPublic);

            string lobbyIdStr = lobbyId.m_SteamID.ToString(CultureInfo.InvariantCulture);

            return new SteamLobbyInfo
            {
                LobbyId = lobbyId.m_SteamID,
                HostSteamId = hostSteamId,
                RoomId = lobbyIdStr,
                RoomName = SteamMatchmaking.GetLobbyData(lobbyId, KeyRoomName) ?? string.Empty,
                IsPublic = isPublicStr != "0",
                HasPassword = SteamMatchmaking.GetLobbyData(lobbyId, KeyHasPassword) == "1",
                State = SteamMatchmaking.GetLobbyData(lobbyId, KeyState) ?? string.Empty,
                MemberCount = SteamMatchmaking.GetNumLobbyMembers(lobbyId),
                MaxMembers = SteamMatchmaking.GetLobbyMemberLimit(lobbyId),
            };
        }

        private void HandleGameLobbyJoinRequested(GameLobbyJoinRequested_t callback)
        {
            ulong lobbyId = callback.m_steamIDLobby.m_SteamID;
            if (lobbyId == 0) return;

            Debug.Log($"[SteamLobbyManager] 친구 초대 로비 참가 요청 수신: {lobbyId}");
            PendingLaunchLobbyId = lobbyId;
            OnInviteLobbyJoinRequested?.Invoke(lobbyId);
        }

        private void HandleLobbyChatUpdate(LobbyChatUpdate_t callback)
        {
            if (IsLobbyHost || CurrentLobbyId == 0 || callback.m_ulSteamIDLobby != CurrentLobbyId) return;
            if (OriginalHostSteamId == 0 || _hostLeftNotified) return;

            EChatMemberStateChange change = (EChatMemberStateChange)callback.m_rgfChatMemberStateChange;
            bool userExited =
                (change & (EChatMemberStateChange.k_EChatMemberStateChangeLeft
                           | EChatMemberStateChange.k_EChatMemberStateChangeDisconnected
                           | EChatMemberStateChange.k_EChatMemberStateChangeKicked
                           | EChatMemberStateChange.k_EChatMemberStateChangeBanned)) != 0;

            bool hostLeft = callback.m_ulSteamIDUserChanged == OriginalHostSteamId && userExited;
            bool ownerMigrated = SteamMatchmaking.GetLobbyOwner(new CSteamID(CurrentLobbyId)).m_SteamID != OriginalHostSteamId;

            if (hostLeft || ownerMigrated)
            {
                NotifyOriginalHostLeftOnce("호스트가 게임을 종료했습니다.");
            }
        }

        private void HandleLobbyDataUpdate(LobbyDataUpdate_t callback)
        {
            if (IsLobbyHost || CurrentLobbyId == 0 || callback.m_ulSteamIDLobby != CurrentLobbyId) return;
            if (OriginalHostSteamId == 0 || _hostLeftNotified) return;

            string state = SteamMatchmaking.GetLobbyData(new CSteamID(CurrentLobbyId), KeyState);
            if (state == StateClosing)
            {
                NotifyOriginalHostLeftOnce("호스트가 로비를 종료했습니다.");
            }
        }

        private void NotifyOriginalHostLeftOnce(string reason)
        {
            if (_hostLeftNotified) return;
            _hostLeftNotified = true;

            Debug.LogWarning($"[SteamLobbyManager] 원래 호스트 퇴장 감지 (host={OriginalHostSteamId}): {reason}");
            OnOriginalHostLeft?.Invoke(OriginalHostSteamId, reason);
        }

        private static async Task<T> WaitWithTimeoutAsync<T>(Task<T> task, int timeoutMs, CancellationToken ct)
        {
            using CancellationTokenSource timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(timeoutMs);

            Task delayTask = Task.Delay(Timeout.Infinite, timeoutCts.Token);
            Task completed = await Task.WhenAny(task, delayTask);

            if (completed != task)
            {
                ct.ThrowIfCancellationRequested();
                throw new TimeoutException($"Steam 로비 요청 시간 초과 ({timeoutMs}ms)");
            }

            return await task;
        }
#endif
    }
}
