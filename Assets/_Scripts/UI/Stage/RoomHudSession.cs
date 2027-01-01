using System;
using System.Text;
using Protocol;
using Server;
using UnityEngine;

// Persistent data receiver only. UIManager loads the HUD prefab independently.
public sealed class RoomHudSession : MonoBehaviour
{
    private static readonly Define.eStageCountStat[] trackedStageCounts =
    {
        Define.eStageCountStat.FellIntoPot,
        Define.eStageCountStat.FellIntoTrashCan,
        Define.eStageCountStat.HitBySquidInk,
        Define.eStageCountStat.ObjectThrown,
        Define.eStageCountStat.PlayerStunned,
        Define.eStageCountStat.IngredientBroken
    };

    private static RoomHudSession instance;
    private ServerManager server;
    private StageSelectionSession stages;
    private bool stageEndSoundPlayed;
    public RoomHudState State { get; } = new();
    internal bool HasInitialRoomMoney { get; private set; }
    public LobbyHudState Lobby { get; } = new();
    public StageLogCollector StageLogs { get; } = new();
    public int PendingMoneyPacketCount { get; private set; }
    public int? LastReceivedPendingMoney { get; private set; }
    public int? PendingMoneyBeforeLastPacket { get; private set; }
    public int? PendingMoneyAfterLastPacket { get; private set; }
    public double LastPendingMoneyReceivedAt { get; private set; }
    public bool LastPendingMoneyStageRunning { get; private set; }
    public event Action Changed;
    public event Action RoomJoined;
    public event Action RoomLeft;
    public event Action StageTimeEnded;
    public event Action LobbyMoveReceived;
    public event Action<StageSettlementData> SettlementRecorded;
    // The server broadcasts a pending snapshot for each rewarded submission.
    public event Action<int, int> PendingMoneyIncreased;

