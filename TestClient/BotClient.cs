using System.Buffers;
using System.Buffers.Binary;
using System.Diagnostics;
using System.Net.Sockets;
using System.Numerics;
using MemoryPack;
using Protocol;

namespace TestClient;

/// <summary>
/// 봇 단계
/// </summary>
public enum BotPhase
{
    Pending,       // 시작 대기
    Connecting,    // TCP 연결 중
    Handshaking,   // Hello 티켓 대기
    CreatingRoom,  // 호스트: 방 생성 응답 대기
    WaitingRoom,   // 게스트: 호스트의 방 id 대기
    Joining,       // 게스트: 입장 응답 대기
    Lobby,         // 로비
    Kitchen,       // 주방
    StageResult,   // 정산 대기/확인
    Disconnecting, // 종료 중
    Closed,        // 종료 완료
    Failed         // 실패
}

// 시뮬레이션 클라이언트 한 명: 접속·송수신·주기 패킷·RTT 프로브 (게임 흐름과 요리 스크립트는 BotGamePlay.cs)
public sealed partial class BotClient
{
    private const int HeaderSize = 6;
    private const int FrameCapacity = 256;

    // 프레임의 지연 측정 표식: >= 0은 이동 프로브 칸, PingStamp는 핑 RTT
    private const int PingStamp = -2;
    private const int ConnectTimeoutMs = 10_000;
    private const int DisconnectDrainMs = 150;
    private const int ProbeCapacity = 16;

    // Player 프리팹 기본값: 걷기 5, 달리기 배율 1.5
    private const float WalkSpeed = 5f;
    private const float RunSpeed = 7.5f;

    // 이동 영역 (MainScene 좌표계 근사): 주방은 도구 스폰 지점 주변, 로비는 원점 주변
    private static readonly Vector3 LobbyCenter = new(0f, 0f, 0f);
    private static readonly Vector3 KitchenCenter = new(33f, 2f, -30f);
    private const float AreaHalfWidth = 9f;
    private const float AreaHalfDepth = 6f;

    // 명시적 종료 프레임: 길이 0 + C_Disconnect
    private static readonly byte[] _disconnectFrame = { 0, 0, 0, 0, (byte)PacketId.C_Disconnect, 0 };

    private static int _nextId;
    private static readonly ushort _movePacketId = (ushort)PacketId.C_PlayerMove;
    private static readonly ushort _pingPacketId = (ushort)PacketId.C_Ping;

    private readonly LoadTester _tester;
    private readonly LoadTestOptions _options;
    private readonly BotPair _pair;
    private readonly Random _rng;

    // 봇 상태 동기화: 스케줄러 스레드(Tick), 수신 스레드(HandlePacket), 요리 스크립트가 공유한다
    private readonly object _sync = new();

    private readonly object _sendQueueLock = new();
    private readonly Queue<Frame> _sendQueue = new();

    // 핫패스 직렬화 버퍼 (필요하면 스스로 넓힌다)
    private readonly ArrayBufferWriter<byte> _frameWriter = new(FrameCapacity);
    private bool _flushing;

    private readonly PacketReceiver _receiver = new();
    private TcpClient? _client;
    private NetworkStream? _stream;
    private int _phase = (int)BotPhase.Pending;
    private long _closeAt;

    // 이동 RTT 프로브 링: 보낸 이동 패킷의 시각과 위치 (S_WorldState 반영 대조용)
    private readonly long[] _probeAt = new long[ProbeCapacity];
    private readonly float[] _probeX = new float[ProbeCapacity];
    private readonly float[] _probeY = new float[ProbeCapacity];
    private readonly float[] _probeZ = new float[ProbeCapacity];
    private int _probeHead;
    private int _probeCount;
    private Vector3 _lastProbePosition;

    // 핫패스용 재사용 패킷
    private readonly PlayerMovementPacket _movePacket = new();
    private readonly PingPongPacket _pingPacket = new();

