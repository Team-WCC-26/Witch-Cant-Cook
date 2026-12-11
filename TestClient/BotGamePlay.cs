using System.Numerics;
using Protocol;

namespace TestClient;

// 게임 흐름(로비 → 주방 → 정산 → 로비)과 요리 스크립트, 그리고 S_WorldState 에코 추적
public sealed partial class BotClient
{
    private const int HandshakeTimeoutMs = 3_000;
    private const int JoinTimeoutMs = 10_000;
    private const int WaitingRoomTimeoutMs = 30_000;
    private const int DoorResendMs = 5_000;
    private const int RegisterResendMs = 2_000;
    private const int MaxRegisterResend = 3;
    private const int EchoTimeoutMs = 3_000;
    private const int CookTimeoutMs = 30_000;
    private const int MaxChopHits = 12;
    private const int MaxTrackedIngredients = 64;

    // 부모 없음 (서버의 ParentEntityId 인코딩)과 플레이어가 든 상태
    private const long ParentFree = -1;
    private const long ParentHeldByOther = -2;
    private const long ParentHeldByMe = -3;

    private enum EntRole : byte
    {
        Ingredient, Knife, Plate, Pot, Oven, PrepTable, Trash, Submit, JumpPad, Count
    }

    private enum EchoKind : byte
    {
        PickedByMe,  // 내가 집은 픽업 에코
        ParentIs,    // 특정 부모로 바뀜 (삽입 성공)
        ParentFree,  // 부모 해제 (놓기/배출/꺼내기)
        CookStarted, // S_CookStart
        Cooked,      // 재료의 조리(손질/로스팅) 완료
        ChopHit,     // 재료에 손질 진행/완료 이벤트
        PotCooked    // S_PotCookComplete
    }

    // MainScene의 초기 이동 도구 배치 지점 (InitialToolSpawnSetup)
    private static readonly Vector3[] KnifeSpawnPositions =
    {
        new(23.449f, 2.358951f, -26.636f),
        new(24.201f, 2.358951f, -25.899f),
        new(24.969f, 2.358951f, -25.145f)
    };

    private static readonly Quaternion KnifeSpawnRotation = new(0.6532814f, 0.6532814f, 0.27059826f, 0.27059826f);

    private static readonly Vector3[] PlateSpawnPositions =
    {
        new(34.751f, 4.43f, -34.581f),
        new(34.678f, 4.563f, -33.813f),
        new(41.51f, 4.732f, -32.69f),
        new(41.57f, 4.8f, -33.89f),
        new(41.607f, 4.82f, -34.556f)
    };

    private static readonly Quaternion PlateSpawnRotation = new(0f, -0.38268343f, 0f, 0.92387956f);

    // === 게임 흐름 상태 (_sync 보호) ===
    private string? _playerId;
    private string? _partnerId;
    private bool _inRoom;
    private bool _inKitchen;
    private bool _stageRunning;
    private int _stageNum = 1;
    private long _phaseDeadlineAt;
    private long _doorAt;
    private long _doorResendAt;
    private bool _doorInteracting;
    private long _stopDoorAt;
    private long _setupAt;
    private bool _toolSpawnDone;
    private bool _toolRegisterStarted;
    private int _registerSentCount;
    private int _registerEchoCount;
    private int _registerResendCount;
    private long _registerResendAt;
    private long _confirmAt;
    private bool _confirmSent;
    private long _nextMiscAt;
    private string _chatKey = string.Empty;
    private int _chatSeq;

    private readonly HashSet<long> _echoedHeartbeats = new();

    // === 주방 엔티티 상태 (_sync 보호) ===
    private readonly List<long>[] _tools = new List<long>[(int)EntRole.Count];
    private readonly Dictionary<long, long> _parentOf = new();      // 엔티티 id -> 부모 (ParentFree / ParentHeldByOther / 부모 엔티티 id)
    private readonly Dictionary<long, int> _ingredientDef = new();  // 엔티티 id -> 재료 id
    private readonly List<long> _myIngredients = new();             // 벨트 스폰 순번을 번갈아 가져간 내 몫의 재료
    private readonly Dictionary<long, long> _foodOnPlate = new();   // 접시에 담긴 재료 -> 접시
    private readonly HashSet<long> _plateHasFood = new();
    private readonly HashSet<long> _heldByOther = new();
    private readonly HashSet<long> _cooked = new();                 // 이미 손질/조리된 재료 (같은 조리는 서버가 거부한다)
    private readonly HashSet<long> _claims = new();                 // 진행 중인 사이클이 예약한 엔티티
    private readonly HashSet<int> _uncuttable = new();              // 손질되지 않는 재료 id (실패로 학습)
    private readonly HashSet<int> _unroastable = new();             // 익지 않는 재료 id (실패로 학습)
    private long _heldEntity;
    private CatchableObjType _heldType;

    // === 에코 대기와 스크립트 ===
    private EchoWait? _echo;
    private CancellationTokenSource? _scriptCts;
    private CancellationTokenSource? _miscCts;

    private sealed class EchoWait
    {
        public readonly EchoKind Kind;
        public readonly long A;
        public readonly long B;
        public readonly long DeadlineMs;
        public readonly TaskCompletionSource<bool> Completion = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public EchoWait(EchoKind kind, long a, long b, long deadlineMs)
        {
            Kind = kind;
            A = a;
            B = b;
            DeadlineMs = deadlineMs;
        }
    }

    private sealed class CycleAbortException : Exception
    {
    }

    private sealed class CycleSkipException : Exception
    {
    }

    // === 접속과 방 ===

    private void HandlePong()
    {
        if (_pingSentAt == 0) return;

        long sentAt = _pingSentAt;

        _pingSentAt = 0;

        double rttMs = ToMs(sentAt);

        _tester.PingRtt.Add(rttMs);

        if (_options.SendPingResult)
        {
            PingResultPacket packet = new()
            {
                Ping = (float)rttMs
            };

            Send(packet);
        }
    }

