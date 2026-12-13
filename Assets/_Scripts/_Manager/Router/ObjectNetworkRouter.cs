using MemoryPack;
using Protocol;
using Server;
using System;
using System.Collections;
using System.Collections.Generic;
using UnityEngine;

public class ObjectNetworkRouter : MonoBehaviour
{
    private const int TrashIngredientId = 99999;

    public Dictionary<long, CatchableObj> catchableDics = new();
    private readonly Dictionary<long, long> pendingParentChanges = new();
    private readonly Dictionary<long, EntityPickupPacket> pendingIngredientSpawns = new();
    private readonly Dictionary<long, IEntityThrowParentReceiver> detachedThrowParents = new();
    private readonly Dictionary<long, long> containerEjections = new();

    [SerializeField] private MapObjNetworkRouter mapObjRouter;

    private Coroutine subscribeRoutine;
    private bool isSubscribed;

    #region Unity Callbacks
    private void Awake()
    {
        if (mapObjRouter == null)
            mapObjRouter = GetComponent<MapObjNetworkRouter>();
    }

    private void OnEnable()
    {
        subscribeRoutine = StartCoroutine(SubscribeWhenReady());
    }

    private void OnDisable()
    {
        containerEjections.Clear();
        detachedThrowParents.Clear();
        if (subscribeRoutine != null)
        {
            StopCoroutine(subscribeRoutine);
            subscribeRoutine = null;
        }

        if (!isSubscribed || ServerManager.Instance == null) return;

        ServerManager.Instance.Router.OnEntityParentChanged -= HandleEntityParentChanged;
        ServerManager.Instance.Router.OnEntityDestroyed -= HandleEntityDestroyed;
        ServerManager.Instance.Router.OnCookProcessChanged -= HandleCookProcessChanged;
        ServerManager.Instance.UnRegisterHandler(PacketId.S_EntityThrow);
        ServerManager.Instance.UnRegisterHandler(PacketId.S_EntityDestroy);
        ServerManager.Instance.UnRegisterHandler(PacketId.S_ToolSpawn);
        ServerManager.Instance.UnRegisterHandler(PacketId.S_PanEject);
        ServerManager.Instance.UnRegisterHandler(PacketId.S_IngredientDistanceRequest);
        ServerManager.Instance.UnRegisterHandler(PacketId.S_IngredientCorn);
        ServerManager.Instance.UnRegisterHandler(PacketId.S_IngredientCornStart);
        ServerManager.Instance.UnRegisterHandler(PacketId.S_IngredientSquid);
        ServerManager.Instance.UnRegisterHandler(PacketId.S_IngredientActivation);
        isSubscribed = false;
    }

    #endregion

    /// <summary>Clears client entity state after the server confirms the round reset.</summary>
    public void ResetClientStage()
    {
        var ids = new List<long>(catchableDics.Keys);
        foreach (long id in ids) RemoveAndRelease(id);
        catchableDics.Clear();
        pendingParentChanges.Clear();
        pendingIngredientSpawns.Clear();
        detachedThrowParents.Clear();
        containerEjections.Clear();
        IngredientEgg.ResetPanTransfers();
    }

