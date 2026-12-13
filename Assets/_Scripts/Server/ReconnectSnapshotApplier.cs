using Cysharp.Threading.Tasks;
using MemoryPack;
using Protocol;
using System;
using System.Collections.Generic;
using System.IO;
using UnityEngine;

namespace Server
{
    /// <summary>
    /// S_ReconnectSnapshot 청크 조립 → 스냅샷 적용 → C_SnapshotApplied(ACK) 전송을 담당한다.
    /// 기존 S_ 패킷을 MemoryPack 바이트로 합성해 DispatchPacket으로 재주입하므로,
    /// 타인 스크립트의 증분 소비 코드가 수정 없이 그대로 실행된다.
    /// 적용 작업 전체는 ServerManager.PushJob(JobWorker FIFO)으로 순서를 보장하고,
    /// 1단계(정리/플레이어/엔티티 생성/부모/픽업) → 재료 materialization 대기 → 2단계(조리/상태/스테이지)
    /// → 3단계(유예 창 재생) → ACK 순으로 단계화한다.
    /// ACK 전송 작업을 마지막에 큐잉해 합성 패킷들이 모두 처리된 뒤에만 서버에 알린다.
    /// 적용/조립에 실패하면 ACK를 보내지 않으며, SessionReconnector가 소켓을 닫아 기존 재시도 루프로 복귀한다.
    /// </summary>
    // 사용자 확정으로 정확히 복원하지 않는 항목(모두 서버 이벤트로 자연 수렴):
    // - 주문 남은 시간(S_DishState에는 남은 시간이 없다)
    // - 스테이지 타이머 정확 보정(StageRemainingMs 미사용)
    // - 점프패드 장전/복귀 남은 시간·탑승자(JumpPadSnapshot 미적용)
    // - 특수재료 일반 활성화 상태(S_IngredientActivation 클라 핸들러 부재)
    // - 유예 창 중 스테이지 전환의 고정 도구 재등록 정합성(등록은 S_OpenDoor 이벤트 기반이라 합성 금지)
    // - IngredientHp(클라에 HP 복원 API가 없어 다음 데미지 이벤트에서 수렴)
    public class ReconnectSnapshotApplier
    {
        // 재료 스폰 큐가 실제 GameObject로 materialize될 때까지의 폴링 간격/한도.
        // S_IngredientSpawn은 IngredientSpawnProcessor.Update에서 생성되므로, 그 전에 조리/재생/ACK를 보내면 유실된다
        private const int MaterializationPollMs = 200;
        private const int MaterializationTimeoutMs = 5000;

        // SnapshotId별 청크 조립본. 서버는 재요청 시 새 SnapshotId로 다시 보내므로 한 번에 하나만 유지한다
        private sealed class ChunkAssembly
        {
            public long SnapshotId;
            public int ChunkCount;
            public bool IsFinal;
            public readonly Dictionary<int, byte[]> Chunks = new();
        }

        private ChunkAssembly _assembly = null;
        private long _acceptedSnapshotId = 0;
        private bool _hasAccepted = false;
        private bool _applyQueued = false;
        private volatile bool _applied = false;
        private volatile bool _failed = false;
        private bool _failureLogged = false;
        private bool _replaySkipLogged = false;
        private bool _deferredError = false;
        private bool _materializeTimeoutLogged = false;

        // 재접속 시도 세대 - 이전 시도의 지연 작업/ACK가 새 소켓에 적용/전송되지 않게 한다
        private int _generation = 0;

        public bool IsFinished => _applied || _failed;

        public bool Applied => _applied;

        public bool Failed => _failed;

        /// <summary>재접속 시도 1건 시작 시 호출 - 이전 시도의 조립/적용 상태를 폐기한다</summary>
        public void Reset()
        {
            _generation++;
            _assembly = null;
            _acceptedSnapshotId = 0;
            _hasAccepted = false;
            _applyQueued = false;
            _applied = false;
            _failed = false;
            _failureLogged = false;
            _replaySkipLogged = false;
            _deferredError = false;
            _materializeTimeoutLogged = false;
        }

        /// <summary>
        /// S_ReconnectResult(Accepted) 수신 시 호출 - 기대 SnapshotId를 확정하고,
        /// 청크가 이미 모두 모여 있으면 적용 작업을 큐잉한다.
        /// </summary>
        public void OnReconnectAccepted(ReconnectResultPacket result)
        {
            if (result == null || !result.Accepted)
            {
                Fail("재접속 수락 결과가 유효하지 않음");
                return;
            }

            _hasAccepted = true;
            _acceptedSnapshotId = result.SnapshotId;

            // 이전 SnapshotId의 조립본은 폐기한다 (서버는 재요청마다 새 SnapshotId를 발급)
            if (_assembly != null && _assembly.SnapshotId != _acceptedSnapshotId)
            {
                _assembly = null;
            }

            TryQueueApply();
        }

        /// <summary>S_ReconnectSnapshot 청크 수신 - SnapshotId별로 조립한다</summary>
        public void AddChunk(ReconnectSnapshotPacket packet)
        {
            if (packet == null) return;

            // 이미 적용/큐잉된 스냅샷의 늦은 청크는 폐기
            if (_applyQueued || _applied) return;

            // 수락된 SnapshotId와 다른 청크는 이전 스냅샷의 잔여물이므로 폐기
            if (_hasAccepted && packet.SnapshotId != _acceptedSnapshotId) return;

            if (packet.ChunkCount <= 0 || packet.ChunkIndex < 0 || packet.ChunkIndex >= packet.ChunkCount)
            {
                Fail($"청크 메타데이터가 유효하지 않음 (index={packet.ChunkIndex}, count={packet.ChunkCount})");
                return;
            }

            if (_assembly == null || _assembly.SnapshotId != packet.SnapshotId)
            {
                // 새 SnapshotId = 이전 조립본 폐기
                _assembly = new ChunkAssembly
                {
                    SnapshotId = packet.SnapshotId,
                    ChunkCount = packet.ChunkCount,
                };
            }
            else if (_assembly.ChunkCount != packet.ChunkCount)
            {
                Fail($"청크 개수가 일관되지 않음 (packet={packet.ChunkCount}, assembly={_assembly.ChunkCount})");
                return;
            }

            _assembly.Chunks[packet.ChunkIndex] = packet.Payload ?? Array.Empty<byte>();
            if (packet.IsFinal) _assembly.IsFinal = true;

            TryQueueApply();
        }

        private void TryQueueApply()
        {
            if (!_hasAccepted || _assembly == null || _applyQueued || _applied) return;
            if (_assembly.SnapshotId != _acceptedSnapshotId) return;
            if (!_assembly.IsFinal || _assembly.Chunks.Count < _assembly.ChunkCount) return;

            byte[] payload;

            try
            {
                payload = CombinePayload(_assembly);
            }
            catch (Exception ex)
            {
                Fail($"청크 결합 실패: {ex.GetType().Name}: {ex.Message}", ex);
                return;
            }

            long snapshotId = _assembly.SnapshotId;

            // 조립본은 즉시 비워 중복 청크/중복 적용을 막는다
            _assembly = null;
            _applyQueued = true;

            int generation = _generation;
            ServerManager.Instance.PushJob(() => ApplySnapshot(generation, snapshotId, payload));
        }

        private static byte[] CombinePayload(ChunkAssembly assembly)
        {
            using MemoryStream stream = new();

            for (int i = 0; i < assembly.ChunkCount; i++)
            {
                if (!assembly.Chunks.TryGetValue(i, out byte[] chunk) || chunk == null)
                {
                    throw new InvalidOperationException($"재접속 스냅샷 청크 누락: index={i}");
                }

                stream.Write(chunk, 0, chunk.Length);
            }

            return stream.ToArray();
        }

        /// <summary>
        /// 스냅샷 적용 1단계 - 정리/플레이어/엔티티 생성/부모/픽업을 큐잉한다.
        /// 재료는 IngredientSpawnProcessor.Update에서 실제 GO로 생성되므로, 이 단계의 핸들러 잡이 모두 실행된 뒤
        /// materialization 대기 잡을 별도로 큐잉한다 (FIFO).
        /// </summary>
        private void ApplySnapshot(int generation, long snapshotId, byte[] payload)
        {
            // 이전 재접속 시도의 적용 작업이면 폐기한다 (Reset으로 세대가 바뀜)
            if (generation != _generation) return;

            SnapshotData snapshot;

            try
            {
                snapshot = MemoryPackSerializer.Deserialize<SnapshotData>(payload);
            }
            catch (Exception ex)
            {
                Fail($"SnapshotData 역직렬화 예외: {ex.GetType().Name}: {ex.Message}", ex);
                return;
            }

            if (snapshot == null)
            {
                Fail("SnapshotData 역직렬화 결과가 null");
                return;
            }

            bool stageHandledEarly;
            bool hasIngredientSpawns;

            try
            {
                stageHandledEarly = ApplyStage1(generation, snapshot, out hasIngredientSpawns);
            }
            catch (Exception ex)
            {
                Fail($"스냅샷 1단계 예외: {ex.GetType().Name}: {ex.Message}", ex);
                return;
            }

            // 1단계에서 큐잉한 핸들러 잡(스폰/부모/픽업)이 모두 실행된 뒤에 대기를 시작한다.
            // 이 잡은 S_IngredientSpawn 핸들러들이 IngredientSpawnProcessor에 요청을 넣은 뒤 실행된다
            ServerManager.Instance.PushJob(() =>
            {
                if (generation != _generation) return;
                _ = WaitForMaterializationAsync(generation, snapshotId, snapshot, stageHandledEarly, hasIngredientSpawns);
            });
        }

