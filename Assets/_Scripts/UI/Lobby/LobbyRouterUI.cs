using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading;
using Cysharp.Threading.Tasks;
using MemoryPack;
using Protocol;
using Server;
using TMPro;
using UI.Slot;
using UnityEngine;
using UnityEngine.SceneManagement;
using UnityEngine.UI;
using Wcc.P2P;

public class LobbyRouterUI : SlotHandlerUIBase<LobbySlotData, LobbySlot>
{
    [SerializeField] private Sprite _privateSprite;
    [SerializeField] private float _refreshDelay = 5f;

    [Header("External UIs")]
    [SerializeField] private Chat _chat;

    [Header("Sub UIs")]
    [SerializeField] private Button _refreshButton;
    [SerializeField] private PasswordInput _passwordInput;
    [SerializeField] private GameObject _emptyState;

    private ServerManager registeredServer;

    private PacketId _getRoomID => PacketId.S_GetRoom;
    private PacketId _joinRoomID => PacketId.S_JoinRoom;
    private float _lastRefreshTime = float.NegativeInfinity;
    private bool _isRefreshing;
    private bool _isJoining;

    private static readonly TimeSpan InitialRoomListTimeout = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan RoomAdmissionTimeout = TimeSpan.FromSeconds(60);

    private readonly UniTaskCompletionSource initialListReady = new();
    private UniTaskCompletionSource<bool> admissionResponse;
    private UniTask roleReady;
    internal bool IsAdmitting => admissionResponse != null;

    private void OnEnable()
    {
        registeredServer = ServerManager.Instance;
        if (registeredServer != null)
        {
            registeredServer.RegisterHandler(_getRoomID, InitLobby);
            registeredServer.RegisterHandler(_joinRoomID, JoinRoom);
        }

        _refreshButton.onClick.AddListener(RefreshLobby);
        if (_passwordInput != null) _passwordInput.OnButtonClicked += SendJoinRoomPacket;

        if (registeredServer != null && registeredServer.TransportMode == NetworkTransportMode.SteamP2P)
        {
            // SteamLobbyManager가 콜백을 즉시 등록할 수 있도록 SteamBootstrap을 먼저 초기화한다
            SteamBootstrap.EnsureInitialized();
            SteamLobbyManager lobbyManager = SteamLobbyManager.EnsureCreated();
            lobbyManager.EnsureCallbacksRegistered();
            lobbyManager.OnInviteLobbyJoinRequested += HandleInviteLobbyJoinRequested;

            if (lobbyManager.TryConsumePendingLaunchLobbyId(out ulong pendingLobbyId))
            {
                JoinInvitedSteamLobbyAsync(pendingLobbyId).Forget();
            }
        }

        RefreshLobbyInternal(force: true);
    }

    private void OnDisable()
    {
        RoleSelectionUI.CompleteAdmission(false);
        if (registeredServer != null)
        {
            registeredServer.UnRegisterHandler(_getRoomID);
            registeredServer.UnRegisterHandler(_joinRoomID);
        }

        registeredServer = null;
        _refreshButton.onClick.RemoveListener(RefreshLobby);
        if (_passwordInput != null) _passwordInput.OnButtonClicked -= SendJoinRoomPacket;

        if (SteamLobbyManager.Instance != null)
        {
            SteamLobbyManager.Instance.OnInviteLobbyJoinRequested -= HandleInviteLobbyJoinRequested;
        }
    }

    public void ReturnToTitle()
    {
        ServerManager.Instance?.StopSessionAndHost();
        SceneManager.LoadScene("TitleScene");
    }

    /// <summary>
    /// Steam 친구 초대 오버레이를 연다 (SteamP2P 모드에서 활성 로비가 있을 때 동작).
    /// </summary>
    public void OpenSteamInviteOverlay()
    {
        SteamLobbyManager.Instance?.OpenInviteOverlay();
    }

    public void RefreshLobby()
    {
        RefreshLobbyInternal(force: false);
    }