    private IEnumerator SubscribeWhenReady()
    {
        // Packet ownership
        yield return new WaitUntil(() => ServerManager.Instance != null);

        if (mapObjRouter == null)
            mapObjRouter = FindFirstObjectByType<MapObjNetworkRouter>();

        ServerManager.Instance.Router.OnEntityParentChanged += HandleEntityParentChanged;
        ServerManager.Instance.Router.OnEntityDestroyed += HandleEntityDestroyed;
        ServerManager.Instance.Router.OnCookProcessChanged += HandleCookProcessChanged;
        ServerManager.Instance.RegisterHandler(PacketId.S_EntityThrow, HandleEntityThrow);
        ServerManager.Instance.RegisterHandler(PacketId.S_EntityDestroy, HandleEntityDestroy);
        ServerManager.Instance.RegisterHandler(PacketId.S_ToolSpawn, HandleToolSpawn);
        ServerManager.Instance.RegisterHandler(PacketId.S_PanEject, HandlePanEject);
        ServerManager.Instance.RegisterHandler(PacketId.S_IngredientDistanceRequest, HandleIngredientDistanceRequest);
        ServerManager.Instance.RegisterHandler(PacketId.S_IngredientCorn, HandleIngredientCorn);
        ServerManager.Instance.RegisterHandler(PacketId.S_IngredientCornStart, HandleIngredientCornStart);
        ServerManager.Instance.RegisterHandler(PacketId.S_IngredientSquid, HandleIngredientSquid);
        ServerManager.Instance.RegisterHandler(PacketId.S_IngredientActivation, HandleIngredientActivation);
        isSubscribed = true;
        subscribeRoutine = null;
    }

    private void HandleIngredientDistanceRequest(ReadOnlyMemory<byte> data)
    {
        IngredientDistanceRequestPacket request = PacketSerializer.Deserialize<IngredientDistanceRequestPacket>(data.Span);
        PlayerSpawnManager spawnManager = PlayerSpawnManager.Instance;
        float distance = float.MaxValue;
        if (spawnManager != null && !string.IsNullOrEmpty(spawnManager.MyID) &&
            spawnManager.TryGetPlayer(spawnManager.MyID, out PlayerBrain player) && player != null &&
            catchableDics.TryGetValue(request.EntityId, out CatchableObj ingredient) && ingredient != null &&
            ingredient.gameObject.activeInHierarchy)
        {
            distance = Vector3.Distance(player.PhysicsPos, ingredient.transform.position);
        }
        else
        {
            // Reply even if an entity has disappeared; the server excludes this measurement.
            Debug.LogWarning($"Ingredient distance unavailable. EntityId: {request.EntityId}");
        }

        IngredientDistanceResponsePacket response = new()
        {
            EntityId = request.EntityId,
            Distance = distance
        };
        _ = ServerManager.Instance.SendData(PacketSerializer.Serialize(response));
    }

    private void HandleIngredientCornStart(ReadOnlyMemory<byte> data)
    {
        IngredientCornExplodeStartPacket packet = PacketSerializer.Deserialize<IngredientCornExplodeStartPacket>(data);
        if (catchableDics.TryGetValue(packet.EntityId, out CatchableObj catchable) && catchable != null &&
            catchable.TryGetComponent(out IngredientCorn corn))
            corn.HandleServerExplosionStart(packet);
    }

    private void HandleIngredientCorn(ReadOnlyMemory<byte> data)
    {
        IngredientCornPacket packet = PacketSerializer.Deserialize<IngredientCornPacket>(data);
        if (catchableDics.TryGetValue(packet.EntityId, out CatchableObj catchable) && catchable != null &&
            catchable.TryGetComponent(out IngredientCorn corn) && corn.IsTraitAvailable)
        {
            // Run the blast before returning the source to its pool. The server keeps this ID.
            corn.HandleServerExplosion(packet);
            TryReplaceCornWithPopcorn(catchable);
        }
    }

    private void HandleIngredientActivation(ReadOnlyMemory<byte> data)
    {
        IngredientActivationPacket packet = PacketSerializer.Deserialize<IngredientActivationPacket>(data);
        if (catchableDics.TryGetValue(packet.EntityId, out CatchableObj ingredient) && ingredient != null &&
            ingredient.TryGetComponent(out IngredientNalchi nalchi))
            nalchi.ApplyServerActivation(packet);
    }