        /// <summary>
        /// 스냅샷 적용 1단계 - 정리/플레이어/엔티티 생성/부모/픽업을 큐잉한다.
        /// 반환값: 정산 상태 해제를 위해 스테이지 상태를 1단계에서 선처리했는지 여부.
        /// </summary>
        private bool ApplyStage1(int generation, SnapshotData snapshot, out bool hasIngredientSpawns)
        {
            // ===== 사전 준비 =====
            // 이전 세션에서 큐에 남은 재료 스폰은 스냅샷 상태로 다시 생성되므로 먼저 비운다
            ClearPendingSpawns();

            // StageRunning=true인데 클라가 정산 확인 대기(Settlement/WaitingForServer/Returning) 상태면
            // ObjectNetworkRouter.HandleToolSpawn / IngredientSpawnProcessor.Enqueue가 IsSettlementActive 가드로
            // 스폰을 전부 폐기한다. 스폰보다 먼저 StageSet→stageEndPending 해제→StageStart를 큐잉해
            // StageReturnFlow.State.StartStage 경로로 정산 상태를 Playing으로 전환한다.
            bool stageHandledEarly = snapshot.StageRunning &&
                snapshot.StageResult == null &&
                StageReturnFlow.IsSettlementActive;

            if (stageHandledEarly)
            {
                QueueEarlyStageStart(generation, snapshot);
            }

            ObjectNetworkRouter objectRouter = UnityEngine.Object.FindFirstObjectByType<ObjectNetworkRouter>();
            MapObjNetworkRouter mapObjRouter = UnityEngine.Object.FindFirstObjectByType<MapObjNetworkRouter>();
            PlayerSpawnManager spawnManager = UnityEngine.Object.FindFirstObjectByType<PlayerSpawnManager>();
            HashSet<long> knownEntityIds = CollectKnownEntityIds(snapshot);

            // (사전 패스) 스냅샷에 없는 로컬 엔티티/플레이어 정리 - 생성/부모 적용보다 먼저 큐잉한다
            CleanupStaleState(snapshot, spawnManager, objectRouter, knownEntityIds);

            if (objectRouter == null)
            {
                Debug.LogWarning("[Reconnect] ObjectNetworkRouter가 없어 엔티티 복원을 건너뜁니다 (게임 씬이 아닌 상태로 추정)");
            }

            // (1) 플레이어 스폰 - 기존 S_PlayerEnter 경로로 명단(RoomHudSession.Lobby.Players)과 스폰을 함께 처리한다
            QueuePlayerEnters(snapshot);

            // 자기 플레이어 위치 보정은 픽업 적용보다 먼저 해야 한다.
            // RespawnPlayer는 들고 있던 물체를 떨어뜨리므로(부작용: 포션 탈출/카메라 워프/입력 초기화),
            // 픽업 재적용(3) 뒤에 호출하면 방금 복원한 보유 상태를 다시 놓치게 된다.
            // S_PlayerEnter 핸들러가 실제 스폰을 끝낸 뒤 실행되도록 PushJob으로 순서를 맞춘다
            PushGuarded(generation, () => CorrectLocalPlayerTransform(snapshot, spawnManager));

            // (2) 엔티티 생성 - 컨테이너 도구를 먼저 만들고 재료를 나중에 만든다
            hasIngredientSpawns = SpawnSnapshotEntities(snapshot, objectRouter, mapObjRouter);

            // 유예 창 동안 조리가 끝난 솥은 PotCookComplete/배출 패킷을 놓쳐 Cooking 상태로 남을 수 있다.
            // 리셋으로 저장 목록이 비므로, 스냅샷 자식들을 먼저 부모 해제한 뒤 리셋하고 실제 부모를 다시 적용한다
            QueueStalePotReset(generation, snapshot, mapObjRouter);

            // (3) 부모/픽업 - 생성 핸들러 뒤에 큐잉되어 pendingParentChanges 지연 큐가 흡수한다
            // (4) 플레이어 컨테이너 진입
            QueueContainmentState(snapshot, onlyContained: false);

            return stageHandledEarly;
        }

        /// <summary>
        /// 정산 상태에서 새 스테이지 스냅샷을 받은 경우, 엔티티 스폰 전에 로컬 스테이지 상태를 전환한다.
        /// NotifyLobbyState가 StageSelectionSession.stageEndPending을 해제하고,
        /// 이어지는 S_StageStart의 Changed → StageReturnFlow.OnRoomChanged(running && !wasRunning) →
        /// StageReturnState.StartStage가 Settlement/WaitingForServer를 Playing으로 바꿔 IsSettlementActive를 false로 만든다.
        /// 2단계에서는 같은 스테이지 상태를 다시 큐잉하지 않는다(stageHandledEarly).
        /// </summary>
        private void QueueEarlyStageStart(int generation, SnapshotData snapshot)
        {
            int stageNumber = ResolveStageNumber(snapshot);

            Dispatch(PacketId.S_StageSet, new StageSetPacket { StageNum = stageNumber });

            // 정산 확인 대기(stageEndPending)를 먼저 해제해야 StageSelectionSession.OnStageStart 가드를 통과한다
            PushGuarded(generation, NotifyLobbyState);

            Dispatch(PacketId.S_StageStart, new StageStartPacket { StageNum = stageNumber });

            Debug.Log("[Reconnect] 정산 상태에서 새 스테이지 스냅샷 - 스폰 전에 로컬 스테이지 상태를 전환합니다");
        }

        /// <summary>
        /// 재료 스폰 큐가 빌 때까지 폴링한다. 이번 적용에서 재료 스폰을 하나도 큐잉하지 않았으면 대기를 생략한다.
        /// 타임아웃은 누락 의심 엔티티 수/ID를 경고 1회로 남기고 진행하며 전체 실패로 처리하지 않는다.
        /// 대기 중 재접속 회복이 재시작되면(세대 변경) 이후 단계를 큐잉하지 않는다.
        /// </summary>
        private async UniTaskVoid WaitForMaterializationAsync(
            int generation,
            long snapshotId,
            SnapshotData snapshot,
            bool stageHandledEarly,
            bool hasIngredientSpawns)
        {
            try
            {
                // 실제로 S_IngredientSpawn/S_IngraedientConveySpawn을 큐잉한 경우에만 대기한다.
                // 핸들러가 정산/데이터 가드로 폐기했다면 PendingCount가 0이라 즉시 통과한다
                if (hasIngredientSpawns)
                {
                    long startMs = TimeUtil.NowMs();
                    bool timedOut = false;

                    while (generation == _generation)
                    {
                        if (GetPendingIngredientCount() <= 0) break;

                        if (TimeUtil.NowMs() - startMs >= MaterializationTimeoutMs)
                        {
                            timedOut = true;
                            break;
                        }

                        await UniTask.Delay(MaterializationPollMs, DelayType.UnscaledDeltaTime);
                    }

                    if (generation != _generation) return;

                    if (timedOut && !_materializeTimeoutLogged)
                    {
                        _materializeTimeoutLogged = true;
                        LogMaterializationTimeout(snapshot);
                    }
                }

                ServerManager.Instance.PushJob(() => ApplyStage2(generation, snapshotId, snapshot, stageHandledEarly));
            }
            catch (Exception ex)
            {
                Fail($"재료 materialization 대기 예외: {ex.GetType().Name}: {ex.Message}", ex);
            }
        }

        /// <summary>타임아웃 시 스냅샷 재료 중 로컬에 없는 엔티티 수와 ID 일부를 경고로 남긴다.</summary>
        private static void LogMaterializationTimeout(SnapshotData snapshot)
        {
            List<long> missing = CollectMissingIngredientIds(snapshot);
            List<string> preview = new();

            for (int i = 0; i < missing.Count && i < 10; i++)
            {
                preview.Add(missing[i].ToString());
            }

            string idText = preview.Count > 0
                ? $"[{string.Join(",", preview)}{(missing.Count > preview.Count ? ",..." : "")}]"
                : "[]";

            Debug.LogWarning($"[Reconnect] 재료 materialization 대기 초과 - 누락 의심 엔티티 {missing.Count}개 {idText} " +
                             "(조리/컷/재생 일부가 유실될 수 있습니다)");
        }

        private static List<long> CollectMissingIngredientIds(SnapshotData snapshot)
        {
            List<long> missing = new();
            if (snapshot.Entities == null) return missing;

            ObjectNetworkRouter objectRouter = UnityEngine.Object.FindFirstObjectByType<ObjectNetworkRouter>();
            MapObjNetworkRouter mapObjRouter = UnityEngine.Object.FindFirstObjectByType<MapObjNetworkRouter>();

            foreach (EntitySnapshot entity in snapshot.Entities)
            {
                if (entity == null || entity.Kind != SnapshotEntityKind.Ingredient) continue;
                if (ExistsLocalEntity(objectRouter, mapObjRouter, entity.EntityId)) continue;

                missing.Add(entity.EntityId);
            }

            return missing;
        }