    private void RefreshLobbyInternal(bool force)
    {
        ServerManager server = ServerManager.Instance;
        if (server == null)
        {
            SetData(Array.Empty<LobbySlotData>());
            return;
        }

        float curTime = Time.realtimeSinceStartup;
        // LocalDevTcp 개발 테스트 시에는 5초 쿨다운으로 새로고침 클릭이 무시되지 않도록 0.5초로 단축한다
        float effectiveDelay = server.TransportMode == NetworkTransportMode.LocalDevTcp ? 0.5f : _refreshDelay;

        if (!force && curTime - _lastRefreshTime < effectiveDelay) return;
        if (_isRefreshing) return;

        _lastRefreshTime = curTime;

        Debug.Log($"[LobbyRouterUI] 방 목록 새로고침 (mode={server.TransportMode}, localTarget={server.LocalTcpHost}:{server.LocalTcpPort})");

        if (server.TransportMode == NetworkTransportMode.SteamP2P)
        {
            RefreshSteamLobbiesAsync().Forget();
        }
        else
        {
            RefreshLocalDevHostAsync().Forget();
        }
    }

    private async UniTaskVoid RefreshSteamLobbiesAsync()
    {
        _isRefreshing = true;

        try
        {
            SteamBootstrap.EnsureInitialized();
            SteamLobbyManager lobbyManager = SteamLobbyManager.EnsureCreated();
            List<SteamLobbyInfo> lobbies = await lobbyManager.RequestLobbyListAsync();

            if (this == null || !isActiveAndEnabled) return;

            List<LobbySlotData> slotDatas = new(lobbies.Count);

            for (int i = 0; i < lobbies.Count; i++)
            {
                SteamLobbyInfo info = lobbies[i];
                if (info.LobbyId == 0) continue;

                // SteamP2P에서는 Steam LobbyId 문자열이 곧 RoomId다
                string roomId = info.LobbyId.ToString(CultureInfo.InvariantCulture);

                string displayName = string.IsNullOrWhiteSpace(info.RoomName) ? "Host Room" : info.RoomName;
                displayName = $"{displayName} ({info.MemberCount}/{info.MaxMembers})";

                slotDatas.Add(new LobbySlotData
                {
                    RoomData = new RoomData
                    {
                        Id = roomId,
                        Name = displayName,
                        BIsPrivate = info.HasPassword,
                    },
                    Sprite = _privateSprite,
                });
            }

            SetData(slotDatas);

            Debug.Log($"[LobbyRouterUI] Steam 로비 조회 완료: {slotDatas.Count}개");
            if (slotDatas.Count == 0)
            {
                Debug.Log("[LobbyRouterUI] 참고: 1PC 동일 Steam 계정에서는 자신이 만든 Steam 로비가 목록에 표시되지 않습니다. 1PC 테스트는 Tools > WCC > Transport Mode > LocalDevTcp를 사용하세요.");
            }
        }
        catch (Exception ex)
        {
            Debug.LogWarning($"[LobbyRouterUI] Steam 로비 목록 조회 실패: {ex.Message}");
            if (this != null && isActiveAndEnabled)
            {
                SetData(Array.Empty<LobbySlotData>());
            }
        }
        finally
        {
            _isRefreshing = false;
        }
    }

    private async UniTaskVoid RefreshLocalDevHostAsync()
    {
        _isRefreshing = true;

        try
        {
            ServerManager server = ServerManager.Instance;
            if (server == null) return;

            if (server.IsHosting)
            {
                SetData(Array.Empty<LobbySlotData>());
                return;
            }

            bool connected = await server.ConnectLocalHostForLobbyQueryAsync();

            if (this == null || !isActiveAndEnabled) return;

            if (!connected)
            {
                SetData(Array.Empty<LobbySlotData>());
                return;
            }

            GetRoomPacket packet = new();
            await server.SendData(PacketSerializer.Serialize(packet));
        }
        catch (Exception ex)
        {
            Debug.LogWarning($"[LobbyRouterUI] 로컬 개발 호스트 조회 실패: {ex.Message}");
            if (this != null && isActiveAndEnabled)
            {
                SetData(Array.Empty<LobbySlotData>());
            }
        }
        finally
        {
            _isRefreshing = false;
        }
    }

    public void InitLobby(ReadOnlyMemory<byte> data)
    {
        var packet = MemoryPackSerializer.Deserialize<GetRoomPacket>(data.Span);
        List<LobbySlotData> slotDatas = new();

        foreach (var roomData in packet.RoomDatas)
        {
            LobbySlotData slotData = new()
            {
                RoomData = roomData,
                Sprite = _privateSprite,
            };

            slotDatas.Add(slotData);
        }

        Debug.Log($"[LobbyRouterUI] S_GetRoom 수신: {slotDatas.Count}개 방");
        SetData(slotDatas);
    }