    private Vector3 _position;
    private Vector2 _moveDir;
    private float _moveSpeed = WalkSpeed;
    private float _moveRemaining;
    private float _yaw;
    private bool _moveIdle;
    private bool _isRun;
    private long _lastMoveAt;
    private long _nextMoveAt;
    private long _nextPingAt;
    private long _nextChatAt;
    private long _pingSentAt; // Stopwatch timestamp (0 = 미전송)
    private long _chatSentAt;

    public int Id { get; }
    public bool IsHost { get; }

    public BotPhase Phase => (BotPhase)Volatile.Read(ref _phase);

    public bool IsTerminal => Phase is BotPhase.Closed or BotPhase.Failed;

    public BotClient(LoadTester tester, BotPair pair, bool isHost)
    {
        _tester = tester;
        _options = tester.Options;
        _pair = pair;
        IsHost = isHost;
        Id = Interlocked.Increment(ref _nextId) - 1;
        _rng = new Random(unchecked((int)(_options.Seed + (uint)Id * 2654435761u)));

        _receiver.OnPacket = HandlePacket;

        for (int i = 0; i < _tools.Length; i++)
        {
            _tools[i] = new List<long>();
        }

        _tester.AddPhaseCount(BotPhase.Pending, 1);
    }

    private static long NowMs => LoadTester.NowMs;

    private static double ToMs(long startTimestamp)
    {
        return (Stopwatch.GetTimestamp() - startTimestamp) * 1000.0 / Stopwatch.Frequency;
    }

    public void Start()
    {
        lock (_sync)
        {
            SetPhase(BotPhase.Connecting);
        }

        _ = ConnectAsync();
    }

    private async Task ConnectAsync()
    {
        try
        {
            TcpClient client = new();

            // 실제 클라와 동일하게 Nagle을 끈다 (서버와 같은 조건)
            client.NoDelay = true;

            using CancellationTokenSource timeout = new(TimeSpan.FromMilliseconds(ConnectTimeoutMs));

            await client.ConnectAsync(_options.Host, _options.Port, timeout.Token);

            NetworkStream stream = client.GetStream();
            long now = NowMs;
            bool cancelled;

            lock (_sync)
            {
                cancelled = Phase == BotPhase.Disconnecting;

                _client = client;
                _stream = stream;
                _nextPingAt = now + Random(0, _options.PingIntervalMs);
                _phaseDeadlineAt = now + HandshakeTimeoutMs;
            }

            if (cancelled)
            {
                CloseSocket();

                lock (_sync)
                {
                    SetPhase(BotPhase.Closed);
                }

                return;
            }

            _ = ReceiveLoopAsync(stream);

            if (_options.UseHello)
            {
                SessionHelloPacket hello = new()
                {
                    ProtocolVersion = 1,
                    Capabilities = (int)(SessionCapability.Reconnect | SessionCapability.ServerHeartbeat),
                    RequestId = now
                };

                lock (_sync)
                {
                    Send(hello);
                    SetPhase(BotPhase.Handshaking);
                }
            }
            else
            {
                OnHandshakeDone();
            }
        }
        catch (Exception ex)
        {
            lock (_sync)
            {
                if (Phase == BotPhase.Disconnecting)
                {
                    CloseSocket();
                    SetPhase(BotPhase.Closed);
                    return;
                }

                _tester.Log($"bot {Id}: connect failed: {ex.GetType().Name}: {ex.Message}");
                _tester.RecordConnectFailure();
                Fail();
            }
        }
    }

    private async Task ReceiveLoopAsync(NetworkStream stream)
    {
        bool protocolError = false;

        try
        {
            await _receiver.StartAsync(stream);
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
            // 연결 리셋 또는 우리 쪽 종료로 닫힘
        }
        catch (Exception)
        {
            // 잘못된 패킷 크기/버퍼 초과: 실제 클라라면 여기서 끊기는 상황이다
            protocolError = true;
        }

        OnConnectionClosed(protocolError);
    }