    private void HandleSessionTicket(ReadOnlySpan<byte> body)
    {
        if (Phase != BotPhase.Handshaking) return;

        SessionTicketPacket packet = PacketSerializer.Deserialize<SessionTicketPacket>(body);

        _playerId = packet.StablePlayerId;
        _phaseDeadlineAt = 0;
        OnHandshakeDone();
    }

    // Hello 협상 완료(또는 미사용): 호스트는 방을 만들고 게스트는 호스트의 방 id를 기다린다
    private void OnHandshakeDone()
    {
        long now = NowMs;

        if (IsHost)
        {
            CreateRoomPacket packet = new()
            {
                RoomName = $"load {Id}",
                RoomPassword = ""
            };

            Send(packet);
            _phaseDeadlineAt = now + JoinTimeoutMs;
            SetPhase(BotPhase.CreatingRoom);
            return;
        }

        _phaseDeadlineAt = now + WaitingRoomTimeoutMs;
        SetPhase(BotPhase.WaitingRoom);
    }

    private void TickWaitingRoom(long now)
    {
        string? roomId = _pair.RoomId;

        if (roomId == null) return;

        if (_options.SendGetRoom) Send(new GetRoomPacket());

        JoinRoomPacket packet = new()
        {
            RoomId = roomId,
            RoomPassword = ""
        };

        Send(packet);
        _phaseDeadlineAt = now + JoinTimeoutMs;
        SetPhase(BotPhase.Joining);
    }

    private void HandleJoinRoom(ReadOnlySpan<byte> body)
    {
        JoinRoomPacket packet = PacketSerializer.Deserialize<JoinRoomPacket>(body);

        // "N": 방 없음, "F": 만원
        if (packet.RoomId == "N" || packet.RoomId == "F")
        {
            if (Phase is BotPhase.CreatingRoom or BotPhase.Joining) Fail();

            return;
        }

        if (Phase is not (BotPhase.CreatingRoom or BotPhase.Joining)) return;

        bool firstJoin = !_inRoom;

        _playerId ??= packet.PlayerId;
        _partnerId = packet.OtherPlayerId;
        _phaseDeadlineAt = 0;

        _pair.OnJoined(this, _playerId ?? string.Empty, IsHost);

        if (IsHost) _pair.SetRoomId(packet.RoomId);

        EnterLobby();

        if (firstJoin && IsHost && _options.Stage > 1)
        {
            // 스테이지 보드에서 첫 스테이지를 고른다
            StageSetPacket stageSet = new()
            {
                StageNum = _options.Stage
            };

            Send(stageSet);
        }
    }

    private void HandlePlayerEnter(ReadOnlySpan<byte> body)
    {
        PlayerEnterPacket packet = PacketSerializer.Deserialize<PlayerEnterPacket>(body);

        _partnerId = packet.NewPlayerID;
    }

    private void HandlePlayerLeave(ReadOnlySpan<byte> body)
    {
        PlayerLeavePacket packet = PacketSerializer.Deserialize<PlayerLeavePacket>(body);

        if (packet.PlayerID == _partnerId)
        {
            _partnerId = null;
            _pair.OnPlayerLeft(packet.PlayerID);
        }
    }

    private void OnPhaseTimeout()
    {
        switch (Phase)
        {
            case BotPhase.Handshaking:
                // 티켓이 오지 않는 서버(재접속 스위치 off)는 기존 경로로 진행한다
                _phaseDeadlineAt = 0;
                OnHandshakeDone();
                break;

            default:
                Fail();
                break;
        }
    }

    // === 로비와 문 ===

    private void EnterLobby()
    {
        long now = NowMs;

        _inRoom = true;
        _inKitchen = false;
        _stageRunning = false;
        _doorInteracting = false;
        _doorAt = now + LobbyDwellMs();
        _stopDoorAt = 0;
        _confirmSent = false;

        Teleport(LobbyCenter);
        SetPhase(BotPhase.Lobby);
    }

    // 로비 대기: 사람처럼 문 판 앞으로 걸어가는 시간
    private int LobbyDwellMs()
    {
        float seconds = _options.LobbyMinSeconds
            + (float)_rng.NextDouble() * (_options.LobbyMaxSeconds - _options.LobbyMinSeconds);

        return (int)(seconds * 1000);
    }

    private void Teleport(Vector3 center)
    {
        _position = center + new Vector3(
            ((float)_rng.NextDouble() * 2 - 1) * AreaHalfWidth * 0.6f,
            0f,
            ((float)_rng.NextDouble() * 2 - 1) * AreaHalfDepth * 0.6f);
        _moveRemaining = 0f;

        // 이전 구역의 이동 프로브는 더 이상 맞을 수 없으므로 버린다
        _probeCount = 0;
    }

    private void TickLobby(long now)
    {
        if (now < _doorAt || !_pair.BothJoined) return;

        // 발판에 올라간 상태를 유지한다: 문이 열리기 전까지 주기적으로 다시 알린다
        if (!_doorInteracting || now >= _doorResendAt)
        {
            _doorInteracting = true;
            _doorResendAt = now + DoorResendMs;

            InteractDoorPacket packet = new()
            {
                DoorId = DoorId.Kitchen,
                PlayerId = _playerId ?? string.Empty
            };

            Send(packet);
        }
    }

    private void HandleOpenDoor(ReadOnlySpan<byte> body)
    {
        OpenDoorPacket packet = PacketSerializer.Deserialize<OpenDoorPacket>(body);

        if (packet.DoorId == DoorId.Lobby)
        {
            OnLobbyReturned();
            return;
        }

        if (packet.DoorId != DoorId.Kitchen) return;

        if (Phase == BotPhase.Lobby) EnterKitchen();
    }

    // 주방 입장: S_StageStart와 S_OpenDoor(Kitchen) 중 먼저 오는 쪽에서 수행한다 (서버는 StageStart를 먼저 보낸다)
    private void EnterKitchen()
    {
        long now = NowMs;

        _doorInteracting = false;

        // 문을 지나며 발판에서 나간다: 상호작자 집합을 비워야 다음 스테이지에서 문이 다시 열린다
        _stopDoorAt = now + Random(1500, 2500);

        // 주방으로 걸어 들어간 뒤 도구를 배치한다
        _setupAt = now + Random(2000, 4000);
        _toolSpawnDone = false;
        _toolRegisterStarted = false;
        _registerSentCount = 0;
        _registerEchoCount = 0;
        _registerResendCount = 0;

        _inKitchen = true;
        Teleport(KitchenCenter);
        SetPhase(BotPhase.Kitchen);
    }

