using Protocol;
using Server;
using System;
using System.Collections;
using System.Collections.Generic;
using MemoryPack;
using UnityEngine;
using Cysharp.Threading.Tasks;

public sealed class MapObjNetworkRouter : MonoBehaviour
{
    private const float PositionMatchTolerance = 0.01f;

    [SerializeField] private List<MapObjInteraction> mapInteractions = new();

    private readonly Queue<MapObjInteraction> registerQueue = new();
    private readonly List<MapObjInteraction> registerTargets = new();
    private readonly Dictionary<long, MapObjInteraction> mapObjects = new();

    private MapObjInteraction currentRegisterTarget;
    [SerializeField] private LeaveRoomTriggerInteraction leaveRoomTrigger;
    private RoomHudSession roomSession;
    
    private Coroutine subscribeRoutine;
    private bool isSubscribed;

    private bool isRegisterar;
    public bool IsRegistrar => isRegisterar;
    internal bool IsRoomTriggerReady => leaveRoomTrigger == null || leaveRoomTrigger.IsRegistered;

    public void ResetStageRegistration()
    {
        registerQueue.Clear();
        registerTargets.Clear();
        mapObjects.Clear();
        currentRegisterTarget = null;
        foreach (MapObjInteraction target in FindObjectsByType<MapObjInteraction>(FindObjectsInactive.Include, FindObjectsSortMode.None))
            if (target is not LeaveRoomTriggerInteraction) target.SetNetworkId(0);
    }

    #region Unity Callbacks

    private void OnEnable()
    {
        DoorController.DoorOpened += OnDoorOpened;
        roomSession = RoomHudSession.Instance;
        roomSession.RoomJoined += ClearLeaveRoomTrigger;
        roomSession.RoomLeft += ClearLeaveRoomTrigger;
        roomSession.Changed += RefreshLeaveRoomTriggerVisibility;
        RefreshLeaveRoomTriggerVisibility();
        subscribeRoutine = StartCoroutine(SubscribeWhenReady());
    }

    private void OnDisable()
    {
        DoorController.DoorOpened -= OnDoorOpened;
        if (roomSession != null)
        {
            roomSession.RoomJoined -= ClearLeaveRoomTrigger;
            roomSession.RoomLeft -= ClearLeaveRoomTrigger;
            roomSession.Changed -= RefreshLeaveRoomTriggerVisibility;
        }
        ClearLeaveRoomTrigger();
        roomSession = null;

        if (subscribeRoutine != null)
        {
            StopCoroutine(subscribeRoutine);
            subscribeRoutine = null;
        }

        if (!isSubscribed || ServerManager.Instance == null) return;

        ServerManager.Instance.UnRegisterHandler(PacketId.S_ToolRegister);
        ServerManager.Instance.UnRegisterHandler(PacketId.S_ToolPlayerEnter);
        ServerManager.Instance.UnRegisterHandler(PacketId.S_PotEject);
        ServerManager.Instance.UnRegisterHandler(PacketId.S_PotCookComplete);
        ServerManager.Instance.UnRegisterHandler(PacketId.S_JumpPadEvent);
        ServerManager.Instance.UnRegisterHandler(PacketId.S_TrashCanEject);
        ServerManager.Instance.UnRegisterHandler(PacketId.S_CookingSubmitEject);
        ServerManager.Instance.UnRegisterHandler(PacketId.S_ToolPlayerExit);
        ServerManager.Instance.UnRegisterHandler(PacketId.S_LeaveRoomTriggerState);
        isSubscribed = false;
    }

    #endregion

    private IEnumerator SubscribeWhenReady()
    {
        yield return new WaitUntil(() => ServerManager.Instance != null);
        ServerManager.Instance.RegisterHandler(PacketId.S_ToolRegister, OnToolRegistered);
        ServerManager.Instance.RegisterHandler(PacketId.S_ToolPlayerEnter, OnPotPlayerEntered);
        ServerManager.Instance.RegisterHandler(PacketId.S_PotEject, OnPotEjected);
        ServerManager.Instance.RegisterHandler(PacketId.S_PotCookComplete, OnPotCookCompleted);
        ServerManager.Instance.RegisterHandler(PacketId.S_JumpPadEvent, OnJumpPadEvent);
        ServerManager.Instance.RegisterHandler(PacketId.S_TrashCanEject, OnTrashCanEjected);
        ServerManager.Instance.RegisterHandler(PacketId.S_CookingSubmitEject, OnCookingSubmitEjected);
        ServerManager.Instance.RegisterHandler(PacketId.S_ToolPlayerExit, OnToolPlayerExited);
        ServerManager.Instance.RegisterHandler(PacketId.S_LeaveRoomTriggerState, OnLeaveRoomTriggerState);
        isSubscribed = true;
        subscribeRoutine = null;
    }