    // 공유 스케줄러가 5ms마다 호출한다 (주기 패킷, 단계 마감, 에코 마감)
    public void Tick(long now)
    {
        if (IsTerminal) return;

        try
        {
            TickCore(now);
        }
        catch (Exception ex)
        {
            // 봇 하나의 오류가 전체 측정을 멈추지 않게 한다: 이 봇만 실패로 넘긴다
            _tester.Log($"bot {Id}: tick error: {ex.GetType().Name}: {ex.Message}");
            Fail();
        }
    }

    private void TickCore(long now)
    {
        lock (_sync)
        {
            BotPhase phase = Phase;

            if (phase is BotPhase.Closed or BotPhase.Failed) return;

            if (_echo != null && now >= _echo.DeadlineMs) CompleteEcho(false);

            if (_phaseDeadlineAt != 0 && now >= _phaseDeadlineAt) OnPhaseTimeout();

            if (Phase == BotPhase.Disconnecting)
            {
                if (now >= _closeAt) CloseSocket();

                return;
            }

            if (_stream == null) return;

            if (now >= _nextPingAt)
            {
                SendPing();
                _nextPingAt = now + _options.PingIntervalMs;
            }

            if (_options.ChatHz > 0f && _inRoom && now >= _nextChatAt)
            {
                SendChatProbe();
                _nextChatAt = now + (long)(1000 / _options.ChatHz);
            }

            if (_inRoom && now >= _nextMoveAt)
            {
                float deltaTime = MathF.Min((now - _lastMoveAt) / 1000f, 0.25f);

                _lastMoveAt = now;
                AdvanceMovement(deltaTime);
                SendMove();

                _nextMoveAt += _options.MoveIntervalMs;

                if (_nextMoveAt <= now) _nextMoveAt = now + _options.MoveIntervalMs;
            }

            switch (Phase)
            {
                case BotPhase.WaitingRoom: TickWaitingRoom(now); break;
                case BotPhase.Lobby: TickLobby(now); break;
                case BotPhase.Kitchen: TickKitchen(now); break;
                case BotPhase.StageResult: TickStageResult(now); break;
            }
        }
    }

    // === 주기 패킷 ===

    // 이동 상태를 주기만큼 진행한다 (가만히 있을 때도 실제 클라처럼 같은 위치를 계속 보낸다)
    private void AdvanceMovement(float deltaTime)
    {
        if (_moveRemaining <= 0f) PickMoveSegment();

        if (_moveIdle)
        {
            _moveRemaining -= deltaTime;
            _moveDir = Vector2.Zero;
            _isRun = false;
            return;
        }

        Vector2 delta = _moveDir * (_moveSpeed * deltaTime);
        Vector3 next = _position + new Vector3(delta.X, 0f, delta.Y);
        Vector3 center = _inKitchen ? KitchenCenter : LobbyCenter;

        // 영역을 벗어나면 진행 방향을 반사한다
        if (next.X < center.X - AreaHalfWidth || next.X > center.X + AreaHalfWidth)
        {
            _moveDir.X = -_moveDir.X;
            next.X = _position.X;
        }

        if (next.Z < center.Z - AreaHalfDepth || next.Z > center.Z + AreaHalfDepth)
        {
            _moveDir.Y = -_moveDir.Y;
            next.Z = _position.Z;
        }

        _moveRemaining -= deltaTime;
        _position = next;
        _yaw = MathF.Atan2(_moveDir.X, _moveDir.Y) * (180f / MathF.PI);
    }

    private void PickMoveSegment()
    {
        if (Random(100) < 10)
        {
            // 잠시 멈춘다
            _moveIdle = true;
            _moveRemaining = Random(500, 1500) / 1000f;
            return;
        }

        _moveIdle = false;
        _moveDir = new Vector2((float)(_rng.NextDouble() * 2 - 1), (float)(_rng.NextDouble() * 2 - 1));
        _moveDir = _moveDir.LengthSquared() < 0.0001f ? Vector2.UnitX : Vector2.Normalize(_moveDir);
        _isRun = Random(100) < 40;
        _moveSpeed = _isRun ? RunSpeed : WalkSpeed;
        _moveRemaining = Random(20, 80) / 10f;
    }