    private void HandleStageSet(ReadOnlySpan<byte> body)
    {
        StageSetPacket packet = PacketSerializer.Deserialize<StageSetPacket>(body);

        if (packet.StageNum > 0) _stageNum = packet.StageNum;
    }

    private void HandleStageStart(ReadOnlySpan<byte> body)
    {
        StageStartPacket packet = PacketSerializer.Deserialize<StageStartPacket>(body);

        _stageNum = packet.StageNum;
        _stageRunning = true;
        _nextMiscAt = NowMs + Random(15_000, 45_000);

        // 방 단위로 센다 (두 봇 모두 이 패킷을 받는다)
        if (IsHost) _tester.RecordStageStarted();

        if (Phase == BotPhase.Lobby) EnterKitchen();

        StartCookLoop();
    }

    private void HandleStageStop()
    {
        if (!_stageRunning) return;

        _stageRunning = false;

        if (IsHost) _tester.RecordStageEnded();

        StopCookLoop();
        DropHeld();

        if (Phase is BotPhase.Lobby or BotPhase.Kitchen) SetPhase(BotPhase.StageResult);
    }

    private void HandleStageResult()
    {
        // 결산 확인은 사람이 버튼을 누르는 만큼 기다린 뒤 보낸다
        _confirmAt = NowMs + Random(2000, 6000);
        _confirmSent = false;
        SetPhase(BotPhase.StageResult);
    }

    private void TickStageResult(long now)
    {
        if (_confirmSent || now < _confirmAt) return;

        _confirmSent = true;
        Send(new StageResultConfirmPacket());
    }

    private void OnLobbyReturned()
    {
        StopCookLoop();
        DropHeld();
        ResetKitchenState();
        EnterLobby();
    }

    // === 주방 진입: 도구 배치 ===

    private void TickKitchen(long now)
    {
        if (_stopDoorAt != 0 && now >= _stopDoorAt)
        {
            _stopDoorAt = 0;

            StopInteractDoorPacket packet = new()
            {
                DoorId = DoorId.Kitchen,
                PlayerId = _playerId ?? string.Empty
            };

            Send(packet);
        }

        // 간헐적 사건 (피해 보고 · 점프대 · 쓰레기통/솥에 빠짐): 한 번에 하나만 진행한다
        if (_stageRunning && _miscCts == null && now >= _nextMiscAt)
        {
            _nextMiscAt = now + (int)(Random(30_000, 90_000) / _options.ActionScale);
            StartMisc();
        }

        if (now < _setupAt) return;

        // 초기 이동 도구는 첫 참가자(방 생성자)만 요청한다
        if (!_toolSpawnDone && IsHost)
        {
            _toolSpawnDone = true;
            SpawnInitialTools();
        }

        // 고정 도구 등록: 플레이어 id가 사전순으로 빠른 쪽이 에코를 기다리며 하나씩 보낸다
        if (!_toolRegisterStarted && _pair.IsRegisterOwner(this))
        {
            _toolRegisterStarted = true;
            SendNextToolRegisters();
            return;
        }

        // 응답이 없는 요청은 몇 번 더 보낸 뒤 건너뛴다 (서버가 거부하는 도구 id 등)
        if (!_toolRegisterStarted
            || _registerSentCount <= _registerEchoCount
            || _registerEchoCount >= _options.RegisterTools.Length
            || now < _registerResendAt)
        {
            return;
        }

        if (++_registerResendCount > MaxRegisterResend)
        {
            _registerResendCount = 0;
            _registerEchoCount++;
            SendNextToolRegisters();
            return;
        }

        SendToolRegister(_registerEchoCount);
        _registerResendAt = now + RegisterResendMs;
    }

    // 초기 이동 도구 배치 (주방 진입마다 1회): 스테이지 1은 접시 5개, 2 이상은 칼 3개 + 접시 5개
    private void SpawnInitialTools()
    {
        if (_stageNum >= 2)
        {
            for (int i = 0; i < KnifeSpawnPositions.Length; i++)
            {
                ToolSpawnPacket knife = new()
                {
                    EntityId = 0,
                    ToolId = 10,
                    Position = KnifeSpawnPositions[i],
                    Quaternion = KnifeSpawnRotation
                };

                Send(knife);
            }
        }

        for (int i = 0; i < PlateSpawnPositions.Length; i++)
        {
            ToolSpawnPacket plate = new()
            {
                EntityId = 0,
                ToolId = 50,
                Position = PlateSpawnPositions[i],
                Quaternion = i < 2 ? PlateSpawnRotation : Quaternion.Identity
            };

            Send(plate);
        }
    }

    // 정지-대기: 직전 요청의 에코를 확인해야 다음 요청을 보낸다 (실제 클라의 MapObjNetworkRouter와 동일)
    private void SendNextToolRegisters()
    {
        while (_registerSentCount < _options.RegisterTools.Length && _registerSentCount <= _registerEchoCount)
        {
            SendToolRegister(_registerSentCount++);
        }

        _registerResendAt = NowMs + RegisterResendMs;
    }

    private void SendToolRegister(int index)
    {
        // 위치는 서버가 사용하지 않지만 실제 클라처럼 배치 정보를 채워 보낸다
        float ordinal = index * 1.5f;

        ToolRegisterPacket packet = new()
        {
            EntityId = 0,
            ToolId = _options.RegisterTools[index],
            Position = new Vector3(28f + ordinal, 2f, -36f),
            Quaternion = Quaternion.Identity
        };

        Send(packet);
    }