    private void OnJumpPadEvent(ReadOnlyMemory<byte> data)
    {
        JumpPadEventPacket packet = PacketSerializer.Deserialize<JumpPadEventPacket>(data.Span);
        if (TryGetMapObject(packet.PadEntityId, out JumpAssist pad))
            pad.HandleJumpPadEvent(packet);
    }

    private void OnLeaveRoomTriggerState(ReadOnlyMemory<byte> data)
    {
        if (!roomSession.Lobby.IsInRoom) return;
        var packet = PacketSerializer.Deserialize<LeaveRoomTriggerStatePacket>(data.Span);
        if (packet.TriggerEntityId <= 0) return;

        if (!string.IsNullOrEmpty(packet.EjectedPlayerId) &&
            packet.EjectedPlayerId == roomSession.Lobby.LocalPlayerId)
        {
            RoomTitleReturn.RunAsync(serverAlreadyRemovedPlayer: true).Forget();
            return;
        }

        if (leaveRoomTrigger == null)
        {
            Debug.LogError("Assign the scene's ReturnToTitle object to the map router.", this);
            return;
        }
        leaveRoomTrigger.SetNetworkId(packet.TriggerEntityId);
        leaveRoomTrigger.ApplyState(packet.State, packet.RemainingMs);
        RefreshLeaveRoomTriggerVisibility();
    }

    private void RefreshLeaveRoomTriggerVisibility()
    {
        if (leaveRoomTrigger != null)
            leaveRoomTrigger.gameObject.SetActive(roomSession.Lobby.IsActive && leaveRoomTrigger.IsRegistered);
    }

    private void ClearLeaveRoomTrigger()
    {
        if (leaveRoomTrigger == null) return;
        leaveRoomTrigger.SetNetworkId(0);
        leaveRoomTrigger.ApplyState(LeaveRoomTriggerState.Idle, 0);
        leaveRoomTrigger.gameObject.SetActive(false);
    }

    #region Map Object Getters

    public bool TryGetMapObject(long entityId, out MapObjInteraction mapObj)
    {
        if (leaveRoomTrigger != null && leaveRoomTrigger.IsRegistered && leaveRoomTrigger.NetworkId == entityId)
        {
            mapObj = leaveRoomTrigger;
            return true;
        }
        return mapObjects.TryGetValue(entityId, out mapObj);
    }

    public bool TryGetMapObject<T>(long entityId, out T obj) where T : MapObjInteraction
    {
        obj = null;

        if (!TryGetMapObject(entityId, out MapObjInteraction mapObj))
            return false;

        obj = mapObj as T;
        return obj != null;
    }
    #endregion

    #region Map Object Register
    private void OnDoorOpened(DoorId door)
    {
        if (door == DoorId.Kitchen)
            BeginRegister();
    }

    private void BeginRegister()
    {
        registerQueue.Clear();
        registerTargets.Clear();
        mapObjects.Clear();
        currentRegisterTarget = null;
        isRegisterar = IsRegisterOwner();

        HashSet<MapObjInteraction> targets = new();

        foreach (MapObjInteraction mapObj in mapInteractions)
        {
            if (mapObj != null)
                targets.Add(mapObj);
        }

        foreach (MapObjInteraction mapObj in FindObjectsByType<MapObjInteraction>(FindObjectsSortMode.None))
            targets.Add(mapObj);

        foreach (MapObjInteraction mapObj in targets)
        {
            if (mapObj is LeaveRoomTriggerInteraction) continue;
            mapObj.InitializeRouter(this);
            if (mapObj.IsRegistered)
            {
                mapObjects[mapObj.NetworkId] = mapObj;
                continue;
            }

            registerTargets.Add(mapObj);

            if (isRegisterar)
                registerQueue.Enqueue(mapObj);
        }

        if (isRegisterar)
            RegisterNext();
    }

    private bool IsRegisterOwner()
    {
        if (PlayerSpawnManager.Instance == null)
            return false;

        string ownerId = null;

        foreach (PlayerBrain player in PlayerSpawnManager.Instance.Players)
        {
            if (player == null || string.IsNullOrEmpty(player.PlayerId)) continue;

            if (ownerId == null || string.CompareOrdinal(player.PlayerId, ownerId) < 0)
                ownerId = player.PlayerId;
        }

        return ownerId != null && ownerId == PlayerSpawnManager.Instance.MyID;
    }