        /// <summary>
        /// 2단계 - materialize 완료 후 조리/컷/가열/플레이어/문/돈/스테이지/주문/효과를 큐잉한다.
        /// </summary>
        private void ApplyStage2(int generation, long snapshotId, SnapshotData snapshot, bool stageHandledEarly)
        {
            if (generation != _generation) return;

            try
            {
                ObjectNetworkRouter objectRouter = UnityEngine.Object.FindFirstObjectByType<ObjectNetworkRouter>();
                MapObjNetworkRouter mapObjRouter = UnityEngine.Object.FindFirstObjectByType<MapObjNetworkRouter>();
                PlayerSpawnManager spawnManager = UnityEngine.Object.FindFirstObjectByType<PlayerSpawnManager>();

                // (5) 조리 - 부모/자식 적용 이후에 큐잉되어 Pot의 recipeObjects 준비 후 시작된다
                QueueCookState(snapshot, objectRouter, mapObjRouter);

                // (6) 플레이어 원격 상태/HP + 자기 플레이어 래그돌
                QueuePlayerState(snapshot, spawnManager);

                // (7) 문 - 합성 S_OpenDoor 재주입은 금지(유령 도구/중복 스폰 유발)이므로 Door API를 직접 호출한다
                PushGuarded(generation, () => ApplyDoorState(snapshot));

                // (8) 퇴장 트리거
                PushGuarded(generation, () => ApplyLeaveRoomTrigger(snapshot));

                // (9) Money - StageStart가 시작 보유량을 캡처하므로 스테이지보다 먼저 적용한다
                Dispatch(PacketId.S_RoomMoney, new RoomMoneyPacket { Money = snapshot.Money });

                // (10) Stage - PendingMoney는 StageStart가 Run을 만든 뒤 적용해야 누락되지 않는다
                QueueStageState(generation, snapshot, stageHandledEarly);

                // (11) 주문 - 남은 시간은 미반영(자연 수렴), Order 상태만 재주입
                QueueDishOrders(snapshot);

                // (12) 점프패드 - JumpPadSnapshot(장전/복귀 남은 시간·탑승자)은 적용하지 않는다.
                // 다음 S_JumpPadEvent(발사/취소/복귀)가 도착하면 클라 상태가 자연 복구된다

                // 스테이지가 끝난 스냅샷이면 이전 주문 카드가 로비에 남지 않도록 핸들러 뒤에서 정리한다
                QueueLobbyOrderClear(generation, snapshot);

                // (13) 특수재료 효과
                QueueIngredientEffects(snapshot);

                // 3단계는 2단계 핸들러 잡 뒤에 실행되도록 별도 잡으로 큐잉한다
                ServerManager.Instance.PushJob(() => ApplyStage3(generation, snapshotId, snapshot));
            }
            catch (Exception ex)
            {
                Fail($"스냅샷 2단계 예외: {ex.GetType().Name}: {ex.Message}", ex);
            }
        }

        /// <summary>
        /// 3단계 - 유예 창 재생 이벤트를 시간 순서로 재주입하고, 마지막에 ACK를 큐잉한다.
        /// </summary>
        private void ApplyStage3(int generation, long snapshotId, SnapshotData snapshot)
        {
            if (generation != _generation) return;

            try
            {
                ObjectNetworkRouter objectRouter = UnityEngine.Object.FindFirstObjectByType<ObjectNetworkRouter>();
                MapObjNetworkRouter mapObjRouter = UnityEngine.Object.FindFirstObjectByType<MapObjNetworkRouter>();

                QueueReplayEvents(snapshot, objectRouter, mapObjRouter);

                // 마지막 ACK - 앞서 큐잉한 모든 핸들러 잡이 처리된 뒤 실행된다
                ServerManager.Instance.PushJob(() =>
                {
                    // 이전 재접속 시도의 ACK가 새 소켓으로 나가지 않게 세대를 확인한다
                    if (generation != _generation) return;
                    QueueSnapshotApplied(snapshotId);
                });
            }
            catch (Exception ex)
            {
                Fail($"스냅샷 3단계 예외: {ex.GetType().Name}: {ex.Message}", ex);
            }
        }

        private static int GetPendingIngredientCount()
        {
            int pending = 0;

            foreach (IngredientSpawnProcessor processor in UnityEngine.Object.FindObjectsByType<IngredientSpawnProcessor>(
                         FindObjectsInactive.Include, FindObjectsSortMode.None))
            {
                if (processor != null) pending += processor.PendingCount;
            }

            return pending;
        }

        // ===== 사전 정리 =====

        private void ClearPendingSpawns()
        {
            foreach (IngredientSpawnProcessor processor in UnityEngine.Object.FindObjectsByType<IngredientSpawnProcessor>(
                         FindObjectsInactive.Include, FindObjectsSortMode.None))
            {
                processor?.ClearPending();
            }
        }

        private static HashSet<long> CollectKnownEntityIds(SnapshotData snapshot)
        {
            HashSet<long> ids = new();

            if (snapshot.Entities != null)
            {
                foreach (EntitySnapshot entity in snapshot.Entities)
                {
                    if (entity != null && entity.EntityId > 0) ids.Add(entity.EntityId);
                }
            }

            if (snapshot.Players != null)
            {
                foreach (PlayerSnapshot player in snapshot.Players)
                {
                    if (player != null && player.EntityId > 0) ids.Add(player.EntityId);
                }
            }

            return ids;
        }

        /// <summary>
        /// 스냅샷에 없는데 클라에 남아 있는 플레이어/캐치 가능 엔티티를 기존 S_ 패킷으로 정리한다.
        /// </summary>
        private void CleanupStaleState(
            SnapshotData snapshot,
            PlayerSpawnManager spawnManager,
            ObjectNetworkRouter objectRouter,
            HashSet<long> knownEntityIds)
        {
            // 유예 창 중 상대가 나갔다면 S_PlayerLeave 브로드캐스트를 놓쳤을 수 있다
            if (spawnManager != null)
            {
                List<string> stalePlayers = new();

                foreach (PlayerBrain player in spawnManager.Players)
                {
                    if (player == null || string.IsNullOrEmpty(player.PlayerId)) continue;
                    if (spawnManager.IsMine(player.PlayerId)) continue; // 자기 플레이어는 스냅샷 누락 시에도 유지한다
                    if (snapshot.Players != null && snapshot.Players.Exists(p => p != null && p.StablePlayerId == player.PlayerId)) continue;

                    stalePlayers.Add(player.PlayerId);
                }

                foreach (string playerId in stalePlayers)
                {
                    Dispatch(PacketId.S_PlayerLeave, new PlayerLeavePacket { PlayerID = playerId });
                }
            }

            if (objectRouter == null) return;

            // catchableDics와 activeObjDict를 모두 확인해 누락 없이 정리한다
            HashSet<long> staleEntityIds = new();

            foreach (long entityId in objectRouter.catchableDics.Keys)
            {
                if (entityId > 0 && !knownEntityIds.Contains(entityId)) staleEntityIds.Add(entityId);
            }

            ObjectPoolManager pool = ObjectPoolManager.Instance;
            if (pool != null)
            {
                foreach (long entityId in pool.activeObjDict.Keys)
                {
                    if (entityId > 0 && !knownEntityIds.Contains(entityId)) staleEntityIds.Add(entityId);
                }
            }

            foreach (long entityId in staleEntityIds)
            {
                // 파괴될 엔티티를 누군가 들고 있었다면 보유 참조를 먼저 해제한다
                // (RemoveAndRelease는 Holder를 정리하지 않으므로 원격 플레이어에 풀 참조가 남는다)
                if (objectRouter.TryGet(entityId, out CatchableObj stale) && stale != null && stale.Holder != null)
                {
                    stale.Holder.Interact?.ApplyHeldDrop(stale);
                }

                Dispatch(PacketId.S_EntityDestroy, new EntityDestroyPacket { EntityId = entityId });
            }
        }

        // ===== (1) 플레이어 =====

        /// <summary>
        /// 스냅샷 플레이어 전체를 기존 S_PlayerEnter 경로로 재주입한다.
        /// PlayerSpawnManager.MemberJoined가 스폰과 RoomHudSession.Lobby.Players 명단 갱신을 함께 수행하므로,
        /// 로비 복귀 스폰 목록(TryGetLobbyReturnSpawns/ConfirmLobbyReturn)의 인원 불일치를 막는다.
        /// 이미 존재하는 플레이어는 ContainsPlayer/SpawnPlayer 멱등 경로로 중복 생성되지 않는다.
        /// </summary>
        private void QueuePlayerEnters(SnapshotData snapshot)
        {
            if (snapshot.Players == null) return;

            foreach (PlayerSnapshot player in snapshot.Players)
            {
                if (player == null || string.IsNullOrEmpty(player.StablePlayerId)) continue;

                Dispatch(PacketId.S_PlayerEnter, new PlayerEnterPacket
                {
                    NewPlayerID = player.StablePlayerId,
                });
            }
        }