    private void HandleIngredientSquid(ReadOnlyMemory<byte> data)
    {
        IngredientSquidPacket packet = PacketSerializer.Deserialize<IngredientSquidPacket>(data.Span);
        if (packet.PlayerIds == null || packet.BlindDurationMs <= 0) return;

        // Ignore queued ink after the source has been prepared or despawned.
        if (!catchableDics.TryGetValue(packet.EntityId, out CatchableObj source) || source == null ||
            !source.TryGetComponent(out IngredientSquid squid) || !squid.IsTraitAvailable) return;

        PlayerSpawnManager spawnManager = PlayerSpawnManager.Instance;
        if (spawnManager == null) return;

        float duration = packet.BlindDurationMs / 1000f;
        bool recordedLocalHit = false;
        foreach (string playerId in packet.PlayerIds)
        {
            if (string.IsNullOrEmpty(playerId) ||
                !spawnManager.TryGetPlayer(playerId, out PlayerBrain player) || player == null) continue;
            player.EffectController.ApplyBlind(duration);
            if (!recordedLocalHit && spawnManager.IsMine(playerId))
            {
                RoomHudSession.Instance.RecordStageCount(playerId, Define.eStageCountStat.HitBySquidInk);
                recordedLocalHit = true;
            }
        }
    }

    private bool TryReplaceCornWithPopcorn(CatchableObj source)
    {
        long entityId = source.NetworkId;
        if (!catchableDics.TryGetValue(entityId, out CatchableObj registered) || registered != source)
            return false;

        Ingredient data = DataManager.Instance?.GetIngredient().GetData((int)Define.eIngredient.Popcorn);
        ObjectPoolManager pool = ObjectPoolManager.Instance;
        if (data == null || pool == null)
        {
            Debug.LogError($"[Corn Replace] Popcorn data/pool unavailable. EntityId={entityId}");
            return false;
        }

        // Prepare a normal ingredient before touching the live corn, so a failed spawn leaves it intact.
        Vector3 position = source.transform.position;
        Quaternion rotation = source.transform.rotation;
        GameObject go = pool.Pop(data.prefabName, position, rotation,
            out CatchableObj popcorn, out IngredientReaction reaction);
        if (go == null || popcorn == null)
        {
            if (go != null) pool.Push(go);
            Debug.LogError($"[Corn Replace] Popcorn prefab unavailable. EntityId={entityId}");
            return false;
        }
        FoodRecipeIdentity.Initialize(popcorn, data, null);
        reaction?.ResetForPool();

        long parentEntityId = source.ParentEntityId;
        PlayerBrain holder = source.Holder;
        Vector3 velocity = Vector3.zero;
        Vector3 angularVelocity = Vector3.zero;
        if (source.TryGetComponent(out Rigidbody sourceBody) && !sourceBody.isKinematic)
        {
            velocity = sourceBody.linearVelocity;
            angularVelocity = sourceBody.angularVelocity;
        }

        // This is a local presentation replacement, never an entity destruction/spawn request.
        RemoveAndRelease(entityId);
        popcorn.NetworkId = entityId;
        Register(entityId, popcorn);
        if (popcorn.TryGetComponent(out Rigidbody body) && !body.isKinematic)
        {
            body.linearVelocity = velocity;
            body.angularVelocity = angularVelocity;
        }
        if (holder != null)
            holder.Interact.ApplyPicked(popcorn);
        else if (parentEntityId > 0)
        {
            popcorn.ParentEntityId = parentEntityId;
            NotifyParent(parentEntityId, popcorn, true);
        }
        Debug.Log($"[Corn Replace] entity={entityId}, ingredient={data.id}, corn returned to pool", popcorn);
        return true;
    }

    private void HandleEntityDestroy(ReadOnlyMemory<byte> data)
    {
        EntityDestroyPacket packet = MemoryPackSerializer.Deserialize<EntityDestroyPacket>(data.Span);
        RemoveAndRelease(packet.EntityId);
    }

    private void HandleEntityDestroyed(IReadOnlyList<EntityDestroyPacket> packets)
    {
        foreach (EntityDestroyPacket packet in packets)
            RemoveAndRelease(packet.EntityId);
    }