    private void HandleToolSpawn(ReadOnlySpan<byte> body, bool registered)
    {
        int toolId;
        long entityId;

        if (registered)
        {
            ToolRegisterPacket packet = PacketSerializer.Deserialize<ToolRegisterPacket>(body);

            toolId = packet.ToolId;
            entityId = packet.EntityId;

            // 기다리던 도구의 에코만 다음 단계로 삼는다 (재전송 뒤 늦게 온 중복 에코는 건너뛰지 않는다)
            if (_toolRegisterStarted
                && _pair.IsRegisterOwner(this)
                && _registerEchoCount < _options.RegisterTools.Length
                && packet.ToolId == _options.RegisterTools[_registerEchoCount])
            {
                _registerEchoCount++;
                _registerResendCount = 0;
                SendNextToolRegisters();
            }
        }
        else
        {
            ToolSpawnPacket packet = PacketSerializer.Deserialize<ToolSpawnPacket>(body);

            toolId = packet.ToolId;
            entityId = packet.EntityId;
        }

        EntRole role = RoleOf(toolId);

        if (role == EntRole.Count) return;

        List<long> ids = _tools[(int)role];

        if (!ids.Contains(entityId)) ids.Add(entityId);
    }

    private static EntRole RoleOf(int toolId)
    {
        return toolId switch
        {
            10 => EntRole.Knife,
            40 => EntRole.Pot,
            50 => EntRole.Plate,
            60 => EntRole.PrepTable,
            70 => EntRole.JumpPad,
            80 => EntRole.Oven,
            90 => EntRole.Trash,
            100 => EntRole.Submit,
            _ => EntRole.Count
        };
    }

    // === 재료와 조리 이벤트 ===

    private void HandleConveySpawn(ReadOnlySpan<byte> body)
    {
        IngredientConveySpawnPacket packet = PacketSerializer.Deserialize<IngredientConveySpawnPacket>(body);

        // 벨트에 스폰된 재료를 방의 두 봇이 번갈아 가져간다 (담당자는 엔티티 기준이라 수신 순서와 무관하다)
        if (_pair.OwnerOf(packet.EntityId) != _pair.IndexOf(this)) return;

        long entity = packet.EntityId;

        if (_parentOf.ContainsKey(entity)) return;

        _parentOf[entity] = ParentFree;
        _ingredientDef[entity] = packet.IngredientId;

        if (!_myIngredients.Contains(entity)) _myIngredients.Add(entity);
    }

    private void HandleCookStart(ReadOnlySpan<byte> body)
    {
        CookStartPacket packet = PacketSerializer.Deserialize<CookStartPacket>(body);

        CompleteEchoIf(EchoKind.CookStarted, packet.ToolEntityId, true);
    }

    private void HandlePotCookComplete(ReadOnlySpan<byte> body)
    {
        PotCookCompletePacket packet = PacketSerializer.Deserialize<PotCookCompletePacket>(body);

        CompleteEchoIf(EchoKind.PotCooked, packet.DishEntityId, true);
    }

    private void HandleDistanceRequest(ReadOnlySpan<byte> body)
    {
        IngredientDistanceRequestPacket packet = PacketSerializer.Deserialize<IngredientDistanceRequestPacket>(body);

        // 실제 클라와 같이 요청마다 응답한다 (서버는 오징어 먹물/토마토 대상 판정에 쓴다)
        IngredientDistanceResponsePacket response = new()
        {
            EntityId = packet.EntityId,
            Distance = Random(0, 9)
        };

        Send(response);
    }

    private void HandleHeartbeat(ReadOnlySpan<byte> body)
    {
        HeartbeatPacket packet = PacketSerializer.Deserialize<HeartbeatPacket>(body);

        // 서버가 내 에코를 되돌려 보낸 것은 무시한다 (무한 에코 루프 방지)
        if (!_echoedHeartbeats.Add(packet.TimestampMs)) return;

        if (_echoedHeartbeats.Count > 64) _echoedHeartbeats.Clear();

        HeartbeatPacket echo = new()
        {
            TimestampMs = packet.TimestampMs
        };

        Send(echo);
    }

    private void HandleChat(ReadOnlySpan<byte> body)
    {
        if (_chatSentAt == 0) return;

        ChatMessagePacket packet = PacketSerializer.Deserialize<ChatMessagePacket>(body);

        if (packet.Message != _chatKey) return;

        long sentAt = _chatSentAt;

        _chatSentAt = 0;
        _tester.ChatRtt.Add(ToMs(sentAt));
    }

    // === S_WorldState: 이동 반영 RTT + 엔티티 상태 갱신 ===

    private void HandleWorldState(ReadOnlySpan<byte> body)
    {
        WorldStatePacket packet = PacketSerializer.Deserialize<WorldStatePacket>(body);

        if (_probeCount > 0 && _playerId != null)
        {
            List<PlayerMovementPacket> players = packet.Players;

            for (int i = 0; i < players.Count; i++)
            {
                if (players[i].PlayerId != _playerId) continue;

                MatchMoveProbe(players[i].Position);
                break;
            }
        }

        List<EntityPickupPacket> pickups = packet.PickupEntities;

        for (int i = 0; i < pickups.Count; i++)
        {
            long entity = pickups[i].EntityId;

            if (pickups[i].PlayerID == _playerId)
            {
                SetHeld(entity);
                _parentOf[entity] = ParentHeldByMe;
                CompleteEchoIf(EchoKind.PickedByMe, entity, true);
            }
            else
            {
                // 상대가 가져갔다: 내가 든 것으로 알고 있었다면 뺏긴 것이다
                if (_heldEntity == entity) SetHeld(0);

                _parentOf[entity] = ParentHeldByOther;
                _heldByOther.Add(entity);
                CompleteEchoIf(EchoKind.PickedByMe, entity, false);
            }
        }

        List<EntityChangeParentPacket> parents = packet.ParentChangedEntities;

        for (int i = 0; i < parents.Count; i++)
        {
            ApplyParentChange(parents[i].EntityId, parents[i].ParentEntityId);
        }

        List<EntityDestroyPacket> destroyed = packet.DestroyedEntities;

        for (int i = 0; i < destroyed.Count; i++)
        {
            RemoveEntity(destroyed[i].EntityId);
        }

        List<CookCompletePacket> cooked = packet.CookCompleteIngredients;

        for (int i = 0; i < cooked.Count; i++)
        {
            long ingredient = cooked[i].IngredientEntityId;

            _cooked.Add(ingredient);
            CompleteEchoIf(EchoKind.Cooked, ingredient, true);
            CompleteEchoIf(EchoKind.ChopHit, ingredient, true);
        }

        List<CookProcessPacket> progressed = packet.CookProcessIngredients;

        for (int i = 0; i < progressed.Count; i++)
        {
            CompleteEchoIf(EchoKind.ChopHit, progressed[i].EntityId, true);
        }
    }