        private static void CorrectLocalPlayerTransform(SnapshotData snapshot, PlayerSpawnManager spawnManager)
        {
            if (spawnManager == null || snapshot.Players == null) return;

            string localId = spawnManager.MyID;
            if (string.IsNullOrEmpty(localId)) return;

            PlayerSnapshot localSnapshot = snapshot.Players.Find(p => p != null && p.StablePlayerId == localId);
            if (localSnapshot == null) return;

            // RespawnPlayer는 리스폰 포인트/카메라/입력/포션 탑승 상태를 초기화하는 기존 경로다.
            // 스냅샷 위치로 정렬하기 위해 임시 Transform을 넘기며, 스테이지 시작 직후 보정이라는 부작용을 감수한다.
            GameObject spawnPoint = new("ReconnectSnapshotSpawnPoint");

            try
            {
                spawnPoint.transform.SetPositionAndRotation(
                    DataConverter.NumericsToUnity(localSnapshot.Position),
                    DataConverter.NumericsToUnity(localSnapshot.Rotation));

                if (!spawnManager.RespawnPlayer(localId, spawnPoint.transform))
                {
                    Debug.LogWarning($"[Reconnect] 자기 플레이어 위치 보정 실패 (player={localId})");
                }
            }
            finally
            {
                UnityEngine.Object.Destroy(spawnPoint);
            }
        }

        // ===== (2) 엔티티 생성 =====

        private static bool SpawnSnapshotEntities(
            SnapshotData snapshot,
            ObjectNetworkRouter objectRouter,
            MapObjNetworkRouter mapObjRouter)
        {
            bool hasIngredientSpawns = false;

            if (snapshot.Entities == null) return hasIngredientSpawns;

            // 재생 이벤트에 기록된 스폰 위치를 우선 사용한다 (스냅샷에는 Transform이 없다)
            Dictionary<long, ReplayEventSnapshot> replaySpawns = new();
            if (snapshot.ReplayEvents != null)
            {
                foreach (ReplayEventSnapshot replay in snapshot.ReplayEvents)
                {
                    if (replay == null) continue;
                    if (replay.Kind != ReplayEventKind.ToolSpawn && replay.Kind != ReplayEventKind.ConveySpawn) continue;
                    replaySpawns[replay.EntityId] = replay;
                }
            }

            // 도구를 먼저 생성한다 (컨테이너가 자식보다 먼저 존재해야 부모 적용이 가능)
            foreach (EntitySnapshot entity in snapshot.Entities)
            {
                if (entity == null || entity.EntityId <= 0) continue;
                if (entity.Kind != SnapshotEntityKind.Tool) continue;
                if (!Define.TryGetEntityCategory((Define.eToolId)entity.ToolId, out _)) continue; // 고정 도구는 씬 오브젝트가 담당
                if (ExistsLocalEntity(objectRouter, mapObjRouter, entity.EntityId)) continue;

                Vector3 position = ResolveSpawnPosition(snapshot, entity, replaySpawns, objectRouter, mapObjRouter);
                Quaternion rotation = ResolveSpawnRotation(replaySpawns, entity.EntityId);

                ToolSpawnPacket packet = new()
                {
                    EntityId = entity.EntityId,
                    ToolId = entity.ToolId,
                    Position = ProtocolTypeConverter.ToNumericsVector3(position),
                    Quaternion = ProtocolTypeConverter.ToNumericsQuaternion(rotation),
                };

                ServerManager.Instance.DispatchPacket(
                    PacketId.S_ToolSpawn,
                    new ReadOnlyMemory<byte>(MemoryPackSerializer.Serialize(packet)));
            }

            // 재료/요리를 생성한다
            foreach (EntitySnapshot entity in snapshot.Entities)
            {
                if (entity == null || entity.EntityId <= 0) continue;
                if (entity.Kind != SnapshotEntityKind.Ingredient) continue;
                if (ExistsLocalEntity(objectRouter, mapObjRouter, entity.EntityId)) continue;

                // 유예 창 동안 벨트에서 스폰된 재료는 ConveyId가 있어야 벨트 이동이 복원된다
                if (replaySpawns.TryGetValue(entity.EntityId, out ReplayEventSnapshot conveySpawn) &&
                    conveySpawn.Kind == ReplayEventKind.ConveySpawn)
                {
                    IngredientConveySpawnPacket conveyPacket = new()
                    {
                        EntityId = entity.EntityId,
                        IngredientId = entity.IngredientId,
                        ConveyId = conveySpawn.ConveyId,
                        Position = conveySpawn.Position,
                        Quaternion = conveySpawn.Rotation,
                    };

                    ServerManager.Instance.DispatchPacket(
                        PacketId.S_IngraedientConveySpawn,
                        new ReadOnlyMemory<byte>(MemoryPackSerializer.Serialize(conveyPacket)));
                    hasIngredientSpawns = true;
                    continue;
                }

                Vector3 position = ResolveSpawnPosition(snapshot, entity, replaySpawns, objectRouter, mapObjRouter);
                Quaternion rotation = ResolveSpawnRotation(replaySpawns, entity.EntityId);

                IngredientSpawnPacket packet = new()
                {
                    EntityId = entity.EntityId,
                    IngredientID = entity.IngredientId,
                    Position = ProtocolTypeConverter.ToNumericsVector3(position),
                    Quaternion = ProtocolTypeConverter.ToNumericsQuaternion(rotation),
                };

                ServerManager.Instance.DispatchPacket(
                    PacketId.S_IngredientSpawn,
                    new ReadOnlyMemory<byte>(MemoryPackSerializer.Serialize(packet)));
                hasIngredientSpawns = true;
            }

            return hasIngredientSpawns;
        }

        private static Vector3 ResolveSpawnPosition(
            SnapshotData snapshot,
            EntitySnapshot entity,
            Dictionary<long, ReplayEventSnapshot> replaySpawns,
            ObjectNetworkRouter objectRouter,
            MapObjNetworkRouter mapObjRouter)
        {
            // 1) 재생 이벤트의 원본 위치 (스냅샷에 Transform이 없는 값의 유일한 근거)
            if (replaySpawns.TryGetValue(entity.EntityId, out ReplayEventSnapshot replay))
            {
                return ProtocolTypeConverter.ToUnityVector3(replay.Position);
            }

            // 2) 부모가 클라에 있으면 그 위치를 임시 스폰 지점으로 사용한다
            //    (부모 적용 단계에서 컨테이너/플레이어 보유 위치로 다시 정렬된다)
            if (entity.ParentEntityId > 0)
            {
                if (TryGetLocalCatchable(objectRouter, entity.ParentEntityId, out CatchableObj parentCatchable))
                {
                    return parentCatchable.transform.position;
                }

                if (snapshot.Players != null)
                {
                    PlayerSnapshot parentPlayer = snapshot.Players.Find(p => p != null && p.EntityId == entity.ParentEntityId);
                    if (parentPlayer != null) return DataConverter.NumericsToUnity(parentPlayer.Position);
                }

                if (TryGetMapObject(mapObjRouter, entity.ParentEntityId, out MapObjInteraction parentMapObj))
                {
                    return parentMapObj.transform.position;
                }
            }

            // 3) 근거 없음 - 부모 적용/재생 이벤트가 뒤에서 위치를 확정한다
            return Vector3.zero;
        }

        private static Quaternion ResolveSpawnRotation(Dictionary<long, ReplayEventSnapshot> replaySpawns, long entityId)
        {
            if (replaySpawns.TryGetValue(entityId, out ReplayEventSnapshot replay))
            {
                return DataConverter.NumericsToUnity(replay.Rotation);
            }

            return Quaternion.identity;
        }

        /// <summary>
        /// 스냅샷이 조리 중이 아닌 솥의 로컬 Cooking 상태를 초기화한다.
        /// 서버는 조리 완료 시 S_PotCookComplete/배출 이벤트를 브로드캐스트하므로, 유예 창에 끊긴 클라는
        /// 그 이벤트를 놓쳐 솥이 계속 Cooking 상태로 남을 수 있다.
        /// Pot.ResetClientStage는 저장 목록만 비우므로, 같은 자식에 대한 실제 부모 변경이
        /// ObjectNetworkRouter.ApplyParentChange의 previousParentId==parentEntityId 단락에 걸리지 않도록
        /// 자식 부모 해제(0) 핸들러 → 솥 리셋 → 실제 부모 적용 순서를 큐잉한다.
        /// </summary>
        private void QueueStalePotReset(int generation, SnapshotData snapshot, MapObjNetworkRouter mapObjRouter)
        {
            HashSet<long> potIds = CollectStalePotResetIds(snapshot, mapObjRouter);
            if (potIds.Count == 0) return;

            HashSet<long> snapshotEntityIds = new();
            if (snapshot.Entities != null)
            {
                foreach (EntitySnapshot entity in snapshot.Entities)
                {
                    if (entity != null && entity.EntityId > 0) snapshotEntityIds.Add(entity.EntityId);
                }
            }

            WorldStatePacket detachPacket = new();

            foreach (EntitySnapshot pot in snapshot.Entities)
            {
                if (pot == null || !potIds.Contains(pot.EntityId) || pot.ChildEntityIds == null) continue;

                foreach (long childId in pot.ChildEntityIds)
                {
                    // 스냅샷에 남아 있는 자식만 재등록 대상이다 (정리된 자식은 S_EntityDestroy가 처리)
                    if (!snapshotEntityIds.Contains(childId)) continue;

                    detachPacket.ParentChangedEntities.Add(new EntityChangeParentPacket
                    {
                        EntityId = childId,
                        ParentEntityId = 0,
                    });
                }
            }

            if (detachPacket.ParentChangedEntities.Count > 0)
            {
                Dispatch(PacketId.S_WorldState, detachPacket);
            }

            // 부모 해제 핸들러 뒤에 실행되어야 한다. 이후 QueueContainmentState의 실제 부모 변경이 재등록한다
            PushGuarded(generation, () => ResetStalePotCooking(potIds, mapObjRouter));
        }