    private void HandlePanEject(ReadOnlyMemory<byte> data)
    {
        PanEjectPacket packet = PacketSerializer.Deserialize<PanEjectPacket>(data);
        if (!catchableDics.TryGetValue(packet.PanEntityId, out CatchableObj panObj) ||
            panObj == null || !panObj.TryGetComponent(out PanInteraction pan))
        {
            NetworkResponseWait.Error("Pan eject", packet.PanEntityId, "Pan not found");
            return;
        }
        if (!catchableDics.TryGetValue(packet.IngredientEntityId, out CatchableObj ingredient) ||
            ingredient == null || !ingredient.TryGetComponent<IngredientReaction>(out _))
        {
            NetworkResponseWait.Error("Pan eject", packet.IngredientEntityId, "Ingredient not found");
            return;
        }

        pan.TryApplyPanEject(packet, ingredient, this);
    }

    private void HandleEntityParentChanged(IReadOnlyList<EntityChangeParentPacket> packets)
    {
        // Parent transition
        foreach (EntityChangeParentPacket packet in packets)
        {
            if (!catchableDics.TryGetValue(packet.EntityId, out CatchableObj catchable))
            {
                if (pendingIngredientSpawns.ContainsKey(packet.EntityId))
                    pendingIngredientSpawns[packet.EntityId] = null;
                pendingParentChanges[packet.EntityId] = packet.ParentEntityId;
                continue;
            }

            ApplyParentChange(catchable, packet.ParentEntityId);
        }
    }

    // 부모 변경 적용
    private void ApplyParentChange(CatchableObj catchable, long parentEntityId)
    {
        if (parentEntityId == -1) parentEntityId = 0;
        if (catchable.ParentEntityId == -1) catchable.ParentEntityId = 0;
        // 배출 결과보다 늦게 도착한 과거 삽입 결과로 다시 보관하지 않는다.
        if (containerEjections.TryGetValue(catchable.NetworkId, out long ejectParentId))
        {
            if (parentEntityId == ejectParentId) return;
            if (parentEntityId != 0) containerEjections.Remove(catchable.NetworkId);
        }

        long previousParentId = catchable.ParentEntityId;
        if (previousParentId == parentEntityId)
        {
            if (parentEntityId == 0 && catchable.Holder != null)
                catchable.Holder.Interact.ApplyHeldDrop(catchable);
            return;
        }
        if (parentEntityId != 0) PanInteraction.ForgetToss(catchable.NetworkId);

        detachedThrowParents.Remove(catchable.NetworkId);
        if (parentEntityId == 0 && TryResolveParent(previousParentId, out IEntityParentReceiver previousParent) &&
            previousParent is IEntityThrowParentReceiver throwParent)
            detachedThrowParents[catchable.NetworkId] = throwParent;

        NotifyParent(previousParentId, catchable, false);

        if (catchable.Holder != null)
        {
            catchable.Holder.Interact.TryReleaseHeld(catchable);
            catchable.OnDrop();
        }

        catchable.ParentEntityId = parentEntityId;
        NotifyParent(parentEntityId, catchable, true);
    }

    /// <summary>Detaches a picked entity from its previous container.</summary>
    public void HandleEntityPicked(CatchableObj catchable)
    {
        if (catchable == null) return;
        containerEjections.Remove(catchable.NetworkId);

        PanInteraction.ForgetToss(catchable.NetworkId);
        detachedThrowParents.Remove(catchable.NetworkId);

        NotifyParent(catchable.ParentEntityId, catchable, false);
        catchable.ParentEntityId = 0;
    }

    private void HandleCookProcessChanged(IReadOnlyList<CookProcessPacket> packets)
    {
        foreach (CookProcessPacket packet in packets)
        {
            if (!catchableDics.TryGetValue(packet.EntityId, out CatchableObj catchable))
                continue;

            if (catchable.TryGetComponent(out IngredientReaction reaction) &&
                !reaction.IsActionCompleted(IngredientAction.Cut))
                reaction.ApplyCutProgress(packet.Process);
        }
    }