    // 내 이동이 S_WorldState에 반영된 시점으로 이동 RTT를 잰다 (보낸 위치 값과 정확히 대조)
    private void MatchMoveProbe(Vector3 position)
    {
        for (int k = 0; k < _probeCount; k++)
        {
            int index = (_probeHead + k) % ProbeCapacity;
            long sentAt = Volatile.Read(ref _probeAt[index]);

            // 아직 소켓에 쓰이지 않은 프로브는 아직 서버에 도착하지 않았다
            if (sentAt == 0) continue;

            if (_probeX[index] != position.X || _probeY[index] != position.Y || _probeZ[index] != position.Z) continue;

            _tester.MoveRtt.Add(ToMs(sentAt));

            // 매치된 프로브보다 오래된 것은 이미 묶여 처리된 것이다
            _probeHead = (_probeHead + k + 1) % ProbeCapacity;
            _probeCount -= k + 1;
            return;
        }
    }

    private void ApplyParentChange(long entity, long parent)
    {
        _heldByOther.Remove(entity);

        if (_heldEntity == entity) SetHeld(0);

        // 접시에서 떠난 음식
        if (_foodOnPlate.Remove(entity, out long previousPlate) && !_foodOnPlate.ContainsValue(previousPlate))
        {
            _plateHasFood.Remove(previousPlate);
        }

        // 접시에 담긴 음식
        if (_tools[(int)EntRole.Plate].Contains(parent))
        {
            _foodOnPlate[entity] = parent;
            _plateHasFood.Add(parent);
        }

        if (entity != 0) _parentOf[entity] = parent;

        EchoWait? wait = _echo;

        if (wait == null || wait.A != entity) return;

        if (wait.Kind == EchoKind.ParentIs) CompleteEcho(wait.B == parent);
        else if (wait.Kind == EchoKind.ParentFree) CompleteEcho(parent <= 0);
    }

    private void RemoveEntity(long entity)
    {
        _parentOf.Remove(entity);
        _heldByOther.Remove(entity);
        _cooked.Remove(entity);

        if (_heldEntity == entity) SetHeld(0);

        if (_foodOnPlate.Remove(entity, out long plate) && !_foodOnPlate.ContainsValue(plate))
        {
            _plateHasFood.Remove(plate);
        }

        if (_echo != null && _echo.A == entity) CompleteEcho(false);
    }

    private void SetHeld(long entity)
    {
        _heldEntity = entity;
        _heldType = entity == 0 ? CatchableObjType.Default : HeldTypeOf(entity);
    }

    private CatchableObjType HeldTypeOf(long entity)
    {
        if (_tools[(int)EntRole.Knife].Contains(entity)) return CatchableObjType.Knife;
        if (_tools[(int)EntRole.Plate].Contains(entity)) return CatchableObjType.Plate;

        return CatchableObjType.Ingredient;
    }

    private void ResetKitchenState()
    {
        for (int i = 0; i < _tools.Length; i++)
        {
            _tools[i].Clear();
        }

        _parentOf.Clear();
        _ingredientDef.Clear();
        _myIngredients.Clear();
        _foodOnPlate.Clear();
        _plateHasFood.Clear();
        _heldByOther.Clear();
        _cooked.Clear();
        _claims.Clear();
        _heldEntity = 0;
        _heldType = CatchableObjType.Default;
        _probeCount = 0;
        _probeHead = 0;
    }

    // === 에코 대기 ===

    // 서버 에코 대기를 등록한다: 일치하는 이벤트는 수신 스레드가 완료시키고, 마감은 Tick이 처리한다
    private Task<bool> BeginEcho(EchoKind kind, long a, long b, int timeoutMs)
    {
        lock (_sync)
        {
            EchoWait wait = new(kind, a, b, NowMs + timeoutMs);

            _echo = wait;

            return wait.Completion.Task;
        }
    }

    private void CompleteEcho(bool result)
    {
        EchoWait? wait = _echo;

        if (wait == null) return;

        _echo = null;
        wait.Completion.TrySetResult(result);
    }

    private void CompleteEchoIf(EchoKind kind, long a, bool result)
    {
        EchoWait? wait = _echo;

        if (wait == null || wait.Kind != kind || wait.A != a) return;

        CompleteEcho(result);
    }

    private async Task WaitEchoAsync(EchoKind kind, long a, long b, int timeoutMs, CancellationToken token)
    {
        bool echoed = await BeginEcho(kind, a, b, timeoutMs);

        token.ThrowIfCancellationRequested();

        if (!echoed) throw new CycleAbortException();
    }

    // === 요리 스크립트 ===

    private void StartCookLoop()
    {
        StopCookLoop();

        if (_options.ActionScale <= 0f) return;

        CancellationTokenSource cts = new();

        _scriptCts = cts;
        _ = CookLoopAsync(cts.Token);
    }

    private void StopCookLoop()
    {
        _scriptCts?.Cancel();
        _scriptCts = null;

        _miscCts?.Cancel();
        _miscCts = null;

        CompleteEcho(false);
        ClearClaims();
    }

    private void ClearClaims()
    {
        lock (_sync)
        {
            _claims.Clear();

            // 오래된 재료 기록은 정리한다 (파괴되었거나 다른 곳으로 간 것)
            for (int i = _myIngredients.Count - 1; i >= 0; i--)
            {
                if (!_parentOf.ContainsKey(_myIngredients[i])) _myIngredients.RemoveAt(i);
            }

            if (_myIngredients.Count > MaxTrackedIngredients)
            {
                _myIngredients.RemoveRange(0, _myIngredients.Count - MaxTrackedIngredients);
            }
        }
    }