    public override void SetData(IEnumerable<LobbySlotData> datas)
    {
        var rooms = new List<LobbySlotData>(datas);
        while (_slots.Count > rooms.Count)
        {
            int last = _slots.Count - 1;
            LobbySlot slot = _slots[last];
            _slots.RemoveAt(last);
            slot.gameObject.SetActive(false);
            Destroy(slot.gameObject);
        }
        while (_slots.Count < rooms.Count) CreateSlot();
        for (int i = 0; i < rooms.Count; i++) _slots[i].Init(rooms[i]);
        _dataContainer.SetData(rooms);
        initialListReady.TrySetResult();
        _pointedSlot = null;
        if (_emptyState != null) _emptyState.SetActive(rooms.Count == 0);
    }

    /// <summary>
    /// 방 ID(SteamP2P에서는 Steam LobbyId)로 공개/비공개 여부와 무관하게 입장을 요청한다.
    /// 비밀번호가 필요한 방이면 자동으로 PasswordInput 팝업을 열고, 비밀번호가 없으면 즉시 입장한다.
    /// </summary>
    public void JoinByRoomCode(string roomId, string password = "")
    {
        if (string.IsNullOrWhiteSpace(roomId) || _isJoining) return;

        JoinByRoomCodeFlowAsync(roomId, password).Forget();
    }

    private async UniTaskVoid JoinByRoomCodeFlowAsync(string roomIdInput, string password)
    {
        ServerManager server = ServerManager.Instance;
        if (server == null || _isJoining) return;

        _isJoining = true;

        try
        {
            RoomCodeJoinOutcome outcome = await server.FindRoomByCodeAsync(roomIdInput);

            if (this == null || !isActiveAndEnabled) return;

            if (outcome.Status != RoomCodeJoinStatus.Success)
            {
                Debug.LogWarning($"[LobbyRouterUI] 방 ID 조회 실패 (status={outcome.Status}): {outcome.ErrorMessage}");
                return;
            }

            if (outcome.HasPassword && string.IsNullOrEmpty(password))
            {
                if (_passwordInput != null)
                {
                    _passwordInput.InitInfo(outcome.RoomName, outcome.RoomId);
                }
                else
                {
                    Debug.LogWarning("[LobbyRouterUI] 비밀번호가 필요한 방이지만 PasswordInput UI가 없습니다.");
                }

                return;
            }

            // _isJoining 해제 후 SendJoinRoomPacket으로 위임해 RoleSelectionUI 흐름과 일관되게 처리한다
            _isJoining = false;
            SendJoinRoomPacket(outcome.RoomId, password ?? string.Empty);
        }
        catch (Exception ex)
        {
            Debug.LogWarning($"[LobbyRouterUI] 방 ID 입장 예외: {ex.Message}");
        }
        finally
        {
            _isJoining = false;
        }
    }

    private void SendJoinRoomPacket(string roomId, string password = "")
    {
        ServerManager server = ServerManager.Instance;
        if (server == null || _isJoining) return;

        if (server.TransportMode == NetworkTransportMode.SteamP2P)
        {
            if (!string.IsNullOrWhiteSpace(roomId) &&
                ulong.TryParse(roomId.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out ulong lobbyId) &&
                lobbyId != 0)
            {
                RoleSelectionUI.RequestAdmission(() => JoinSteamLobbyByIdAsync(lobbyId, password).Forget());
                return;
            }

            Debug.LogWarning($"[LobbyRouterUI] 유효하지 않은 Steam LobbyId: {roomId}");
            return;
        }

        RoleSelectionUI.RequestAdmission(() => JoinLocalDevRoomAsync(roomId, password).Forget());
    }