    private void HandleEntityThrow(ReadOnlyMemory<byte> data)
    {
        EntityThrowPacket packet = MemoryPackSerializer.Deserialize<EntityThrowPacket>(data.Span);

        if (!catchableDics.TryGetValue(packet.EntityId, out CatchableObj catchable))
        {
            NetworkResponseWait.Error("Entity throw", packet.EntityId, "Target not found");
            PanInteraction.ForgetToss(packet.EntityId);
            return;
        }

        long previousParentId = catchable.ParentEntityId;
        if (TryResolveParent(previousParentId, out IEntityParentReceiver receiver) &&
            receiver is IEntityThrowParentReceiver throwReceiver)
        {
            throwReceiver.HandleEntityThrown(catchable);
        }
        else if (detachedThrowParents.TryGetValue(packet.EntityId, out IEntityThrowParentReceiver detachedParent))
        {
            if (detachedParent is not UnityEngine.Object obj || obj != null)
                detachedParent.HandleEntityThrown(catchable);
        }
        detachedThrowParents.Remove(packet.EntityId);

        NotifyParent(previousParentId, catchable, false);
        catchable.Holder?.Interact.ApplyThrown(catchable, packet.Velocity != System.Numerics.Vector3.Zero);
        catchable.ParentEntityId = 0;
        catchable.ApplyThrow(packet);
    }

    private void RemoveAndRelease(long entityId)
    {
        containerEjections.Remove(entityId);
        PanInteraction.ForgetToss(entityId);
        detachedThrowParents.Remove(entityId);
        IngredientEgg.HandleDestroyedEntity(entityId);
        pendingParentChanges.Remove(entityId);
        pendingIngredientSpawns.Remove(entityId);

        if (!catchableDics.TryGetValue(entityId, out CatchableObj catchable))
            return;

        catchable.IsRespawning = false;

        // Destroyed food must leave its container before pooling resets its identity.
        // Otherwise PlateInteraction retains a pooled food reference and a submission lock.
        if (TryResolveParent(catchable.ParentEntityId, out IEntityParentReceiver parent))
        {
            if (parent is TrashCanInteraction trashCan) trashCan.HandleDestroyedObj(catchable);
            if (parent is SubmitTriggerZone station) station.HandleDestroyedObj(catchable);
            parent.HandleEntityRemoved(catchable);
        }
        catchable.ParentEntityId = 0;

        catchableDics.Remove(entityId);
        ObjectPoolManager.Instance.activeObjDict.Remove(entityId);
        catchable.ReleaseCombinedVisual();

        ObjectPoolManager.Instance.Push(catchable.gameObject);
    }

    private void HandleToolSpawn(ReadOnlyMemory<byte> data)
    {
        if (StageReturnFlow.IsSettlementActive) return;
        ToolSpawnPacket packet = MemoryPackSerializer.Deserialize<ToolSpawnPacket>(data.Span)!;

        if (!Define.TryGetEntityCategory((Define.eToolId)packet.ToolId, out EntityCategory category))
        {
            Debug.LogError($"Unsupported spawned tool ID: {packet.ToolId}");
            return;
        }
        Vector3 pos = ProtocolTypeConverter.ToUnityVector3(packet.Position);
        var rotation = packet.Quaternion;
        Quaternion rot = rotation.LengthSquared() > 0.000001f
            ? new Quaternion(rotation.X, rotation.Y, rotation.Z, rotation.W).normalized
            : Quaternion.identity;

        GameObject go = ObjectPoolManager.Instance.Pop(category.ToString(), pos, rot);
        if (go == null) return;

        if (go.TryGetComponent(out CatchableObj catchable))
        {
            catchable.NetworkId = packet.EntityId;
            Add(packet.EntityId, catchable);
            ObjectPoolManager.Instance.activeObjDict[packet.EntityId] = go;
            Debug.Log($"새로 꺼낸 tool network ID: {catchable.NetworkId} entity ID: {packet.EntityId}");
        }
    }