    // 이동 패킷 전송. interaction을 주면 실제 클라의 1회성 행동 플래그(칼 휘두르기 등)처럼 즉시 한 번만 보낸다
    private void SendMove(PlayerInteraction interaction = PlayerInteraction.None, CatchableObjType heldType = CatchableObjType.Default)
    {
        bool oneShot = interaction != PlayerInteraction.None;

        // 이동 RTT 프로브: 위치가 바뀐 주기 패킷만 기록한다 (S_WorldState의 위치 값으로 대조).
        // 정지 중인 위치는 서버가 다시 보내지 않으므로 기록하지 않는다
        bool probe = !oneShot && _inRoom && _position != _lastProbePosition;

        // 실제 클라는 C_PlayerMove에 PlayerId를 보내지 않는다 (서버가 세션으로 송신자를 식별)
        _movePacket.Position = _position;
        _movePacket.Rotation = Quaternion.CreateFromAxisAngle(Vector3.UnitY, _yaw * MathF.PI / 180f);
        _movePacket.CombinedState = new PlayerCombinedState(
            PlayerPhysicalMode.Default,
            _moveDir,
            _isRun,
            interaction,
            oneShot ? heldType : _heldType);

        Send(_movePacket, _movePacketId, probe ? ReserveProbe() : -1);

        if (oneShot)
        {
            // 실제 클라는 즉시 스냅샷을 보낼 때 주기 타이머를 0으로 되돌린다
            _nextMoveAt = NowMs + _options.MoveIntervalMs;
            _lastMoveAt = NowMs;
            return;
        }

        if (probe) _lastProbePosition = _position;
    }

    // 프로브 링에 칸을 하나 확보하고 위치를 기록한다 (송신 시각은 실제로 소켓에 쓰는 순간에 찍힌다)
    private int ReserveProbe()
    {
        if (_probeCount == ProbeCapacity)
        {
            _probeHead = (_probeHead + 1) % ProbeCapacity;
            _probeCount--;
        }

        int index = (_probeHead + _probeCount) % ProbeCapacity;

        _probeAt[index] = 0;
        _probeX[index] = _position.X;
        _probeY[index] = _position.Y;
        _probeZ[index] = _position.Z;
        _probeCount++;

        return index;
    }

    private void SendPing()
    {
        _pingPacket.TimeMs = NowMs;
        _pingSentAt = 0;

        Send(_pingPacket, _pingPacketId, PingStamp);
    }

    // 기존 LoadTester 방식의 채팅 에코 RTT 프로브 (--chat-hz, 기본 사용 안 함)
    private void SendChatProbe()
    {
        _chatKey = $"{Id}:{_chatSeq++}";
        _chatSentAt = Stopwatch.GetTimestamp();

        ChatMessagePacket packet = new()
        {
            Message = _chatKey
        };

        Send(packet);
    }

    // === 수신 ===

    private void HandlePacket(PacketId id, ReadOnlySpan<byte> body)
    {
        lock (_sync)
        {
            _tester.Traffic.RecordReceived((ushort)id, body.Length + HeaderSize);

            if (IsTerminal) return;

            if (_options.TraceBotId == Id) _tester.Trace($"S->C {id} ({body.Length}B)");

            switch (id)
            {
                case PacketId.S_Pong: HandlePong(); break;
                case PacketId.S_SessionTicket: HandleSessionTicket(body); break;
                case PacketId.S_JoinRoom: HandleJoinRoom(body); break;
                case PacketId.S_PlayerEnter: HandlePlayerEnter(body); break;
                case PacketId.S_PlayerLeave: HandlePlayerLeave(body); break;
                case PacketId.S_OpenDoor: HandleOpenDoor(body); break;
                case PacketId.S_StageSet: HandleStageSet(body); break;
                case PacketId.S_StageStart: HandleStageStart(body); break;
                case PacketId.S_StageStop: HandleStageStop(); break;
                case PacketId.S_StageResult: HandleStageResult(); break;
                case PacketId.S_LobbyMove: OnLobbyReturned(); break;
                case PacketId.S_Heartbeat: HandleHeartbeat(body); break;
                case PacketId.S_ToolRegister: HandleToolSpawn(body, registered: true); break;
                case PacketId.S_ToolSpawn: HandleToolSpawn(body, registered: false); break;
                case PacketId.S_IngraedientConveySpawn: HandleConveySpawn(body); break;
                case PacketId.S_WorldState: HandleWorldState(body); break;
                case PacketId.S_ChatMessage: HandleChat(body); break;
                case PacketId.S_CookStart: HandleCookStart(body); break;
                case PacketId.S_PotCookComplete: HandlePotCookComplete(body); break;
                case PacketId.S_IngredientDistanceRequest: HandleDistanceRequest(body); break;
            }
        }
    }