    /// <summary>
    /// 친구 초대(+connect_lobby / GameLobbyJoinRequested_t) 진입 처리:
    /// - PendingLaunchLobbyId를 즉시 소비해 재진입 루프를 방지한다.
    /// - 비밀번호 방이면 PasswordInput 모달을 열어 사용자 입력을 받는다.
    /// - 참가 실패 시 로비 목록을 갱신해 빈 화면에 머물지 않도록 한다.
    /// </summary>
    private async UniTaskVoid JoinInvitedSteamLobbyAsync(ulong lobbyId)
    {
        if (_isJoining) return;
        _isJoining = true;
        SteamLobbyManager.Instance?.ClearPendingLaunchLobbyId();

        try
        {
            await UniTask.WaitUntil(() => !LoadingTransition.IsActive,
                cancellationToken: this.GetCancellationTokenOnDestroy());
            var outcome = (Result: SteamJoinResult.Failed, LobbyInfo: (SteamLobbyInfo)null);
            bool joined = await RunAdmissionAsync(async token =>
            {
                outcome = await ServerManager.Instance.JoinSteamLobbyWithResultAsync(
                    lobbyId, string.Empty, promptIfPasswordRequired: true, token);
                return outcome.Result == SteamJoinResult.Success;
            });

            if (joined || this == null || !isActiveAndEnabled) return;
            if (outcome.Result == SteamJoinResult.PasswordRequired && outcome.LobbyInfo != null)
            {
                if (_passwordInput != null)
                {
                    string displayName = string.IsNullOrWhiteSpace(outcome.LobbyInfo.RoomName)
                        ? "Host Room"
                        : outcome.LobbyInfo.RoomName;
                    _passwordInput.InitInfo(displayName, lobbyId.ToString(CultureInfo.InvariantCulture));
                }
                else
                {
                    Debug.LogWarning("[LobbyRouterUI] 비밀번호가 필요한 초대 로비이지만 PasswordInput UI가 없습니다.");
                }
            }
            RefreshLobbyInternal(force: true);
        }
        catch (OperationCanceledException) when (this == null)
        {
        }
        catch (Exception exception)
        {
            Debug.LogException(exception);
        }
        finally
        {
            _isJoining = false;
        }
    }

    private async UniTaskVoid JoinSteamLobbyByIdAsync(ulong lobbyId, string password)
    {
        if (_isJoining) return;
        _isJoining = true;
        try
        {
            await RunAdmissionAsync(token =>
                ServerManager.Instance.JoinSteamLobbyAsync(lobbyId, password ?? string.Empty, token));
        }
        finally
        {
            _isJoining = false;
        }
    }

    private async UniTaskVoid JoinLocalDevRoomAsync(string roomId, string password)
    {
        if (_isJoining) return;
        _isJoining = true;
        try
        {
            await RunAdmissionAsync(async token =>
            {
                ServerManager server = ServerManager.Instance;
                if (server == null) return false;

                if (!server.IsConnected)
                    return await server.JoinLocalHostAsync(server.LocalTcpHost, server.LocalTcpPort,
                        roomId ?? string.Empty, password ?? string.Empty, token);

                JoinRoomPacket packet = new()
                {
                    RoomId = roomId ?? string.Empty,
                    RoomPassword = password ?? string.Empty,
                };
                await server.SendData(PacketSerializer.Serialize(packet));
                return true;
            });
        }
        finally
        {
            _isJoining = false;
        }
    }

    internal async UniTask WaitForInitialListAsync(CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        using var timer = deadline.CancelAfterSlim(InitialRoomListTimeout, DelayType.Realtime);
        try
        {
            await initialListReady.Task.AttachExternalCancellation(deadline.Token);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            Debug.LogWarning("[LobbyRouterUI] Initial room list timed out. Showing the empty list.", this);
            SetData(Array.Empty<LobbySlotData>());
        }
    }

    internal async UniTask<bool> RunAdmissionAsync(Func<CancellationToken, UniTask<bool>> send)
    {
        if (LoadingTransition.IsActive || IsAdmitting)
        {
            RoleSelectionUI.CompleteAdmission(false);
            return false;
        }

        bool ready = false;
        admissionResponse = new UniTaskCompletionSource<bool>();
        roleReady = UniTask.CompletedTask;

        try
        {
            await LoadingTransition.RunAsync(async () =>
            {
                using var deadline = new CancellationTokenSource();
                using var timer = deadline.CancelAfterSlim(RoomAdmissionTimeout, DelayType.Realtime);
                CancellationToken token = deadline.Token;
                try
                {
                    if (!await send(token)) return;
                    if (!await admissionResponse.Task.AttachExternalCancellation(token))
                    {
                        if (ServerManager.Instance != null && ServerManager.Instance.IsHosting)
                            ServerManager.Instance.StopSessionAndHost();
                        return;
                    }

                    await roleReady.AttachExternalCancellation(token);
                    var server = ServerManager.Instance;
                    var players = PlayerSpawnManager.Instance;
                    var world = FindFirstObjectByType<MapObjNetworkRouter>();
                    var playerRouter = FindFirstObjectByType<PlayerNetworkRouter>();
                    var room = RoomHudSession.Instance;
                    await UniTask.WaitUntil(() =>
                        server != null && server.IsConnected && server.IsEnterRoom &&
                        players != null && players.IsLocalPlayerReady &&
                        room.HasInitialRoomMoney &&
                        (world == null || world.IsRoomTriggerReady) &&
                        (playerRouter == null || !playerRouter.HasPendingCostume(players.MyID)) &&
                        RoomHudPresenter.Current != null && RoomHudPresenter.Current.IsRoomHudReady,
                        PlayerLoopTiming.LastPostLateUpdate, token);

                    if (_passwordInput != null) _passwordInput.gameObject.SetActive(false);
                    UIManager.Hide<LobbyRouterUI>();
                    ready = true;
                }
                catch (Exception exception)
                {
                    Debug.LogException(exception, this);
                    ServerManager server = ServerManager.Instance;
                    if (server != null && server.IsEnterRoom)
                        await RoomTitleReturn.RunAsync();
                    else
                        server?.StopSessionAndHost();
                }
            });
        }
        catch (Exception exception)
        {
            Debug.LogException(exception, this);
        }
        finally
        {
            if (!ready) RoleSelectionUI.CompleteAdmission(false);
            admissionResponse = null;
        }

        return ready;
    }
    private void HandleInviteLobbyJoinRequested(ulong lobbyId)
    {
        if (this == null || !isActiveAndEnabled) return;

        // 이미 수락된 초대가 PendingLaunchLobbyId에 남아 재진입 시 반복되지 않도록 즉시 소비한다
        SteamLobbyManager.Instance?.ClearPendingLaunchLobbyId();
        JoinInvitedSteamLobbyAsync(lobbyId).Forget();
    }