    public static RoomHudSession Instance
    {
        get
        {
            if (instance == null)
            {
                var owner = new GameObject(nameof(RoomHudSession));
                instance = owner.AddComponent<RoomHudSession>();
                DontDestroyOnLoad(owner);
            }
            instance.TryRegister();
            return instance;
        }
    }

    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.BeforeSceneLoad)]
    private static void Initialize() => _ = Instance;

    private void Awake()
    {
        if (instance != null && instance != this) { Destroy(gameObject); return; }
        instance = this;
    }

    private void OnEnable()
    {
        stages = StageSelectionSession.Instance;
        stages.Changed += OnStageChanged;
        stages.KitchenOpenedForStage += BeginStageLogs;
        stages.StageStopped += OnStageStopped;
        stages.StageResultReceived += OnStageResult;
        stages.LobbyMoveReceived += OnLobbyMove;
        DoorController.DoorOpened += OnDoorOpened;
        OnStageChanged();
    }

    private void Update()
    {
        if (server == null) TryRegister();
    }

    private void TryRegister()
    {
        if (server != null) return;
        server = FindFirstObjectByType<ServerManager>();
        if (server == null) return;
        server.RegisterHandler(PacketId.S_RoomMoney, OnRoomMoney);
        server.RegisterHandler(PacketId.S_RoomPendingMoney, OnRoomPendingMoney);
    }

    public void OnRoomJoined()
    {
        ResetRoom();
        SoundManager.GetOrCreate().PlayBgm(SoundId.GameBgm);
        RoomJoined?.Invoke();
        OnStageChanged();
    }

    public void OnRoomLeft()
    {
        RoleSelectionUI.ClearRoom();
        ResetRoom();
        SoundManager.GetOrCreate().PlayBgm(SoundId.MenuBgm);
        RoomLeft?.Invoke();
        Changed?.Invoke();
    }

    private void ResetRoom()
    {
        HasInitialRoomMoney = false;
        State.ResetRoom();
        StageLogs.Reset();
        stageEndSoundPlayed = false;
        PendingMoneyPacketCount = 0;
        LastReceivedPendingMoney = null;
        PendingMoneyBeforeLastPacket = null;
        PendingMoneyAfterLastPacket = null;
        LastPendingMoneyReceivedAt = 0;
        LastPendingMoneyStageRunning = false;
        Lobby.Reset();
    }

    public void NotifyLobbyReturned()
    {
        stages.NotifyLobbyReturned();
        Lobby.BeginLobby();
        Changed?.Invoke();
    }

    public void SetRoomInfo(string code, string localPlayerId, string otherPlayerId)
    {
        Lobby.Enter(code, localPlayerId, otherPlayerId);
        if (State.IsStageRunning) Lobby.BeginStage();
        Changed?.Invoke();
    }

    public void OnPlayerEntered(string id) { if (Lobby.AddPlayer(id)) Changed?.Invoke(); }
    public void OnPlayerLeft(string id) { if (Lobby.RemovePlayer(id)) Changed?.Invoke(); }
    public void SetDoorPlatePresence(DoorId door, string playerId, bool present)
    {
        if (door != DoorId.Kitchen) return;
        if (Lobby.SetPlayerOnDoorPlate(playerId, present, Time.unscaledTimeAsDouble)) Changed?.Invoke();
    }
    // Remote voice SDK callbacks should call this with the associated protocol player ID.
    public void SetPlayerSpeaking(string id, bool speaking) { if (Lobby.SetSpeaking(id, speaking)) Changed?.Invoke(); }

    private void OnDoorOpened(DoorId doorId)
    {
        if (doorId != DoorId.Lobby || !Lobby.IsInRoom || State.IsStageRunning) return;
        // Door animation alone no longer authorizes the post-stage lobby transition.
        if (State.HasActiveStage || State.LatestSettlement != null) return;
        Lobby.BeginLobby();
        Changed?.Invoke();
    }

    private void OnRoomMoney(ReadOnlyMemory<byte> bytes)
    {
        int total = PacketSerializer.Deserialize<RoomMoneyPacket>(bytes).Money;
        HasInitialRoomMoney = true;
        if (State.ApplyMoney(total)) Changed?.Invoke();
    }

    private void OnStageChanged()
    {
        bool wasRunning = State.IsStageRunning;
        State.ApplyStage(stages.SelectedStageId, stages.HasStageSelection, stages.IsStageRunning,
            Time.unscaledTimeAsDouble);
        if (!wasRunning && State.IsStageRunning)
        {
            stageEndSoundPlayed = false;
            SoundManager.GetOrCreate().Play(SoundId.StageStart);
        }
        if (State.IsStageRunning) Lobby.BeginStage();
        Changed?.Invoke();
    }

    private void BeginStageLogs()
    {
        if (Lobby.IsInRoom && !StageLogs.IsCollecting)
            StageLogs.BeginCollection(trackedStageCounts);
    }

    public void RecordStageCount(string playerId, Define.eStageCountStat stat)
    {
        if (!StageLogs.IsCollecting || string.IsNullOrEmpty(playerId)) return;
        if (PlayerSpawnManager.Instance != null && PlayerSpawnManager.Instance.IsMine(playerId))
            StageLogs.Increment(stat);
    }

    internal void ReportTitleStat(TitleStatType type, float amount)
    {
        if (!StageLogs.IsCollecting || !float.IsFinite(amount) || amount <= 0f) return;
        ServerManager connection = ServerManager.Instance;
        if (connection == null || !connection.IsConnected) return;

        if (type == TitleStatType.CarrotFlightDistance)
            StageLogs.AddCarrotFlightDistance(amount);
        else if (type == TitleStatType.IngredientBreakCount)
            StageLogs.Increment(Define.eStageCountStat.IngredientBroken);

        // The server accumulates deltas, so each observation is sent only once.
        _ = connection.SendData(PacketSerializer.Serialize(new TitleStatReportPacket
        {
            StatType = type,
            Amount = amount
        }));
    }

    private void OnRoomPendingMoney(ReadOnlyMemory<byte> bytes)
    {
        int total = PacketSerializer.Deserialize<RoomPendingMoneyPacket>(bytes).Money;
        PendingMoneyBeforeLastPacket = State.HasPendingMoney ? State.PendingMoney : (int?)null;
        LastReceivedPendingMoney = total;
        LastPendingMoneyReceivedAt = Time.unscaledTimeAsDouble;
        LastPendingMoneyStageRunning = State.IsStageRunning;
        PendingMoneyPacketCount++;
        bool changed = State.ApplyPendingMoney(total);
        PendingMoneyAfterLastPacket = State.HasPendingMoney ? State.PendingMoney : (int?)null;
        Debug.Log($"[Money Pending] received={total}, displayed={State.PendingMoney}, stageRunning={State.IsStageRunning}, changed={changed}", this);
        if (changed) Changed?.Invoke();
        if (changed && PendingMoneyBeforeLastPacket.HasValue && total > PendingMoneyBeforeLastPacket.Value)
            PendingMoneyIncreased?.Invoke(total - PendingMoneyBeforeLastPacket.Value, total);
    }

    private void OnStageStopped(StageStopPacket packet)
    {
        if (!State.ApplyStageTimeEnded()) return;
        PlayerSpawnManager players = PlayerSpawnManager.Instance;
        if (players != null && !string.IsNullOrEmpty(players.MyID) &&
            players.TryGetPlayer(players.MyID, out PlayerBrain player) && player != null)
            player.Rocket?.FlushTitleFlightDistance();
        StageLogs.EndCollection();
        PlayStageEndSound(SoundId.StageTimeUp);
        StageTimeEnded?.Invoke();
        Changed?.Invoke();
    }

    private void OnLobbyMove() => LobbyMoveReceived?.Invoke();

    private void OnStageResult(StageResultPacket packet)
    {
        int? goal = null;
        DataManager data = DataManager.Instance;
        if (data != null && data.IsDataLoaded)
            foreach (Stage stage in data.GetStage().GetAll())
                if (stage != null && stage.stageNum == State.StageNumber) { goal = stage.goal; break; }
        if (!State.ApplyStageSettlement(packet.PendingMoney, packet.Money, packet.IsSuccess, goal, packet.Titles)) return;
        StageLogs.EndCollection();
        LogLocalStageStats(State.LatestSettlement);
        stages.PreviewNextStage(State.LatestSettlement);
        PlayStageEndSound(packet.IsSuccess ? SoundId.StageSuccess : SoundId.StageFailure);
        Changed?.Invoke();
        SettlementRecorded?.Invoke(State.LatestSettlement);
    }

    private void LogLocalStageStats(StageSettlementData settlement)
    {
        var counts = StageLogs.CopyCounts();
        var log = new StringBuilder(
            $"[Stage Logs] 로컬 플레이어 | 스테이지 {settlement.StageNumber} | 회차 {settlement.RunNumber}");

        foreach (Define.eStageCountStat stat in trackedStageCounts)
        {
            log.AppendLine().Append(stat).Append(": ");
            if (counts.TryGetValue(stat, out int count))
                log.Append(count).Append("회");
            else
                log.Append("미수집");
        }

        log.AppendLine().Append("KitchenDistance: ");
        if (StageLogs.HasKitchenDistanceMeasurement)
            log.Append($"{StageLogs.KitchenDistanceMeters:F2} m");
        else
            log.Append("미수집");
        log.AppendLine().Append("CarrotFlightDistance: ")
            .Append(StageLogs.CarrotFlightDistanceMeters.ToString("F2")).Append(" m");

        Debug.Log(log.ToString(), this);
    }

    // Time-up and settlement can arrive together and share one finish clip.
    private void PlayStageEndSound(SoundId sound)
    {
        if (stageEndSoundPlayed) return;
        stageEndSoundPlayed = true;
        SoundManager.GetOrCreate().Play(sound);
    }

    private void OnDisable()
    {
        if (stages != null)
        {
            stages.Changed -= OnStageChanged;
            stages.KitchenOpenedForStage -= BeginStageLogs;
            stages.StageStopped -= OnStageStopped;
            stages.StageResultReceived -= OnStageResult;
            stages.LobbyMoveReceived -= OnLobbyMove;
        }
        DoorController.DoorOpened -= OnDoorOpened;
        if (server != null)
        {
            server.UnRegisterHandler(PacketId.S_RoomMoney);
            server.UnRegisterHandler(PacketId.S_RoomPendingMoney);
        }
        server = null;
    }

    private void OnDestroy()
    {
        if (instance == this) instance = null;
    }
}