    // === 송신 ===

    private void Send<T>(T packet) where T : class
    {
        Send(packet, (ushort)PacketTypeRegistry.GetId(packet.GetType(), false));
    }

    // 호출부가 _sync을 보유해야 한다 (프레임 버퍼와 송신 큐를 단일 스레드처럼 쓴다)
    // probeIndex >= 0이면 이동 RTT 프로브 칸: 실제로 소켓에 쓰는 순간에 시각을 기록한다
    private void Send<T>(T packet, ushort id, int probeIndex = -1) where T : class
    {
        if (_stream == null) return;

        _frameWriter.Clear();
        MemoryPackSerializer.Serialize(_frameWriter, packet);

        ReadOnlySpan<byte> body = _frameWriter.WrittenSpan;
        int length = HeaderSize + body.Length;
        byte[] buffer = ArrayPool<byte>.Shared.Rent(length);

        body.CopyTo(buffer.AsSpan(HeaderSize));

        BinaryPrimitives.WriteInt32LittleEndian(buffer, length - HeaderSize);
        BinaryPrimitives.WriteUInt16LittleEndian(buffer.AsSpan(4, 2), id);

        _tester.Traffic.RecordSent(id, length);
        EnqueueFrame(buffer, length, probeIndex);

        if (_options.TraceBotId == Id) _tester.Trace($"C->S {(PacketId)id} ({length}B)");
    }

    private void SendRaw(byte[] frame, ushort id)
    {
        if (_stream == null) return;

        byte[] buffer = ArrayPool<byte>.Shared.Rent(frame.Length);

        frame.AsSpan().CopyTo(buffer);

        _tester.Traffic.RecordSent(id, frame.Length);
        EnqueueFrame(buffer, frame.Length, -1);

        if (_options.TraceBotId == Id) _tester.Trace($"C->S {(PacketId)id} ({frame.Length}B)");
    }

    // 송신 큐에 프레임을 넣고 필요하면 전송 루프를 시작한다.
    // 소켓 쓰기는 스레드 풀에서 한다: 쓰기 시스템 호출(건당 수십 µs)을 공유 스케줄러 스레드에서 떼어 놓는다
    private void EnqueueFrame(byte[] buffer, int length, int probeIndex)
    {
        lock (_sendQueueLock)
        {
            _sendQueue.Enqueue(new Frame(buffer, length, probeIndex));

            if (_flushing) return;

            _flushing = true;
        }

        _ = Task.Run(FlushAsync);
    }