    // 스테이지 진행 동안 요리 사이클을 반복한다 (스테이지 종료/로비 복귀로 취소된다)
    private async Task CookLoopAsync(CancellationToken token)
    {
        try
        {
            await ThinkAsync(1500, 4000, token);

            while (true)
            {
                token.ThrowIfCancellationRequested();

                int roll;

                lock (_sync)
                {
                    // 솥 요리 60% · 오븐 25% · 버리기 15%
                    roll = Random(100);
                }

                // 루프 자신의 토큰을 넘긴다: 이전 세대의 루프가 새 세대의 토큰으로 살아남지 않게 한다
                Task cycle = roll < 60 ? PotCycleAsync(token)
                    : roll < 85 ? OvenCycleAsync(token)
                    : WasteCycleAsync(token);

                try
                {
                    await cycle;

                    _tester.RecordCycleDone();
                }
                catch (CycleSkipException)
                {
                    _tester.RecordCycleSkipped();
                }
                catch (CycleAbortException) when (!token.IsCancellationRequested)
                {
                    _tester.RecordCycleAborted();
                    await DropHeldIfAnyAsync(token);
                }
                catch (CycleAbortException)
                {
                    // 취소로 인한 중단
                }

                ClearClaims();

                await Task.Delay(CycleIdleMs(), token);
            }
        }
        catch (OperationCanceledException)
        {
            // 스테이지 종료 등으로 취소됨
        }
        catch (Exception ex)
        {
            _tester.Log($"bot {Id}: cooking loop error: {ex.GetType().Name}: {ex.Message}");
        }
    }

    // 사이클 사이 쉬는 시간 (행동 속도 배율 반영)
    private int CycleIdleMs()
    {
        lock (_sync)
        {
            return Math.Max(200, (int)(Random(2000, 6000) / _options.ActionScale));
        }
    }

    // _sync 밖에서 쓰는 난수
    private int LockedRandom(int minInclusive, int maxExclusive)
    {
        lock (_sync)
        {
            return Random(minInclusive, maxExclusive);
        }
    }

    private bool IsCuttable(long ingredient)
    {
        return _ingredientDef.TryGetValue(ingredient, out int def)
            && !_uncuttable.Contains(def)
            && !_cooked.Contains(ingredient);
    }

    private bool IsRoastable(long ingredient)
    {
        return _ingredientDef.TryGetValue(ingredient, out int def)
            && !_unroastable.Contains(def)
            && !_cooked.Contains(ingredient);
    }

    private bool IsIngredientFree(long ingredient)
    {
        return _parentOf.TryGetValue(ingredient, out long parent) && parent == ParentFree;
    }

    // 솥 요리: (손질) 재료를 솥에 넣고 빈 접시를 넣어 조리를 시작 → 결과가 담긴 접시를 제출한다
    private async Task PotCycleAsync(CancellationToken token)
    {
        // 솥은 방에 하나뿐이라 한 번에 한 명만 쓴다
        if (!_pair.TryAcquirePot(this)) throw new CycleSkipException();

        try
        {
            long pot;
            long plate;

            lock (_sync)
            {
                pot = FirstTool(EntRole.Pot);
                plate = TakeFreePlate();
            }

            if (pot == 0 || plate == 0) throw new CycleSkipException();

            int ingredientCount = LockedRandom(1, 3);

            for (int i = 0; i < ingredientCount; i++)
            {
                long ingredient = await TakeIngredientAsync(IsIngredientFree, token);

                await PickAsync(ingredient, token);

                long knife;
                long prep;
                bool chop;

                lock (_sync)
                {
                    knife = FirstFreeKnife();
                    prep = TakePrepTable();
                    chop = knife != 0 && prep != 0 && IsCuttable(ingredient) && Random(2) == 0;
                }

                if (chop)
                {
                    // 조리대에 올려 두고 칼로 손질한다
                    await PlaceAsync(ingredient, prep, token);
                    await PickAsync(knife, token);
                    await ChopAsync(ingredient, token);
                    await DropHeldAsync(token);
                    await PickAsync(ingredient, token);
                }

                await PlaceAsync(ingredient, pot, token);
            }

            // 빈 접시를 넣어야 조리가 시작된다 (서버: 솥에 든 재료로 요리를 만들어 그 접시에 담아 배출한다)
            await PickAsync(plate, token);
            await PlaceAsync(plate, pot, token);
            await WaitEchoAsync(EchoKind.PotCooked, plate, 0, CookTimeoutMs, token);
            await ThinkAsync(500, 1200, token);
            await PickAsync(plate, token);

            await SubmitAsync(plate, token);
        }
        finally
        {
            _pair.ReleasePot(this);
        }
    }

    // 오븐: 재료를 넣고 돌려서 익힌 뒤 꺼내 접시에 옮겨 제출한다
    private async Task OvenCycleAsync(CancellationToken token)
    {
        long oven;
        long plate;

        lock (_sync)
        {
            oven = FirstTool(EntRole.Oven);
            plate = TakeFreePlate();
        }

        if (oven == 0 || plate == 0) throw new CycleSkipException();

        long ingredient = await TakeIngredientAsync(IsRoastable, token);

        await PickAsync(ingredient, token);
        await PlaceAsync(ingredient, oven, token);

        Task<bool> started = BeginEcho(EchoKind.CookStarted, oven, 0, EchoTimeoutMs);

        SendAction(new EntityInteractPacket { TargetEntityId = oven }, token);

        if (!await started) throw new CycleAbortException();

        try
        {
            await WaitEchoAsync(EchoKind.Cooked, ingredient, 0, CookTimeoutMs, token);
        }
        catch (CycleAbortException) when (!token.IsCancellationRequested)
        {
            // 익지 않는 재료는 다음부터 오븐에 넣지 않는다
            lock (_sync)
            {
                if (_ingredientDef.TryGetValue(ingredient, out int def)) _unroastable.Add(def);
            }

            throw;
        }

        await ThinkAsync(300, 800, token);

        // 고정 도구에서 꺼낸 뒤 다시 집아 접시에 옮긴다 (재료를 든 채 접시와 상호작용)
        await ReleaseAsync(ingredient, token);
        await PickAsync(ingredient, token);

        Task<bool> plated = BeginEcho(EchoKind.ParentIs, ingredient, plate, EchoTimeoutMs);

        SendAction(new EntityInteractPacket { TargetEntityId = plate }, token);

        if (!await plated) throw new CycleAbortException();

        await ThinkAsync(200, 500, token);

        await SubmitAsync(plate, token);
    }