    #region Pending Ingredient Spawns
    // A null value tracks a queued spawn without a deferred pickup.
    internal bool TrackIngredientSpawn(long entityId)
    {
        return pendingIngredientSpawns.TryAdd(entityId, null);
    }

    internal bool TryTakeIngredientSpawn(long entityId, out EntityPickupPacket pickup)
    {
        return pendingIngredientSpawns.Remove(entityId, out pickup);
    }

    internal bool TryDeferIngredientPickup(EntityPickupPacket packet)
    {
        if (!pendingIngredientSpawns.ContainsKey(packet.EntityId)) return false;

        pendingParentChanges.Remove(packet.EntityId);
        pendingIngredientSpawns[packet.EntityId] = packet;
        return true;
    }

    #endregion

    internal void ApplyEntityPickup(EntityPickupPacket packet, CatchableObj target)
    {
        if (StageReturnFlow.IsInputBlocked || PlayerSpawnManager.Instance == null) return;
        if (!PlayerSpawnManager.Instance.TryGetPlayer(packet.PlayerID, out PlayerBrain player))
        {
            Debug.LogError($"Player not found. PlayerID: {packet.PlayerID}");
            return;
        }

        GameEvents.OnEntityPicked?.Invoke(new EntityPickedEvent(packet.EntityId));
        HandleEntityPicked(target);
        player.Interact.ApplyPicked(target);
    }

    /// <summary>Registers a catchable object by its network ID.</summary>
    public void Add(long networkId, CatchableObj obj)
    {
        catchableDics[networkId] = obj;
        obj.SetNetworkRouter(this);
        ApplyPendingParentChange(networkId, obj);
    }

    /// <summary>Removes the catchable object registration.</summary>
    public void Remove(long networkId)
    {
        containerEjections.Remove(networkId);
        PanInteraction.ForgetToss(networkId);
        detachedThrowParents.Remove(networkId);
        pendingParentChanges.Remove(networkId);
        catchableDics.Remove(networkId);
    }
    /// <summary>Looks up a registered catchable object.</summary>
    public bool TryGet(long networkId, out CatchableObj obj)
    {
        return catchableDics.TryGetValue(networkId, out obj);
    }

    /// <summary>Tracks an entity being ejected from its container.</summary>
    public void BeginContainerEjection(CatchableObj obj, long parentId)
    {
        containerEjections[obj.NetworkId] = parentId;
    }

    /// <summary>Clears the entity holder before container ejection.</summary>
    public void DetachForContainerEjection(CatchableObj obj)
    {
        NotifyParent(obj.ParentEntityId, obj, false);
        if (obj.Holder != null)
        {
            obj.Holder.Interact.TryReleaseHeld(obj);
            obj.OnDrop();
        }
        obj.ParentEntityId = 0;
    }

    /// <summary>Clears the matching container ejection record.</summary>
    public void EndContainerEjection(long entityId, long parentId)
    {
        if (containerEjections.TryGetValue(entityId, out long currentParent) && currentParent == parentId)
            containerEjections.Remove(entityId);
    }