        private static HashSet<long> CollectStalePotResetIds(SnapshotData snapshot, MapObjNetworkRouter mapObjRouter)
        {
            HashSet<long> potIds = new();
            if (snapshot.Entities == null || mapObjRouter == null) return potIds;

            foreach (EntitySnapshot entity in snapshot.Entities)
            {
                if (entity == null || entity.Kind != SnapshotEntityKind.Tool) continue;
                if (entity.ToolId != (int)Define.eToolId.Pot) continue;
                if (entity.CookRemainingMs > 0) continue;
                if (!mapObjRouter.TryGetMapObject(entity.EntityId, out PotInteraction pot) || pot == null) continue;
                if (pot.State != PotState.Cooking) continue;

                potIds.Add(entity.EntityId);
            }

            return potIds;
        }

        private static void ResetStalePotCooking(HashSet<long> potIds, MapObjNetworkRouter mapObjRouter)
        {
            if (mapObjRouter == null) return;

            foreach (long potId in potIds)
            {
                if (mapObjRouter.TryGetMapObject(potId, out PotInteraction pot) && pot != null)
                {
                    pot.ResetClientStage();
                }
            }
        }

        // ===== (3)(4) 부모/픽업/컨테이너 진입 =====
        private void QueueContainmentState(SnapshotData snapshot, bool onlyContained)
        {
            if (snapshot.Entities == null) return;

            Dictionary<long, EntitySnapshot> entityById = new();
            foreach (EntitySnapshot entity in snapshot.Entities)
            {
                if (entity != null && entity.EntityId > 0) entityById[entity.EntityId] = entity;
            }

            WorldStatePacket parentPacket = new();
            List<EntityPickupPacket> pickups = new();

            HashSet<long> addedParentIds = new();

            // 컨테이너의 ChildEntityIds 순서를 보존한다 (Pot의 recipeObjects/cookingBowl 순서에 영향)
            foreach (EntitySnapshot container in snapshot.Entities)
            {
                if (container == null || container.ChildEntityIds == null) continue;

                foreach (long childId in container.ChildEntityIds)
                {
                    if (!entityById.TryGetValue(childId, out EntitySnapshot child) || child == null) continue;
                    if (!IsCatchableSnapshotEntity(child)) continue;

                    AddParentChange(parentPacket, child);
                    addedParentIds.Add(childId);
                }
            }

            // 컨테이너 목록에 없는 엔티티도 최종 부모 상태로 정렬한다
            foreach (EntitySnapshot entity in snapshot.Entities)
            {
                if (entity == null || entity.EntityId <= 0) continue;
                if (addedParentIds.Contains(entity.EntityId)) continue;
                if (!IsCatchableSnapshotEntity(entity)) continue;

                if (onlyContained && !IsContainedOrHeld(entity)) continue;

                AddParentChange(parentPacket, entity);
            }

            foreach (EntitySnapshot entity in snapshot.Entities)
            {
                if (entity == null || entity.EntityId <= 0) continue;
                if (string.IsNullOrEmpty(entity.ParentPlayerId)) continue;

                pickups.Add(new EntityPickupPacket
                {
                    EntityId = entity.EntityId,
                    PlayerID = entity.ParentPlayerId,
                });
            }

            if (parentPacket.ParentChangedEntities.Count > 0)
            {
                Dispatch(PacketId.S_WorldState, parentPacket);
            }

            if (pickups.Count > 0)
            {
                WorldStatePacket pickupPacket = new();
                pickupPacket.PickupEntities.AddRange(pickups);
                Dispatch(PacketId.S_WorldState, pickupPacket);
            }

            // 플레이어 컨테이너(솥/오븐/쓰레기통) 진입 - 플레이어 스냅샷의 부모 EntityId를 사용한다
            if (snapshot.Players != null)
            {
                foreach (PlayerSnapshot player in snapshot.Players)
                {
                    if (player == null || string.IsNullOrEmpty(player.StablePlayerId)) continue;
                    if (player.ParentEntityId <= 0) continue;

                    ToolPlayerEnterPacket enterPacket = new()
                    {
                        ToolEntityId = player.ParentEntityId,
                        PlayerId = player.StablePlayerId,
                    };

                    Dispatch(PacketId.S_ToolPlayerEnter, enterPacket);
                }
            }
        }

        private static void AddParentChange(WorldStatePacket parentPacket, EntitySnapshot entity)
        {
            // 플레이어에게 들려 있는 엔티티는 PickupEntities가 보유 상태를 담당하므로 부모 해제(0)만 보낸다
            long parentEntityId = string.IsNullOrEmpty(entity.ParentPlayerId)
                ? Math.Max(0, entity.ParentEntityId)
                : 0;

            parentPacket.ParentChangedEntities.Add(new EntityChangeParentPacket
            {
                EntityId = entity.EntityId,
                ParentEntityId = parentEntityId,
            });
        }

        private static bool IsContainedOrHeld(EntitySnapshot entity)
        {
            return entity.ParentEntityId > 0 || !string.IsNullOrEmpty(entity.ParentPlayerId);
        }

        private static bool IsCatchableSnapshotEntity(EntitySnapshot entity)
        {
            if (entity.Kind == SnapshotEntityKind.Ingredient) return true;
            if (entity.Kind != SnapshotEntityKind.Tool) return false;

            // 이동식 도구만 ObjectNetworkRouter가 관리한다 (고정 도구는 MapObjInteraction)
            return Define.TryGetEntityCategory((Define.eToolId)entity.ToolId, out _);
        }

        // ===== (5) 조리 =====

        private void QueueCookState(
            SnapshotData snapshot,
            ObjectNetworkRouter objectRouter,
            MapObjNetworkRouter mapObjRouter)
        {
            if (snapshot.Entities == null) return;

            foreach (EntitySnapshot entity in snapshot.Entities)
            {
                if (entity == null || entity.EntityId <= 0) continue;
                if (entity.Kind != SnapshotEntityKind.Tool || entity.CookRemainingMs <= 0) continue;

                // 이동식 도구(팬)와 씬 고정 조리 도구(솥/오븐) 모두 복원 대상이다
                if (!ExistsLocalEntity(objectRouter, mapObjRouter, entity.EntityId)) continue;

                CookStartPacket packet = new()
                {
                    ToolEntityId = entity.EntityId,
                    CookingTimeMs = entity.CookRemainingMs,
                };

                Dispatch(PacketId.S_CookStart, packet);
            }

            WorldStatePacket cookPacket = new();

            // 부모 도구의 종류를 확인해 조리 도구(팬/솥/오븐)에만 완료를 전달한다.
            // 그릇/플레이어 부모에 완료 패킷을 보내면 소비부가 대상 미발견 오류를 남기기 때문이다
            Dictionary<long, int> toolIdByEntityId = new();
            foreach (EntitySnapshot tool in snapshot.Entities)
            {
                if (tool != null && tool.Kind == SnapshotEntityKind.Tool) toolIdByEntityId[tool.EntityId] = tool.ToolId;
            }

            foreach (EntitySnapshot entity in snapshot.Entities)
            {
                if (entity == null || entity.EntityId <= 0) continue;
                if (entity.Kind != SnapshotEntityKind.Ingredient) continue;
                if (!ExistsLocalEntity(objectRouter, mapObjRouter, entity.EntityId)) continue;

                if (entity.ProcessState != IngredientState.None)
                {
                    // 가열/손질 완료 상태 - 부모가 조리 도구면 도구에도 완료를 알린다 (도구 게이지 정리)
                    long toolEntityId = 0;
                    if (entity.ParentEntityId > 0 && string.IsNullOrEmpty(entity.ParentPlayerId) &&
                        toolIdByEntityId.TryGetValue(entity.ParentEntityId, out int parentToolId) &&
                        IsCookingToolId(parentToolId))
                    {
                        toolEntityId = entity.ParentEntityId;
                    }

                    cookPacket.CookCompleteIngredients.Add(new CookCompletePacket
                    {
                        ToolEntityId = toolEntityId,
                        IngredientEntityId = entity.EntityId,
                        CookType = entity.ProcessState,
                        EjectSeed = 0,
                    });
                }
                else if (entity.IngredientHp > 0)
                {
                    // 손질 진행 중 - 스냅샷의 IngredientHp는 최대 HP 정보가 없어 비율을 복원할 수 없다.
                    // 기존 소비 경로가 받는 Process 값은 1로 두고, 정확한 진행도는 다음 타격 이벤트에서 수렴한다.
                    cookPacket.CookProcessIngredients.Add(new CookProcessPacket
                    {
                        EntityId = entity.EntityId,
                        Process = 1f,
                    });
                }
            }

            if (cookPacket.CookCompleteIngredients.Count > 0 || cookPacket.CookProcessIngredients.Count > 0)
            {
                Dispatch(PacketId.S_WorldState, cookPacket);
            }
        }