    private void JoinRoom(ReadOnlyMemory<byte> data)
    {
        var packet = MemoryPackSerializer.Deserialize<JoinRoomPacket>(data.Span);

        bool joined = packet.RoomId != "N" && packet.RoomId != "F";
        ushort roleBodySlot = RoleSelectionUI.CompleteAdmission(joined);

        if (!joined)
        {
            Debug.LogWarning($"[LobbyRouterUI] 방 참가 거절 (code={packet.RoomId})");

            // SteamP2P 게스트가 비밀번호 불일치/만원 등으로 거절되면 연결/로비를 정리해 재시도 가능 상태로 되돌린다
            ServerManager server = ServerManager.Instance;
            if (server != null && server.TransportMode == NetworkTransportMode.SteamP2P && !server.IsHosting)
            {
                server.StopSessionAndHost();
            }

            admissionResponse?.TrySetResult(false);
            return;
        }

        if (ServerManager.Instance != null)
        {
            ServerManager.Instance.IsEnterRoom = true;
            ServerManager.Instance.SetCurrentRoomId(packet.RoomId);
        }
        StageSelectionSession.Instance.OnRoomJoined();

        //_chat.gameObject.SetActive(true);

        PlayerSpawnManager.Instance.MyID = packet.PlayerId;

        SpawnPlayer(packet.PlayerId);
        if (roleBodySlot != 0 && PlayerSpawnManager.Instance.TryGetPlayer(packet.PlayerId, out PlayerBrain localPlayer))
        {
            UniTask role = RoleSelectionUI.ApplyAdmittedRole(localPlayer, roleBodySlot);
            if (IsAdmitting) roleReady = role;
            else role.Forget();
        }

        //방에 2명 이상일 때만 이거 실행하도록 하기.
        if (packet.PlayerCnt >= 2)
        {
            SpawnPlayer(packet.OtherPlayerId);
        }

        RoomHudSession.Instance.SetRoomInfo(packet.RoomId, packet.PlayerId, packet.OtherPlayerId);
        if (!IsAdmitting)
        {
            UIManager.Hide<LobbyRouterUI>();
            return;
        }
        admissionResponse.TrySetResult(true);
    }

    private void SpawnPlayer(string playerId)
    {
        if (PlayerSpawnManager.Instance.ContainsPlayer(playerId)) return;

        PlayerSpawnManager.Instance.SpawnPlayer(playerId);
    }

    #region Pointer Event

    public override void OnDoubleClick()
    {
        int index = GetPointedSlotIndex();
        if (index < 0 || index >= _dataContainer.Datas.Count) return;
        var roomData = _dataContainer.Datas[index];

        if (roomData.RoomData.BIsPrivate)
        {
            if (_passwordInput != null)
                _passwordInput.InitInfo(roomData.Name, roomData.RoomData.Id);
        }
        else
        {
            SendJoinRoomPacket(roomData.RoomData.Id);
        }
    }

    public override void OnLeftClick()
    {
    }

    public override void OnRightClick()
    {
    }

    public override void OnPointerIn()
    {
    }

    public override void OnPointerOut()
    {
    }

    #endregion
}