    /// <summary>Applies the server result for an ingredient combination.</summary>
    public bool TryApplyIngredientCombine(
        IngredientCombinePacket packet,
        out CatchableObj result,
        out CatchableObj secondaryVisual)
    {
        // Identity replacement
        result = null;
        secondaryVisual = null;

        if (!TryGet(packet.SubjectEntityId, out CatchableObj subject) ||
            !TryGet(packet.TargetEntityId, out CatchableObj target))
            return false;

        Ingredient resultData = DataManager.Instance?.GetIngredient().GetData(packet.ResultIngredientId);
        if (resultData == null)
        {
            Debug.LogError($"Combine data not found. IngredientId: {packet.ResultIngredientId}");
            return false;
        }

        long parentEntityId = subject.ParentEntityId;

        if (packet.ResultIngredientId == TrashIngredientId)
        {
            // Trash replacement
            GameObject trashObject = ObjectPoolManager.Instance.Pop(
                resultData.prefabName,
                subject.transform.position,
                subject.transform.rotation);

            if (trashObject == null || !trashObject.TryGetComponent(out CatchableObj trash))
            {
                Debug.LogError("Trash prefab not found.");
                return false;
            }

            Unregister(packet.SubjectEntityId);
            Unregister(packet.TargetEntityId);
            ObjectPoolManager.Instance.Push(subject.gameObject);
            ObjectPoolManager.Instance.Push(target.gameObject);

            trash.NetworkId = packet.NewEntityId;
            trash.ParentEntityId = parentEntityId;
            trash.Data = resultData;
            Register(packet.NewEntityId, trash);
            result = trash;
            return true;
        }

        Unregister(packet.SubjectEntityId);
        Unregister(packet.TargetEntityId);

        subject.NetworkId = packet.NewEntityId;
        subject.ParentEntityId = parentEntityId;
        subject.Data = resultData;
        target.NetworkId = 0;
        target.ParentEntityId = 0;
        target.ChangePickState(false);
        target.SetPhysicsState(false);
        // Visual ownership
        subject.AttachCombinedVisual(target);

        Register(packet.NewEntityId, subject);
        result = subject;
        secondaryVisual = target;
        return true;
    }

    private void NotifyParent(long parentEntityId, CatchableObj entity, bool added)
    {
        // Container notification
        if (parentEntityId == 0 || parentEntityId == -1) return;

        if (!TryResolveParent(parentEntityId, out IEntityParentReceiver receiver))
        {
            Debug.LogError($"Parent receiver not found. EntityId: {parentEntityId}");
            return;
        }

        if (added) receiver.HandleEntityAdded(entity);
        else receiver.HandleEntityRemoved(entity);
    }

    private bool TryResolveParent(long entityId, out IEntityParentReceiver receiver)
    {
        receiver = null;
        MonoBehaviour parent = null;

        if (mapObjRouter != null && mapObjRouter.TryGetMapObject(entityId, out MapObjInteraction mapObj))
            parent = mapObj;
        else if (TryGet(entityId, out CatchableObj catchable))
            parent = catchable;

        if (parent == null) return false;
        receiver = parent.GetComponent<IEntityParentReceiver>();
        return receiver != null;
    }

    private void Unregister(long entityId)
    {
        containerEjections.Remove(entityId);
        PanInteraction.ForgetToss(entityId);
        detachedThrowParents.Remove(entityId);
        pendingParentChanges.Remove(entityId);
        ReleaseNetworkBoundState(entityId);
        catchableDics.Remove(entityId);
        ObjectPoolManager.Instance.activeObjDict.Remove(entityId);
    }

    /// <summary>
    /// NetworkID가 교체되거나 오브젝트가 풀로 돌아가기 전에 이전 런타임 상태를 해제합니다.
    /// </summary>
    private static void ReleaseNetworkBoundState(long entityId)
    {
        if (entityId <= 0) return;

        if (ConveyorBeltRegistry.TryGetOwner(entityId, out ConveyorBeltController belt))
        {
            belt.UnregisterItem(entityId);
        }

    }

    private void Register(long entityId, CatchableObj catchable)
    {
        catchableDics[entityId] = catchable;
        catchable.SetNetworkRouter(this);
        ObjectPoolManager.Instance.activeObjDict[entityId] = catchable.gameObject;
        ApplyPendingParentChange(entityId, catchable);
    }

    // 등록 전 수신한 부모 변경 적용
    private void ApplyPendingParentChange(long entityId, CatchableObj catchable)
    {
        if (!pendingParentChanges.Remove(entityId, out long parentEntityId)) return;

        ApplyParentChange(catchable, parentEntityId);
    }
}