    // 버리기: 던지거나 쓰레기통에 넣는다
    private async Task WasteCycleAsync(CancellationToken token)
    {
        long ingredient = await TakeIngredientAsync(IsIngredientFree, token);
        long trash;

        lock (_sync)
        {
            trash = FirstTool(EntRole.Trash);
        }

        await PickAsync(ingredient, token);

        if (trash == 0 || LockedRandom(0, 2) == 0)
        {
            await ThrowAsync(ingredient, token);
            return;
        }

        await PlaceAsync(ingredient, trash, token);

        // 쓰레기통은 처리 상호작용을 보내야 안에 든 것을 비운다
        SendAction(new EntityInteractPacket { TargetEntityId = trash }, token);

        await ThinkAsync(200, 500, token);
    }

    // === 사이클 기본 동작 ===

    // 가져갈 수 있는 재료를 하나 예약한다 (없으면 벨트 스폰을 잠시 기다린다)
    private async Task<long> TakeIngredientAsync(Func<long, bool> filter, CancellationToken token)
    {
        for (int attempt = 0; attempt < 3; attempt++)
        {
            long ingredient;

            lock (_sync)
            {
                ingredient = ClaimIngredient(filter);
            }

            if (ingredient != 0) return ingredient;

            await Task.Delay(1000, token);
        }

        throw new CycleSkipException();
    }

    private long ClaimIngredient(Func<long, bool> filter)
    {
        for (int i = 0; i < _myIngredients.Count; i++)
        {
            long ingredient = _myIngredients[i];

            if (_claims.Contains(ingredient) || !IsIngredientFree(ingredient) || !filter(ingredient)) continue;

            _claims.Add(ingredient);

            return ingredient;
        }

        return 0;
    }

    private long FirstTool(EntRole role)
    {
        List<long> ids = _tools[(int)role];

        return ids.Count > 0 ? ids[0] : 0;
    }

    private long FirstFreeKnife()
    {
        List<long> knives = _tools[(int)EntRole.Knife];

        foreach (long knife in knives)
        {
            if (!_heldByOther.Contains(knife) && !_claims.Contains(knife)) return knife;
        }

        return 0;
    }

    // 조리대는 방의 두 봇이 앞/뒤 절반씩 나눠 쓴다
    private long TakePrepTable()
    {
        List<long> tables = _tools[(int)EntRole.PrepTable];
        int half = Math.Max(1, (tables.Count + 1) / 2);
        int start = tables.Count == 0 ? 0 : Math.Min(_pair.IndexOf(this) * half, tables.Count - 1);

        for (int i = start; i < tables.Count; i++)
        {
            long table = tables[i];

            if (_claims.Contains(table)) continue;

            _claims.Add(table);

            return table;
        }

        return 0;
    }

    // 접시는 홀수/짝수 스폰 순번을 번갈아 쓴다. 음식이 담긴 접시는 제출돼 비워질 때까지 쓰지 않는다
    private long TakeFreePlate()
    {
        List<long> plates = _tools[(int)EntRole.Plate];

        for (int i = _pair.IndexOf(this); i < plates.Count; i += 2)
        {
            long plate = plates[i];

            if (_claims.Contains(plate) || _plateHasFood.Contains(plate) || _heldByOther.Contains(plate)) continue;

            _claims.Add(plate);

            return plate;
        }

        return 0;
    }

    // 집기: C_EntityInteract 후 서버의 픽업 에코를 기다린다
    private async Task PickAsync(long entityId, CancellationToken token)
    {
        Task<bool> echo = BeginEcho(EchoKind.PickedByMe, entityId, 0, EchoTimeoutMs);

        SendAction(new EntityInteractPacket { TargetEntityId = entityId }, token);

        if (!await echo)
        {
            token.ThrowIfCancellationRequested();

            // 서버가 아직 다른 것을 든 것으로 보고 있을 수 있다: 대상을 놓는 요청으로 상태를 맞춘다
            SendThrow(entityId, thrown: false);

            throw new CycleAbortException();
        }

        await ThinkAsync(120, 350, token);
    }

    // 넣기: C_EntityInsert 후 부모 변경 에코를 기다린다
    private async Task PlaceAsync(long subjectId, long targetId, CancellationToken token)
    {
        Task<bool> echo = BeginEcho(EchoKind.ParentIs, subjectId, targetId, EchoTimeoutMs);

        SendAction(new EntityInsertPacket { SubjectEntityId = subjectId, TargetEntityId = targetId }, token);

        if (!await echo) throw new CycleAbortException();

        await ThinkAsync(120, 350, token);
    }

    // 고정 도구에서 꺼내기: C_EntityExit 후 부모 해제 에코를 기다린다
    private async Task ReleaseAsync(long entityId, CancellationToken token)
    {
        Task<bool> echo = BeginEcho(EchoKind.ParentFree, entityId, 0, EchoTimeoutMs);

        SendAction(new EntityExitPacket { EntityId = entityId }, token);

        if (!await echo) throw new CycleAbortException();

        await ThinkAsync(120, 350, token);
    }

    // 칼 손질: 휘두를 때마다 1회성 행동 플래그 이동 패킷 + 타격 상호작용을 보내고 손질 완료 이벤트까지 반복한다
    private async Task ChopAsync(long ingredient, CancellationToken token)
    {
        for (int hit = 0; hit < MaxChopHits; hit++)
        {
            token.ThrowIfCancellationRequested();

            await ThinkAsync(250, 450, token);

            // 타격마다 진행(CookProcess) 또는 완료(CookComplete) 이벤트가 와야 다음 타격을 한다
            Task<bool> echo = BeginEcho(EchoKind.ChopHit, ingredient, 0, EchoTimeoutMs);

            lock (_sync)
            {
                // 실제 클라의 칼 휘두르기: Drop + Knife 플래그가 실린 이동 패킷 1회
                SendMove(PlayerInteraction.Drop, CatchableObjType.Knife);
                Send(new EntityInteractPacket { TargetEntityId = ingredient });
            }

            bool echoed = await echo;

            bool chopped;

            lock (_sync)
            {
                chopped = _cooked.Contains(ingredient);
            }

            if (chopped) return;

            if (!echoed) break;
        }

        token.ThrowIfCancellationRequested();

        // 이 재료는 손질되지 않는다: 다음부터는 생으로 쓴다
        lock (_sync)
        {
            if (_ingredientDef.TryGetValue(ingredient, out int def)) _uncuttable.Add(def);
        }

        throw new CycleAbortException();
    }