    // 송신 큐의 프레임을 순서대로 전송한다 (프레임마다 별도 쓰기 — 실제 클라의 SendData와 동일)
    private async Task FlushAsync()
    {
        while (true)
        {
            NetworkStream? stream = _stream;
            Frame frame;

            lock (_sendQueueLock)
            {
                if (!_sendQueue.TryDequeue(out frame))
                {
                    _flushing = false;
                    return;
                }
            }

            if (stream != null)
            {
                // 프로브 시각은 큐에 넣은 순간이 아니라 실제로 쓰는 순간으로 잰다 (테스터 내부 지연이 RTT에 섞이지 않게 한다)
                int probeIndex = frame.ProbeIndex;

                if (probeIndex >= 0)
                {
                    if (Volatile.Read(ref _probeAt[probeIndex]) == 0)
                    {
                        Volatile.Write(ref _probeAt[probeIndex], Stopwatch.GetTimestamp());
                    }
                }
                else if (probeIndex == PingStamp)
                {
                    Volatile.Write(ref _pingSentAt, Stopwatch.GetTimestamp());
                }

                try
                {
                    await stream.WriteAsync(frame.Buffer.AsMemory(0, frame.Length));
                }
                catch (Exception)
                {
                    // 전송 실패: 연결이 끊긴 것으로 보고 소켓을 닫아 수신 루프를 끝낸다
                    CloseSocket();
                }
            }

            ArrayPool<byte>.Shared.Return(frame.Buffer);
        }
    }

    // === 연결 정리 ===

    // 종료 시작. drop이면 종료 프레임 없이 바로 끊는다 (크래시/네트워크 유실 재현)
    public void BeginDisconnect(bool drop)
    {
        lock (_sync)
        {
            if (Phase == BotPhase.Pending)
            {
                SetPhase(BotPhase.Closed);
                return;
            }

            if (IsTerminal)
            {
                CloseSocket();
                return;
            }

            StopCookLoop();
            SetPhase(BotPhase.Disconnecting);
            _phaseDeadlineAt = 0;

            if (drop || _stream == null)
            {
                CloseSocket();
                return;
            }

            // 명시적 종료 프레임: 서버가 유예 시간 없이 즉시 정리한다
            SendRaw(_disconnectFrame, (ushort)PacketId.C_Disconnect);
            _closeAt = NowMs + DisconnectDrainMs;
        }
    }

    // 복구 불가 실패: 방 단위 재시작으로 넘긴다
    private void Fail()
    {
        if (IsTerminal) return;

        SetPhase(BotPhase.Failed);
        _pair.MarkBroken(this);
        CloseSocket();
    }

    private void CloseSocket()
    {
        lock (_sync)
        {
            TcpClient? client = _client;

            _client = null;
            _stream = null;

            try
            {
                client?.Close();
            }
            catch (Exception)
            {
                // 이미 닫힌 소켓
            }
        }
    }

    // 수신 루프 종료 (서버 종료/리셋/파싱 오류)
    private void OnConnectionClosed(bool protocolError)
    {
        lock (_sync)
        {
            _stream = null;
            _phaseDeadlineAt = 0;

            lock (_sendQueueLock)
            {
                while (_sendQueue.TryDequeue(out Frame frame))
                {
                    ArrayPool<byte>.Shared.Return(frame.Buffer);
                }
            }

            StopCookLoop();
            CompleteEcho(false);

            if (Phase == BotPhase.Disconnecting)
            {
                SetPhase(BotPhase.Closed);
                return;
            }

            if (IsTerminal) return;

            if (protocolError)
            {
                _tester.RecordProtocolError();
            }
            else
            {
                _tester.RecordDropped();
            }

            Fail();
        }
    }

    // === 공용 헬퍼 ===

    private void SetPhase(BotPhase phase)
    {
        int previous = Interlocked.Exchange(ref _phase, (int)phase);

        if (previous == (int)phase) return;

        _tester.AddPhaseCount((BotPhase)previous, -1);
        _tester.AddPhaseCount(phase, 1);
    }

    // _sync 보유 중에만 호출한다
    private int Random(int maxExclusive)
    {
        return _rng.Next(maxExclusive);
    }

    private int Random(int minInclusive, int maxExclusive)
    {
        return _rng.Next(minInclusive, maxExclusive);
    }

    private void SendAction<T>(T packet, CancellationToken token) where T : class
    {
        token.ThrowIfCancellationRequested();

        lock (_sync)
        {
            Send(packet);
        }
    }

    private readonly record struct Frame(byte[] Buffer, int Length, int ProbeIndex);
}