        /// <summary>일반 조리 도구 ToolId (서버 GenerateTool 기준: 팬/솥/오븐)</summary>
        private static bool IsCookingToolId(int toolId)
        {
            return toolId == (int)Define.eToolId.FryingPan ||
                   toolId == (int)Define.eToolId.Pot ||
                   toolId == (int)Define.eToolId.Oven;
        }

        // ===== (6) 플레이어 상태 =====

        private void QueuePlayerState(SnapshotData snapshot, PlayerSpawnManager spawnManager)
        {
            if (snapshot.Players == null) return;

            WorldStatePacket packet = new();

            foreach (PlayerSnapshot player in snapshot.Players)
            {
                if (player == null || string.IsNullOrEmpty(player.StablePlayerId)) continue;

                packet.Players.Add(new PlayerMovementPacket
                {
                    PlayerId = player.StablePlayerId,
                    Position = player.Position,
                    Rotation = player.Rotation,
                    CombinedState = player.State,
                });

                packet.PlayerHps.Add(new PlayerHpPacket
                {
                    PlayerId = player.StablePlayerId,
                    Hp = player.Hp,
                });
            }

            if (packet.Players.Count > 0 || packet.PlayerHps.Count > 0)
            {
                Dispatch(PacketId.S_WorldState, packet);
            }

            // 자기 플레이어는 PlayerNetworkRouter가 원격 상태 적용에서 제외하므로 래그돌을 직접 진입시킨다
            if (spawnManager == null) return;

            string localId = spawnManager.MyID;
            if (string.IsNullOrEmpty(localId)) return;

            PlayerSnapshot localSnapshot = snapshot.Players.Find(p => p != null && p.StablePlayerId == localId);
            if (localSnapshot == null || localSnapshot.State.PhysicalMode != Protocol.PlayerPhysicalMode.Ragdoll) return;
            if (!spawnManager.TryGetPlayer(localId, out PlayerBrain localPlayer) || localPlayer == null) return;
            if (localPlayer.StateResolver is not LocalPlayerStateResolver localResolver) return;

            localResolver.EnterRagdoll(true);
        }

        // ===== (7) 문 =====

        private void ApplyDoorState(SnapshotData snapshot)
        {
            if (snapshot.Doors == null) return;

            // 스냅샷에 열린 문이 없으면 초기 로비(서버 문 상태는 닫힘이지만 클라 로비 문은 열린 기본 상태)일 수 있다.
            // 이때 닫힘을 그대로 적용하면 로비 문이 닫혀 진행이 막히므로, 권위 있는 열림 상태가 있을 때만 반영한다.
            DoorSnapshot openDoor = snapshot.Doors.Find(d => d != null && d.IsOpen);
            if (openDoor == null) return;

            Door[] doors = UnityEngine.Object.FindObjectsByType<Door>(
                FindObjectsInactive.Include, FindObjectsSortMode.None);

            if (doors == null || doors.Length == 0)
            {
                Debug.LogWarning("[Reconnect] Door 오브젝트를 찾지 못했습니다");
                return;
            }

            foreach (DoorSnapshot doorSnapshot in snapshot.Doors)
            {
                if (doorSnapshot == null) continue;

                Door door = FindDoor(doors, doorSnapshot.DoorId);
                if (door == null) continue;

                if (doorSnapshot.IsOpen)
                {
                    // Open()은 로컬 테스트로 비활성화된 문도 다시 활성화한다
                    if (!door.gameObject.activeSelf) door.Open();
                    door.OpenImmediate();
                }
                else
                {
                    // OpenRemainingMs(열림 카운트다운)는 무시한다 - 서버가 만료 시 S_OpenDoor를 브로드캐스트해 수렴한다
                    door.CloseImmediate();
                }
            }
        }

        private static Door FindDoor(Door[] doors, DoorId doorId)
        {
            string targetName = doorId == DoorId.Lobby ? "LobbyDoor" : "KitchenDoor";

            foreach (Door door in doors)
            {
                if (door != null && door.gameObject.name == targetName) return door;
            }

            return null;
        }

        // ===== (8) 퇴장 트리거 =====

        private void ApplyLeaveRoomTrigger(SnapshotData snapshot)
        {
            if (snapshot.Entities == null) return;

            EntitySnapshot triggerSnapshot = null;
            foreach (EntitySnapshot entity in snapshot.Entities)
            {
                if (entity != null && entity.LeaveRoomTrigger != null)
                {
                    triggerSnapshot = entity;
                    break;
                }
            }

            if (triggerSnapshot == null) return;

            LeaveRoomTriggerInteraction[] triggers = UnityEngine.Object.FindObjectsByType<LeaveRoomTriggerInteraction>(
                FindObjectsInactive.Include, FindObjectsSortMode.None);

            if (triggers == null || triggers.Length == 0)
            {
                Debug.LogWarning("[Reconnect] LeaveRoomTriggerInteraction을 찾지 못했습니다");
                return;
            }

            LeaveRoomTriggerSnapshot triggerState = triggerSnapshot.LeaveRoomTrigger;
            foreach (LeaveRoomTriggerInteraction trigger in triggers)
            {
                if (trigger == null) continue;

                trigger.SetNetworkId(triggerSnapshot.EntityId);
                trigger.ApplyState(triggerState.State, triggerState.RevertRemainingMs);
            }
        }

        // ===== (10) 스테이지 =====

        private void QueueStageState(int generation, SnapshotData snapshot, bool stageHandledEarly)
        {
            // 전환 상태(StageRunning=true + 정산 활성)는 1단계에서 StageSet/Start를 선처리해
            // IsSettlementActive를 해제했다. 같은 스테이지 상태를 두 번 큐잉하지 않고 PendingMoney만 이어 적용한다
            if (stageHandledEarly)
            {
                // 1단계에서 StageStart가 이미 실행되어 Run(activeRunNumber)이 만들어진 뒤이므로
                // PendingMoney를 바로 적용해도 무시되지 않는다
                Dispatch(PacketId.S_RoomPendingMoney, new RoomPendingMoneyPacket { Money = snapshot.PendingMoney });
                return;
            }

            int stageNumber = ResolveStageNumber(snapshot);

            Dispatch(PacketId.S_StageSet, new StageSetPacket { StageNum = stageNumber });

            if (snapshot.StageRunning)
            {
                // 정산 확인 대기(stageEndPending) 상태로 끊겼다면 StageSelectionSession.OnStageStart 가드를 통과하지 못한다.
                // 기존 공개 API로 로비 상태를 거쳐 stageEndPending을 해제한 뒤 Start를 합성한다
                PushGuarded(generation, NotifyLobbyState);
                Dispatch(PacketId.S_StageStart, new StageStartPacket { StageNum = stageNumber });
            }
            else
            {
                // 스테이지가 끝난 스냅샷 - 로컬 스테이지 상태를 먼저 정리한다.
                // 큐잉된 핸들러 잡(엔티티 생성/부모/조리) 뒤에 실행되어야 하므로 PushJob으로 순서를 맞춘다.
                PushGuarded(generation, ResetLocalStage);

                if (snapshot.StageResult != null)
                {
                    // 이미 정산 화면에서 끊긴 경우 stageEndPending/activeRunNumber가 남아 있어 결과가 무시될 수 있다.
                    // 로비 상태를 거쳐 가드를 초기화한 뒤 Start→Result로 정산 상태를 다시 만든다
                    PushGuarded(generation, NotifyLobbyState);
                }
            }

            // StageStart가 Run(activeRunNumber)을 만든 뒤 적용해야 PendingMoney가 무시되지 않는다
            Dispatch(PacketId.S_RoomPendingMoney, new RoomPendingMoneyPacket { Money = snapshot.PendingMoney });

            if (snapshot.StageRunning) return;

            if (snapshot.StageResult == null)
            {
                // 로비 문이 열린 스냅샷만 복귀 완료 상태다. 문이 닫힌 정산 유예 구간은 실제 S_StageResult가
                // 도착할 때 기존 정산 경로가 처리하므로 여기서 복귀를 트리거하지 않는다
                if (IsLobbyDoorOpen(snapshot))
                {
                    QueueLobbyMoveOrFallback(generation);
                }

                return;
            }

            // 정산 결과 확인 대기 - S_StageResult 소비 가드(stageEndPending || IsStageRunning)를 통과시키기 위해
            // Start를 선행 합성한다. 이후 RoomHudSession/RoomHudState가 정산 상태로 전환된다.
            Dispatch(PacketId.S_StageStart, new StageStartPacket { StageNum = stageNumber });

            StageResultPacket resultPacket = new()
            {
                PendingMoney = snapshot.StageResult.PendingMoney,
                Money = snapshot.StageResult.Money,
                IsSuccess = snapshot.StageResult.IsSuccess,
            };

            if (snapshot.StageResult.Titles != null)
            {
                resultPacket.Titles.AddRange(snapshot.StageResult.Titles);
            }

            Dispatch(PacketId.S_StageResult, resultPacket);
        }