    // 들고 있는 것을 놓는다 (실제 클라의 기본 놓기: 속도 0 C_EntityThrow)
    private async Task DropHeldAsync(CancellationToken token)
    {
        long held;

        lock (_sync)
        {
            held = _heldEntity;
        }

        if (held == 0) return;

        await ReleaseHeldAsync(held, thrown: false, token);
    }

    private async Task ThrowAsync(long entityId, CancellationToken token)
    {
        await ReleaseHeldAsync(entityId, thrown: true, token);
    }

    private async Task ReleaseHeldAsync(long entityId, bool thrown, CancellationToken token)
    {
        Task<bool> echo = BeginEcho(EchoKind.ParentFree, entityId, 0, EchoTimeoutMs);

        SendThrow(entityId, thrown);

        if (!await echo) throw new CycleAbortException();

        await ThinkAsync(120, 350, token);
    }

    private void SendThrow(long entityId, bool thrown)
    {
        lock (_sync)
        {
            EntityThrowPacket packet = new()
            {
                EntityId = entityId,
                Position = _position,
                Velocity = thrown ? new Vector3(_moveDir.X, 0.4f, _moveDir.Y) * 6f : Vector3.Zero
            };

            Send(packet);
        }
    }

    private void DropHeld()
    {
        if (_heldEntity == 0) return;

        long held = _heldEntity;

        _heldEntity = 0;
        _heldType = CatchableObjType.Default;

        EntityThrowPacket packet = new()
        {
            EntityId = held,
            Position = _position,
            Velocity = Vector3.Zero
        };

        Send(packet);
    }

    // 중단 복구: 서버 기준으로 들고 있을 수 있는 것을 놓는다 (응답은 기다리지 않는다)
    private async Task DropHeldIfAnyAsync(CancellationToken token)
    {
        long held;

        lock (_sync)
        {
            held = _heldEntity;
        }

        if (held == 0) return;

        SendThrow(held, thrown: false);
        await ThinkAsync(200, 400, token);
    }

    // 제출: 접시를 제출구에 넣고 처리를 요청한다 (서버: 접시의 음식을 주문과 대조해 정산한다)
    private async Task SubmitAsync(long plate, CancellationToken token)
    {
        long submit;

        lock (_sync)
        {
            submit = FirstTool(EntRole.Submit);
        }

        if (submit == 0) throw new CycleSkipException();

        await PlaceAsync(plate, submit, token);

        SendAction(new EntityInteractPacket { TargetEntityId = submit }, token);

        await ThinkAsync(200, 500, token);
    }

    // 행동 사이 사람의 반응 시간 (행동 속도 배율로 조절)
    private Task ThinkAsync(int minMs, int maxMs, CancellationToken token)
    {
        int ms;

        lock (_sync)
        {
            ms = Math.Max(30, (int)(Random(minMs, maxMs) / _options.ActionScale));
        }

        return Task.Delay(ms, token);
    }

    // === 간헐적 사건: 피해 보고 · 점프대 · 쓰레기통/솥에 빠짐 (_sync 보유 중에 시작한다) ===

    private void StartMisc()
    {
        long jumpPad = FirstTool(EntRole.JumpPad);
        long trash = FirstTool(EntRole.Trash);
        long pot = FirstTool(EntRole.Pot);

        // 피해 45% · 점프대 25% · 쓰레기통 15% · 솥 15%
        int roll = Random(100);
        int kind = 0;
        long target = 0;

        if (roll >= 45 && jumpPad != 0)
        {
            kind = 1;
            target = jumpPad;
        }
        else if (roll >= 70 && trash != 0)
        {
            kind = 2;
            target = trash;
        }
        else if (roll >= 85 && pot != 0 && !_pair.IsPotBusy)
        {
            kind = 3;
            target = pot;
        }

        CancellationTokenSource cts = new();

        _miscCts = cts;
        _ = MiscAsync(kind, target, cts);
    }

    private async Task MiscAsync(int kind, long target, CancellationTokenSource cts)
    {
        CancellationToken token = cts.Token;

        try
        {
            switch (kind)
            {
                case 0:
                    // 피해를 입은 쪽이 보고한다 (낙상·충돌)
                    PlayerDamagePacket damage = new()
                    {
                        PlayerId = _playerId,
                        Damage = Random(10, 41)
                    };

                    SendAction(damage, token);
                    return;

                case 1:
                    JumpPadPlayerEnterPacket padEnter = new() { PadEntityId = target };

                    SendAction(padEnter, token);
                    await Task.Delay(1500, token);

                    JumpPadPlayerExitPacket padExit = new() { PadEntityId = target };

                    SendAction(padExit, token);
                    return;

                case 2:
                case 3:
                    ToolPlayerEnterPacket enter = new()
                    {
                        ToolEntityId = target,
                        PlayerId = _playerId ?? string.Empty
                    };

                    SendAction(enter, token);
                    await Task.Delay(2000, token);

                    ToolPlayerExitPacket exit = new()
                    {
                        ToolEntityId = target,
                        PlayerId = _playerId ?? string.Empty
                    };

                    SendAction(exit, token);
                    return;
            }
        }
        catch (OperationCanceledException)
        {
            // 스테이지 종료 등으로 취소됨
        }
        finally
        {
            lock (_sync)
            {
                // 같은 사건의 소스일 때만 비운다 (취소 뒤 새 사건이 이미 시작됐을 수 있다)
                if (ReferenceEquals(_miscCts, cts)) _miscCts = null;
            }
        }
    }
}