    private void RegisterNext()
    {
        if (registerQueue.Count == 0)
        {
            currentRegisterTarget = null;
            return;
        }

        currentRegisterTarget = registerQueue.Dequeue();

        ToolRegisterPacket packet = new()
        {
            EntityId = 0,
            ToolId = currentRegisterTarget.ToolId,
            Position = ProtocolTypeConverter.ToNumericsVector3(currentRegisterTarget.transform.position),
            Quaternion = ProtocolTypeConverter.ToNumericsQuaternion(currentRegisterTarget.transform.rotation)
        };

        _ = ServerManager.Instance.SendData(PacketSerializer.Serialize(packet));
    }

    private void OnToolRegistered(ReadOnlyMemory<byte> data)
    {
        ToolRegisterPacket packet = PacketSerializer.Deserialize<ToolRegisterPacket>(data.Span);
        MapObjInteraction target = FindRegisterTarget(packet);

        if (target == null)
        {
            Debug.LogWarning(
                $"Map object registration target not found. ToolId: {packet.ToolId}, Position: {packet.Position}");
            return;
        }

        target.SetNetworkId(packet.EntityId);
        mapObjects[packet.EntityId] = target;

        if (!isRegisterar || currentRegisterTarget != target) return;

        currentRegisterTarget = null;
        RegisterNext();
    }

    private MapObjInteraction FindRegisterTarget(ToolRegisterPacket packet)
    {
        Vector3 packetPosition = ProtocolTypeConverter.ToUnityVector3(packet.Position);
        float toleranceSqr = PositionMatchTolerance * PositionMatchTolerance;

        foreach (MapObjInteraction target in registerTargets)
        {
            if (target == null || target.IsRegistered) continue;
            if (target.ToolId != packet.ToolId) continue;
            if ((target.transform.position - packetPosition).sqrMagnitude > toleranceSqr) continue;

            return target;
        }

        return null;
    }
    #endregion

    #region Pot Packet Routing

    // 솥 플레이어 진입 패킷 전달
    private void OnPotPlayerEntered(ReadOnlyMemory<byte> data)
    {
        ToolPlayerEnterPacket packet = MemoryPackSerializer.Deserialize<ToolPlayerEnterPacket>(data.Span);
        if (TryGetMapObject(packet.ToolEntityId, out OvenInteraction oven))
        {
            oven.HandlePlayerEntryConfirmed(packet);
            return;
        }
        if (TryGetMapObject(packet.ToolEntityId, out TrashCanInteraction trashCan))
        {
            trashCan.HandlePlayerEnter(packet);
            return;
        }
        if (TryGetPotReceiver(packet.ToolEntityId, out IPotNetworkReceiver receiver))
            receiver.HandlePotPlayerEnter(packet);
    }

    // 솥 배출 패킷 전달
    private void OnPotEjected(ReadOnlyMemory<byte> data)
    {
        PotEjectPacket packet = MemoryPackSerializer.Deserialize<PotEjectPacket>(data.Span);
        if (TryGetPotReceiver(packet.PotEntityId, out IPotNetworkReceiver receiver))
            receiver.HandlePotEject(packet);
    }

    // 솥 조리 완료 패킷 전달
    private void OnPotCookCompleted(ReadOnlyMemory<byte> data)
    {
        PotCookCompletePacket packet = MemoryPackSerializer.Deserialize<PotCookCompletePacket>(data.Span);
        if (TryGetPotReceiver(packet.PotEntityId, out IPotNetworkReceiver receiver))
            receiver.HandlePotCookComplete(packet);
    }

    // 솥 네트워크 수신 대상 조회
    private bool TryGetPotReceiver(long potEntityId, out IPotNetworkReceiver receiver)
    {
        receiver = null;
        if (!TryGetMapObject(potEntityId, out PotInteraction pot)) return false;

        receiver = pot;
        return true;
    }

    #endregion

    private void OnTrashCanEjected(ReadOnlyMemory<byte> data)
    {
        TrashCanEjectPacket packet = PacketSerializer.Deserialize<TrashCanEjectPacket>(data.Span);
        if (TryGetMapObject(packet.TrashCanEntityId, out TrashCanInteraction trashCan))
            trashCan.HandleEject(packet);
    }

    private void OnCookingSubmitEjected(ReadOnlyMemory<byte> data)
    {
        CookingSubmitEjectPacket packet = PacketSerializer.Deserialize<CookingSubmitEjectPacket>(data.Span);
        if (TryGetMapObject(packet.CookingSubmitEntityId, out SubmitTriggerZone station))
            station.HandleEject(packet);
    }

    private void OnToolPlayerExited(ReadOnlyMemory<byte> data)
    {
        ToolPlayerExitPacket packet = PacketSerializer.Deserialize<ToolPlayerExitPacket>(data.Span);
        if (TryGetMapObject(packet.ToolEntityId, out TrashCanInteraction trashCan))
            trashCan.HandlePlayerExit(packet);
    }

}