        /// <summary>
        /// 정산 스냅샷의 Stage는 서버가 정산 시점에 올리지 않고, 전원 확인 후 ReturnToLobby에서 한 번만 올린다.
        /// 따라서 스냅샷의 Stage를 그대로 사용한다.
        /// </summary>
        private static int ResolveStageNumber(SnapshotData snapshot)
        {
            return snapshot.Stage;
        }

        /// <summary>
        /// 로비 복귀 완료 스냅샷에서 정상 복귀 흐름을 재개한다.
        /// StageReturnFlow가 정산 phase면 S_LobbyMove를 합성 재주입하고, stageEndPending이 false로 남아
        /// 패킷이 소비되지 않은 경우를 대비해 짧은 지연 후 public API 직접 복귀를 폴백으로 시도한다.
        /// 정산 phase가 아니면(결과를 놓친 상태) 기존 복귀 흐름을 태울 수 없으므로 로비 HUD만 수렴시킨다.
        /// </summary>
        private void QueueLobbyMoveOrFallback(int generation)
        {
            StageReturnFlow flow = StageReturnFlow.Instance;
            bool canReturn = flow != null &&
                (flow.State.Phase == StageReturnPhase.Settlement ||
                 flow.State.Phase == StageReturnPhase.WaitingForServer);

            if (!canReturn)
            {
                Debug.LogWarning("[Reconnect] S_LobbyMove를 소비할 정산 상태가 아니어서 로비 HUD만 수렴시킵니다");
                PushGuarded(generation, NotifyLobbyState);
                return;
            }

            Dispatch(PacketId.S_LobbyMove, new LobbyMovePacket());

            // S_LobbyMove 핸들러(JobWorker FIFO) 뒤에 실행되는 폴백 감시
            ServerManager.Instance.PushJob(() =>
            {
                if (generation != _generation) return;
                _ = LobbyMoveFallbackAsync(generation);
            });
        }

        private async UniTaskVoid LobbyMoveFallbackAsync(int generation)
        {
            try
            {
                // S_LobbyMove 정상 경로가 ReturnToLobby를 시작할 시간을 준다
                await UniTask.Delay(500, DelayType.UnscaledDeltaTime);

                if (generation != _generation) return;

                TryDirectLobbyReturn();
            }
            catch (Exception ex)
            {
                // 폴백 실패는 전체 적용 실패로 처리하지 않는다 (정상 S_LobbyMove 경로가 이미 진행됐을 수 있음)
                Debug.LogWarning($"[Reconnect] S_LobbyMove 폴백 예외 - {ex.GetType().Name}: {ex.Message}");
            }
        }

        /// <summary>
        /// S_LobbyMove가 stageEndPending 가드로 무시된 경우를 위한 public API 직접 복귀 경로.
        /// 정산 phase일 때만 동작하며, 이미 정상 경로가 Returning으로 전환됐다면 아무 것도 하지 않는다.
        /// </summary>
        private static void TryDirectLobbyReturn()
        {
            StageReturnFlow flow = StageReturnFlow.Instance;
            if (flow == null) return;
            if (flow.State.Phase != StageReturnPhase.Settlement &&
                flow.State.Phase != StageReturnPhase.WaitingForServer) return;

            PlayerSpawnManager players = PlayerSpawnManager.Instance;
            RoomHudSession room = RoomHudSession.Instance;
            if (players == null || room == null) return;

            if (!players.TryGetLobbyReturnSpawns(room.Lobby.Players, out Dictionary<string, Pose> poses, out string issue))
            {
                Debug.LogWarning($"[Reconnect] S_LobbyMove 폴백 실패 - {issue}");
                return;
            }

            if (!flow.ConfirmLobbyReturn(poses))
            {
                Debug.LogWarning("[Reconnect] S_LobbyMove 폴백 ConfirmLobbyReturn 실패");
            }
        }

        private static bool IsLobbyDoorOpen(SnapshotData snapshot)
        {
            if (snapshot.Doors == null) return false;

            foreach (DoorSnapshot door in snapshot.Doors)
            {
                if (door != null && door.DoorId == DoorId.Lobby && door.IsOpen) return true;
            }

            return false;
        }

        private static void NotifyLobbyState()
        {
            RoomHudSession.Instance.NotifyLobbyReturned();
        }

        /// <summary>
        /// StageReturnFlow.ResetLocalStage와 동일한 공개 API 조합으로 로컬 스테이지 상태를 초기화한다.
        /// MapObjNetworkRouter.ResetStageRegistration까지 호출해 다음 키친 문 열림에서 고정 도구가 새 ID로 재등록되게 한다.
        /// </summary>
        private static void ResetLocalStage()
        {
            // 들고 있던 물체가 풀 반환된 엔티티를 계속 참조하지 않도록 먼저 놓는다
            PlayerSpawnManager spawnManager = PlayerSpawnManager.Instance;
            if (spawnManager != null)
            {
                foreach (PlayerBrain player in spawnManager.Players)
                {
                    if (player?.Interact == null) continue;
                    CatchableObj held = player.Interact.HeldObj;
                    if (held != null) player.Interact.ApplyHeldDrop(held);
                }
            }

            SubmitTriggerZone.ResetAllClientStageState();

            foreach (IngredientSpawnProcessor processor in UnityEngine.Object.FindObjectsByType<IngredientSpawnProcessor>(
                         FindObjectsInactive.Include, FindObjectsSortMode.None))
            {
                processor?.ClearPending();
            }

            foreach (MonoBehaviour behaviour in UnityEngine.Object.FindObjectsByType<MonoBehaviour>(
                         FindObjectsInactive.Include, FindObjectsSortMode.None))
            {
                if (behaviour is not IClientStageResettable resettable) continue;

                try
                {
                    resettable.ResetClientStage();
                }
                catch (Exception ex)
                {
                    Debug.LogException(ex, behaviour);
                }
            }

            foreach (ObjectNetworkRouter router in UnityEngine.Object.FindObjectsByType<ObjectNetworkRouter>(
                         FindObjectsInactive.Include, FindObjectsSortMode.None))
            {
                router?.ResetClientStage();
            }

            // 다음 스테이지의 S_OpenDoor(Kitchen) 등록 주기에서 새 서버 EntityId를 받도록 등록을 비운다
            foreach (MapObjNetworkRouter router in UnityEngine.Object.FindObjectsByType<MapObjNetworkRouter>(
                         FindObjectsInactive.Include, FindObjectsSortMode.None))
            {
                router?.ResetStageRegistration();
            }
        }

        // ===== (11) 주문 =====

        private void QueueDishOrders(SnapshotData snapshot)
        {
            // 스테이지가 끝났거나 정산 결과가 있는 스냅샷의 DishOrders는 취소된 핸들(RemainingMs=0)을 포함할 수 있고,
            // 재주입하면 다음 스테이지 unpause 시 이전 주문 카드가 되살아난다. 진행 중 스테이지만 반영한다
            if (!snapshot.StageRunning || snapshot.StageResult != null) return;
            if (snapshot.DishOrders == null || snapshot.DishOrders.Count == 0) return;

            foreach (DishSnapshot dish in snapshot.DishOrders)
            {
                if (dish == null || dish.RemainingMs <= 0) continue;

                // 남은 시간은 미반영 - 다음 서버 이벤트(성공/실패/새 주문)로 자연 수렴한다
                Dispatch(PacketId.S_DishState, new DishStatePacket
                {
                    RecipeId = dish.RecipeId,
                    State = DishState.Order,
                });
            }
        }

        /// <summary>스테이지 종료 스냅샷에서 이전 주문 카드가 로비에 남지 않도록 정리한다.</summary>
        private void QueueLobbyOrderClear(int generation, SnapshotData snapshot)
        {
            if (snapshot.StageRunning) return;
            if (snapshot.StageResult != null) return; // 정산 UI 전환이 기존 경로에서 정리한다

            // 정산 유예 구간(로비 문이 닫힘)은 실제 결과 수신 시 기존 경로가 정리하므로 건드리지 않는다
            if (!IsLobbyDoorOpen(snapshot)) return;

            // DishOrderManager의 공개 API로 주문/수신 큐를 비운다 (다음 스테이지 시작 시 해제된다)
            PushGuarded(generation, () => DishOrderManager.Instance?.SetStagePresentationPaused(true));
        }

        // ===== (13) 특수재료 효과 =====

        private void QueueIngredientEffects(SnapshotData snapshot)
        {
            if (snapshot.Entities == null) return;

            foreach (EntitySnapshot entity in snapshot.Entities)
            {
                if (entity == null || entity.EntityId <= 0) continue;
                if (entity.Kind != SnapshotEntityKind.Ingredient) continue;
                if (entity.Effect == null) continue;

                // 현재 서버 스냅샷의 TryGetEffectState는 토마토/연어만 Effect를 채운다.
                // 오징어/옥수수 분기는 서버가 RemainingMs/TargetPlayerId를 제공할 때 동작하는 방어적 경로다.
                if (entity.IngredientId == (int)Define.eIngredient.Squid &&
                    entity.Effect.RemainingMs > 0 && !string.IsNullOrEmpty(entity.Effect.TargetPlayerId))
                {
                    IngredientSquidPacket packet = new()
                    {
                        EntityId = entity.EntityId,
                        BlindDurationMs = entity.Effect.RemainingMs,
                    };
                    packet.PlayerIds.Add(entity.Effect.TargetPlayerId);

                    Dispatch(PacketId.S_IngredientSquid, packet);
                    continue;
                }

                if (entity.IngredientId == (int)Define.eIngredient.Nalchi)
                {
                    Dispatch(PacketId.S_IngredientActivation, new IngredientActivationPacket
                    {
                        EntityId = entity.EntityId,
                        State = entity.Effect.State,
                        DurationMs = entity.Effect.RemainingMs,
                    });
                    continue;
                }

                if (entity.IngredientId == (int)Define.eIngredient.Corn && entity.Effect.RemainingMs > 0)
                {
                    Dispatch(PacketId.S_IngredientCornStart, new IngredientCornExplodeStartPacket
                    {
                        EntityId = entity.EntityId,
                        ExplosionDelayMs = entity.Effect.RemainingMs,
                    });
                }

                // 일반 활성화(State=Active/Stunned 등)는 클라 핸들러가 없어 적용하지 않는다 (자연 수렴)
            }
        }

        // ===== (14) 재생 이벤트 =====

        private void QueueReplayEvents(
            SnapshotData snapshot,
            ObjectNetworkRouter objectRouter,
            MapObjNetworkRouter mapObjRouter)
        {
            if (snapshot.ReplayEvents == null || snapshot.ReplayEvents.Count == 0) return;

            // 스테이지 종료/정산 중에는 스냅샷 정리 상태가 우선이다
            if (!snapshot.StageRunning || StageReturnFlow.IsSettlementActive)
            {
                if (!_replaySkipLogged)
                {
                    _replaySkipLogged = true;
                    Debug.Log("[Reconnect] 스테이지 종료/정산 상태이므로 재생 이벤트를 적용하지 않습니다");
                }

                return;
            }

            List<ReplayEventSnapshot> events = new(snapshot.ReplayEvents);
            events.Sort(static (left, right) => left.RecordedAtMs.CompareTo(right.RecordedAtMs));

            foreach (ReplayEventSnapshot replay in events)
            {
                if (replay == null || replay.Kind == ReplayEventKind.None) continue;

                switch (replay.Kind)
                {
                    case ReplayEventKind.Throw:
                        if (!TryGetLocalCatchable(objectRouter, replay.EntityId, out _)) continue;

                        Dispatch(PacketId.S_EntityThrow, new EntityThrowPacket
                        {
                            EntityId = replay.EntityId,
                            Position = replay.Position,
                            Velocity = replay.Velocity,
                        });
                        break;

                    case ReplayEventKind.PanEject:
                        // 팬은 씬 고정 오브젝트가 아니라 ObjectNetworkRouter가 관리하는 이동식 도구다
                        if (!TryGetLocalCatchable(objectRouter, replay.EntityId, out CatchableObj panCatchable) ||
                            !panCatchable.TryGetComponent(out PanInteraction _)) continue;
                        if (!TryGetLocalCatchable(objectRouter, replay.RelatedEntityId, out _)) continue;

                        Dispatch(PacketId.S_PanEject, new PanEjectPacket
                        {
                            PanEntityId = replay.EntityId,
                            IngredientEntityId = replay.RelatedEntityId,
                            Position = replay.Position,
                            EjectSeed = replay.Seed,
                        });
                        break;

                    case ReplayEventKind.PotEject:
                        if (!TryGetMapObject(mapObjRouter, replay.EntityId, out MapObjInteraction potObj) ||
                            potObj is not PotInteraction) continue;

                        PotEjectPacket potPacket = new()
                        {
                            PotEntityId = replay.EntityId,
                            EjectSeed = replay.Seed,
                            EjectDelayMs = replay.DelayMs,
                        };

                        if (replay.EntityIds != null) potPacket.EntityIds.AddRange(replay.EntityIds);
                        if (replay.PlayerIds != null) potPacket.PlayerIds.AddRange(replay.PlayerIds);

                        Dispatch(PacketId.S_PotEject, potPacket);
                        break;

                    case ReplayEventKind.ToolRegister:
                        // 이미 같은 EntityId로 등록된 고정 도구는 다시 등록하지 않는다 (매칭 실패 경고 방지)
                        if (TryGetMapObject(mapObjRouter, replay.EntityId, out _)) continue;

                        Dispatch(PacketId.S_ToolRegister, new ToolRegisterPacket
                        {
                            EntityId = replay.EntityId,
                            ToolId = replay.ToolId,
                            Position = replay.Position,
                            Quaternion = replay.Rotation,
                        });
                        break;

                    case ReplayEventKind.ToolSpawn:
                    case ReplayEventKind.ConveySpawn:
                        // 스폰은 (2)에서 스냅샷 엔티티 기준으로 이미 복원했다.
                        // 여기서 다시 재주입하면 같은 EntityId로 중복 오브젝트가 생성되므로 재생하지 않는다.
                        // (해당 이벤트의 Position/ConveyId는 (2)의 스폰 위치 산출에 사용했다)
                        break;
                }
            }

            // 재생 이벤트가 최종 보유/수납 상태를 흔들 수 있으므로 스냅샷의 부모/픽업 상태를 한 번 더 확정한다
            QueueContainmentState(snapshot, onlyContained: true);
        }

        // ===== (15) ACK =====

        private void QueueSnapshotApplied(long snapshotId)
        {
            try
            {
                if (_deferredError)
                {
                    Fail("스냅샷 적용 중 지연 작업 오류 - ACK 생략");
                    return;
                }

                // 서버는 ACK를 받기 전까지 증분 패킷을 보류한다. 이 작업은 모든 합성 핸들러 뒤에 큐잉돼 있다.
                _ = ServerManager.Instance.SendData(PacketSerializer.Serialize(new SnapshotAppliedPacket
                {
                    SnapshotId = snapshotId,
                }));

                _applied = true;

                Debug.Log($"[Reconnect] 스냅샷 적용 완료 - ACK 전송 (snapshotId={snapshotId})");
            }
            catch (Exception ex)
            {
                Fail($"ACK 전송 작업 예외: {ex.GetType().Name}: {ex.Message}", ex);
            }
        }

        // ===== 공통 =====

        private void Dispatch<T>(PacketId id, T packet) where T : class
        {
            // PacketReceiver가 헤더를 제거한 뒤 전달하는 본문과 동일하게 MemoryPack 바이트만 넘긴다
            byte[] body = MemoryPackSerializer.Serialize(packet);
            ServerManager.Instance.DispatchPacket(id, new ReadOnlyMemory<byte>(body));
        }

        private void PushGuarded(int generation, Action action)
        {
            ServerManager.Instance.PushJob(() =>
            {
                // 이전 재접속 시도의 지연 작업이면 폐기한다
                if (generation != _generation) return;
                GuardedApply(action);
            });
        }

        private void GuardedApply(Action action)
        {
            try
            {
                action();
            }
            catch (Exception ex)
            {
                _deferredError = true;
                Fail($"지연 적용 작업 예외: {ex.GetType().Name}: {ex.Message}", ex);
            }
        }

        private void Fail(string reason, Exception ex = null)
        {
            _failed = true;

            // 로그는 시도당 1회만 남긴다
            if (_failureLogged) return;

            _failureLogged = true;

            if (ex != null) Debug.LogError($"[Reconnect] {reason}\n{ex}");
            else Debug.LogError($"[Reconnect] {reason}");
        }

        private static bool ExistsLocalEntity(ObjectNetworkRouter objectRouter, MapObjNetworkRouter mapObjRouter, long entityId)
        {
            if (TryGetLocalCatchable(objectRouter, entityId, out _)) return true;
            if (TryGetMapObject(mapObjRouter, entityId, out _)) return true;

            return false;
        }

        private static bool TryGetLocalCatchable(ObjectNetworkRouter objectRouter, long entityId, out CatchableObj catchable)
        {
            catchable = null;
            if (entityId <= 0) return false;

            if (objectRouter != null && objectRouter.TryGet(entityId, out catchable) && catchable != null) return true;

            ObjectPoolManager pool = ObjectPoolManager.Instance;
            if (pool != null && pool.activeObjDict.TryGetValue(entityId, out UnityEngine.Object obj) &&
                obj is GameObject go && go != null)
            {
                catchable = go.GetComponent<CatchableObj>();
                return catchable != null;
            }

            return false;
        }

        private static bool TryGetMapObject(MapObjNetworkRouter mapObjRouter, long entityId, out MapObjInteraction mapObj)
        {
            mapObj = null;
            if (entityId <= 0 || mapObjRouter == null) return false;

            return mapObjRouter.TryGetMapObject(entityId, out mapObj) && mapObj != null;
        }
    }
}
