using Protocol;
using SuperSocket.Server.Abstractions.Session;
using System.Numerics;

namespace Server;

/// <summary>
/// 플레이어 연결 상태 (세션 레코드 상태와 별개로 Room 동기화/작업 펜싱에 사용된다)
/// </summary>
public enum PlayerConnectionState
{
    Live,        // 정상 증분 동기화 중
    Detached,    // 연결 끊김 (유예 시간 동안 보존, 전송 대상 아님)
    Syncing,     // 재접속 바인딩 완료, 스냅샷 전송 중
    AwaitingAck, // 스냅샷 전송 완료, ACK 대기 (ACK 전 증분은 pending 배치에 보관)
}

public class Player : Entity
{
    public string PlayerId { get; set; }
    public IAppSession Session { get; set; }
    public float LastPingTime { get; set; }
    public float Ping
    {
        get => _ping;
        set
        {
            _ping = value;
            MakeDirty(DirtyMask.Ping);
        }
    }
    public PlayerCombinedState State
    {
        get => _state;
        set
        {
            if (_state.Equals(value)) return;

            _state = value;
            MakeDirty(DirtyMask.Transform);
        }
    }
    public Entity? HoldingEntity { get; set; }
    public Vector3 Position
    {
        get => _position;
        set
        {
            if (_position == value) return;

            _position = value;
            MakeDirty(DirtyMask.Transform);
        }
    }
    public int Hp
    {
        get => _hp;
        set
        {
            value = Math.Max(0, value);

            if (_hp == value) return;

            _hp = value;
            MakeDirty(DirtyMask.Hp);
        }
    }

    public Quaternion Rotation
    {
        get => _rotation;
        set
        {
            if (_rotation == value) return;

            _rotation = value;
            MakeDirty(DirtyMask.Transform);
        }
    }

    // 코스튬 상태 (변경 시 즉시 브로드캐스트되고, 참가자 간 동기화에 사용된다 — 틱 동기화 대상은 아니다)
    // null은 거울에서 확정한 적 없음을 뜻한다: 모든 슬롯이 0인 값(옷을 모두 벗고 확정)과
    // 구분하기 위해 참가 시점 동기화에서는 null인 플레이어의 코스튬을 전송하지 않는다 (기본 외형 유지)
    public CostumeData? Costume { get; set; }

    // 요리 칭호 스탯 카운터 (Player는 재접속 시 재사용되므로 유예/재접속 중에도 누적값이 유지된다)
    public PlayerTitleStat TitleStat { get; } = new();

    // 연결 상태 (재접속/유예 판정과 전송 분기에 사용, 크로스 스레드에서 읽힌다)
    public volatile PlayerConnectionState ConnectionState = PlayerConnectionState.Live;

    public const int MaxHp = 100;

    private PlayerCombinedState _state;
    private int _hp = MaxHp;
    private float _ping;
    private Vector3 _position;
    private Quaternion _rotation;

    // 이동 거리 측정에서 순간이동(리스폰 텔레포트)으로 판정할 위치 델타 임계값 (m)
    // 클라 이동 패킷이 0.05s 주기라 최대 이동 속도 기준 1패킷당 이동거리보다 충분히 큰 값으로 잡는다
    // 주의: 래그돌 넘어짐/폭발 넉백 등으로 생긴 큰 델타와는 구분할 수 없는 근사치다
    private const float MoveDeltaTeleportThreshold = 3f;

    // 리스폰(서버 주도 순간이동) 다음의 큰 위치 델타를 이동 거리 측정에서 제외하기 위한 플래그
    private bool _skipNextMoveDelta;

    private PacketBatch _batch = new();        // 라이브 증분 배치
    private PacketBatch _pendingBatch = new(); // 재접속 ACK 전 증분 보관 배치
    private PacketBatch? _spareBatch;          // 전송 완료된 배치 재사용용 (_batchLock 보호, 용량 상한 이하만 보관)

    // 배치 전송 백프레셔: 전송 중에도 라이브 배치에는 계속 쌓이며, 이 상한을 넘으면 세션을 종료한다
    private const int MaxInflightBatchBytes = 64 * 1024;

    private bool _sendInFlight;   // 배치 전송 진행 중 (_batchLock 보호)
    private bool _sendAborted;    // 전송 실패/오버플로로 배치 전송 중단 (_batchLock 보호)
    private int _sendGeneration;  // ResetBatches마다 증가하는 배치 세대
    private Room? _sendRoom;      // 진행 중인 배치 전송을 시작한 룸

    // 틱 스냅샷 재사용 객체 (직렬화가 같은 틱 안에서 끝나므로 다음 틱에 다시 채워도 안전)
    private readonly PlayerMovementPacket _movementSnapshot = new();
    private readonly PingResultPacket _pingSnapshot = new();
    private readonly PlayerHpPacket _hpSnapshot = new();

    // 배치 보관 동기화: 상태 인지 전송(네트워크 스레드)과 샤드 작업(AddBatch/Flush)의 경합을 막는다
    private readonly object _batchLock = new();

    public void Init()
    {
        Entity? heldEntity = HoldingEntity;

        if (heldEntity != null)
        {
            heldEntity.Parent = null;
        }

        // 컨테이너 도구(솥/오븐/쓰레기통) 안에 있으면 멤버십부터 정리한다 (잔류 참조 방지)
        if (Parent is ContainerTool container)
        {
            container.RemovePlayer(this);
        }

        Parent = null;
        Hp = MaxHp;
        _skipNextMoveDelta = false;
    }

    // 리스폰 순간이동 다음의 큰 위치 델타를 이동 거리 측정에서 제외한다
    // 플래그가 설정돼 있고 델타가 순간이동 임계값 이상일 때만 소비한다 (해제 후 true 반환)
    // 임계 미만의 델타(래그돌 상태의 소규모 이동 포함)는 플래그를 유지한 채 false 반환으로 정상 카운트된다
    // 플래그가 남아 있으면(리스폰 텔레포트 델타가 임계 미만) 다음 큰 델타 1회를 스킵할 수 있으나,
    // 그런 큰 델타는 사실상 리스폰/이동 불가 상황뿐이고 스테이지 시작 시 TitleStat 초기화와 함께 자연 정리된다
    public bool ConsumeSkipNextMoveDelta(float delta)
    {
        if (!_skipNextMoveDelta) return false;
        if (delta < MoveDeltaTeleportThreshold) return false;

        _skipNextMoveDelta = false;

        return true;
    }

    // 일반 전송: 연결 상태에 따라 직접 전송하거나 pending 배치에 보관/폐기한다 (ACK 게이팅 준수)
    public ValueTask Send(ReadOnlyMemory<byte> packet)
    {
        lock (_batchLock)
        {
            // 전송 실패/오버플로 이후에는 ResetBatches 전까지 어떤 패킷도 보내지 않는다
            if (_sendAborted) return ValueTask.CompletedTask;

            switch (ConnectionState)
            {
                case PlayerConnectionState.Live:
                    break;

                case PlayerConnectionState.Syncing:
                case PlayerConnectionState.AwaitingAck:
                    // 스냅샷 ACK 전 패킷은 pending 배치에 보관했다가 ACK 후 일괄 전송한다
                    _pendingBatch.Add(packet);
                    return ValueTask.CompletedTask;

                default:
                    // 연결 끊김 등: 전송 대상이 아니므로 폐기한다
                    return ValueTask.CompletedTask;
            }
        }

        return LatencySimulator.SendAsync(Session, packet);
    }

    // 제어 전송: 하트비트/세션 협상/스냅샷 청크 등 연결 상태와 무관하게 즉시 전송해야 하는 패킷용
    // 전송 결과를 내부에서 관찰하므로 호출부는 반환값을 기다리지 않아도 된다
    public ValueTask SendControl(ReadOnlyMemory<byte> packet)
    {
        IAppSession session = Session;

        try
        {
            SendObserver.Observe(LatencySimulator.SendAsync(session, packet), session);
        }
        catch (Exception ex)
        {
            SendObserver.ReportFailure(ex, session);
        }

        return ValueTask.CompletedTask;
    }

    // 전송 결과를 관찰하는 일반 전송 (호출부가 반환값을 무시하는 경로용)
    public void SendObserved(ReadOnlyMemory<byte> packet)
    {
        IAppSession session = Session;

        try
        {
            SendObserver.Observe(Send(packet), session);
        }
        catch (Exception ex)
        {
            SendObserver.ReportFailure(ex, session);
        }
    }

    // 세대 펜싱 게임플레이 작업 푸시 (Player.Room 대상): 패킷을 보낸 수신 세션과 세대를 캡처해
    // 실행 시점에 (player.Session == 수신 세션 && 세대 일치 && Live) 재검증한다
    // (mutable한 Player.Session이 아니라 수신 세션 기준이므로 재접속 경합 중 오래된 작업이 새 세대로 통과하지 못한다)
    public void PushGameplayJob(Session session, Action<Room> job)
    {
        Room? room = Room;

        if (room == null) return;

        PushGameplayJob(session, room, job);
    }

    // 세대 펜싱 게임플레이 작업 푸시 (대상 룸을 직접 지정: 룸 참가/퇴장 요청 등)
    public void PushGameplayJob(Session session, Room room, Action<Room> job)
    {
        PushGameplayJob(session, room, job, null);
    }

    // 세대 펜싱 게임플레이 작업 푸시 (폐기 시 롤백 지정): 펜싱 실패로 폐기되면 rollback을 실행한다
    // (생성 직후 참가가 폐기되는 경우 생성된 빈 방을 회수하는 등 확정 전 자원을 정리한다)
    public void PushGameplayJob(Session session, Room room, Action<Room> job, Action? rollback)
    {
        int generation = session.BindingGeneration;

        room.PushJob(() =>
        {
            // 실행 시점에 수신 세션이 여전히 현재 바인딩 세션인지 재검증한다
            // (재접속으로 세션이 교체됐거나 세대가 어긋난 오래된 작업은 조용히 폐기한다)
            if (ConnectionState != PlayerConnectionState.Live
                || !ReferenceEquals(Session, session)
                || session.BindingGeneration != generation)
            {
                rollback?.Invoke();
                return;
            }

            job(room);
        });
    }

    public void ApplyDamage(int damage)
    {
        if (damage <= 0) return;

        Hp -= damage;

        // HP가 0이 되면 부활시킨다 (스폰 지점으로 복귀)
        if (Hp <= 0) Respawn();
    }

    // 즉사 처리: HP를 0으로 만들고 부활시킨다 (오븐 조리 완료 등)
    public void Kill()
    {
        Hp = 0;

        Respawn();
    }

    // 룸 퇴장: 펜싱 경로로 통일한다 (요청 시점의 Room을 캡처해 실행 시점 재참조를 막는다)
    public void LeaveRoom(Session session)
    {
        Room? room = Room;

        if (room == null) return;

        PushGameplayJob(session, room, targetRoom => targetRoom.Leave(this));
    }

    // 리스폰: 소유/부모 정보를 초기화하고 클라의 고정 스폰포인트로 되돌리도록 패킷 전송
    public void Respawn()
    {
        TitleStat.Add(TitleStatType.KnockoutCount, 1); // 기절(HP 0 부활, Kill 포함) 횟수를 카운트한다

        Init();

        _skipNextMoveDelta = true; // 리스폰 순간이동 다음의 첫 이동 델타는 이동 거리 측정에서 제외한다

        if (Room == null) return;

        PlayerRespawnPacket packet = new()
        {
            PlayerID = PlayerId
        };

        Room.BroadCastPacket(packet);
    }

    public void AddBatch(ReadOnlyMemory<byte> packet)
    {
        lock (_batchLock)
        {
            // Detached: 전송 대상이 아니므로 증분을 폐기한다
            if (ConnectionState == PlayerConnectionState.Detached) return;

            // 전송 실패/오버플로 이후: ResetBatches 전까지 증분을 쌓지 않는다
            if (_sendAborted) return;

            // Syncing/AwaitingAck: ACK 전 증분은 pending 배치에 보관했다가 ACK 후 일괄 전송한다
            if (ConnectionState is PlayerConnectionState.Syncing or PlayerConnectionState.AwaitingAck)
            {
                _pendingBatch.Add(packet);
                return;
            }

            _batch.Add(packet);
        }
    }

    public void Flush()
    {
        // 라이브 상태에서만 라이브 배치를 전송한다 (Syncing 중 누적분은 ACK 후 FlushPending으로 전송)
        if (ConnectionState != PlayerConnectionState.Live) return;

        ReadOnlyMemory<byte> sendBuffer = ReadOnlyMemory<byte>.Empty;
        PacketBatch? sendBatch = null;
        int generation = 0;
        bool overflow = false;
        int overflowBytes = 0;

        lock (_batchLock)
        {
            if (_sendAborted) return;

            if (_sendInFlight)
            {
                // 진행 중인 전송이 끝날 때까지는 새 배치를 만들지 않는다.
                // 라이브 배치가 상한을 넘으면 세션을 종료해 메모리 증가를 멈춘다.
                if (_batch.WrittenCount > MaxInflightBatchBytes)
                {
                    overflow = true;
                    overflowBytes = _batch.WrittenCount;
                    _sendAborted = true;
                    _batch.Clear();
                    _pendingBatch.Clear();
                }
            }
            else if (_batch.WrittenCount > 0)
            {
                sendBatch = _batch;
                sendBuffer = sendBatch.Build();
                _batch = RentBatch();
                _sendInFlight = true;
                _sendRoom = Room;
                generation = _sendGeneration;
            }
        }

        if (overflow)
        {
            Console.WriteLine($"[Player] inflight batch overflow: player={PlayerId}, bytes={overflowBytes}");
            _ = SendObserver.CloseSessionAsync(Session);
            return;
        }

        if (sendBatch == null) return;

        SendBatch(sendBatch, sendBuffer, generation);
    }

    // 재접속 ACK 이후 pending 배치의 누적 증분을 전송한다 (샤드 작업 안에서 호출)
    public void FlushPending()
    {
        // Live 전환 직후의 잔량 전송이므로 Live가 아니면 폐기한다 (종료 경합 방어)
        if (ConnectionState != PlayerConnectionState.Live) return;

        ReadOnlyMemory<byte> sendBuffer = ReadOnlyMemory<byte>.Empty;
        PacketBatch? sendBatch = null;
        int generation = 0;

        lock (_batchLock)
        {
            if (_sendAborted) return;

            // 진행 중인 배치 전송이 있으면 pending은 그대로 두고, 완료 시 재큐잉으로 전송한다
            if (_sendInFlight) return;
            if (_pendingBatch.WrittenCount == 0) return;

            sendBatch = _pendingBatch;
            sendBuffer = sendBatch.Build();
            _pendingBatch = RentBatch();
            _sendInFlight = true;
            _sendRoom = Room;
            generation = _sendGeneration;
        }

        if (sendBatch == null) return;

        SendBatch(sendBatch, sendBuffer, generation);
    }

    // 재접속 바인딩/퇴장 시 배치를 초기화한다 (미전송 증분 잔량 제거, 샤드 작업 안에서 호출)
    // 진행 중이던 전송은 세대 불일치로 완료 처리가 무시되며, 상태를 초기화해 새 세대 전송을 허용한다
    public void ResetBatches()
    {
        lock (_batchLock)
        {
            _batch.Clear();
            _pendingBatch.Clear();
            _sendGeneration++;
            _sendInFlight = false;
            _sendAborted = false;
            _sendRoom = null;
        }
    }

    // 배치 대여: 스페어가 있으면 꺼내 쓰고 없으면 새로 만든다 (_batchLock 보유 상태에서 호출)
    private PacketBatch RentBatch()
    {
        PacketBatch? batch = _spareBatch;
        _spareBatch = null;

        return batch ?? new();
    }

    // 배치 반환: 라이브/대기 배치와 같은 객체이거나 상한을 넘는 버퍼는 보관하지 않는다 (_batchLock 보유 상태에서 호출)
    private void ReturnBatch(PacketBatch batch)
    {
        if (ReferenceEquals(batch, _batch) || ReferenceEquals(batch, _pendingBatch)) return;
        if (_spareBatch != null) return;
        if (batch.Capacity > MaxInflightBatchBytes) return;

        batch.Clear();
        _spareBatch = batch;
    }

    public override void WriteSnapShot(WorldStatePacket packet, DirtyMask mask)
    {
        base.WriteSnapShot(packet, mask);

        if (mask.HasFlag(DirtyMask.Transform))
        {
            var state = State;

            PlayerMovementPacket movement = _movementSnapshot;
            movement.PlayerId = PlayerId;
            movement.Position = Position;
            movement.Rotation = Rotation;
            movement.CombinedState = state;

            packet.Players.Add(movement);

            if (state.Interaction != PlayerInteraction.None)
            {
                _state = new(
                    state.PhysicalMode,
                    state.MoveDir,
                    state.IsRun,
                    PlayerInteraction.None,
                    state.HeldObjType);

                MakeDirty(DirtyMask.Transform);
            }
        }

        if (mask.HasFlag(DirtyMask.Ping))
        {
            PingResultPacket ping = _pingSnapshot;
            ping.PlayerId = PlayerId;
            ping.Ping = Ping;

            packet.Pings.Add(ping);
        }

        if (mask.HasFlag(DirtyMask.Hp))
        {
            PlayerHpPacket hp = _hpSnapshot;
            hp.PlayerId = PlayerId;
            hp.Hp = Hp;

            packet.PlayerHps.Add(hp);
        }
    }

    // 배치 버퍼 전송: 결과를 동기/비동기 어느 쪽으로 받든 정확히 한 번 완료/실패 처리로 보낸다
    private void SendBatch(PacketBatch batch, ReadOnlyMemory<byte> sendBuffer, int generation)
    {
        IAppSession session = Session;
        ValueTask sendTask;

        try
        {
            sendTask = Send(sendBuffer);
        }
        catch (Exception ex)
        {
            SendObserver.ReportFailure(ex, session);
            OnBatchSendFailed(batch, generation);
            return;
        }

        if (sendTask.IsCompletedSuccessfully)
        {
            sendTask.GetAwaiter().GetResult();
            OnBatchSendCompleted(batch, generation);
            return;
        }

        _ = ObserveBatchSendAsync(sendTask, session, batch, generation);
    }

    // 비동기 배치 전송 관찰: 예외를 삼키지 않고 로그/종료로 처리하며 재시도 루프는 두지 않는다
    private async Task ObserveBatchSendAsync(ValueTask sendTask, IAppSession session, PacketBatch batch, int generation)
    {
        bool success;

        try
        {
            await sendTask.ConfigureAwait(false);
            success = true;
        }
        catch (Exception ex)
        {
            SendObserver.ReportFailure(ex, session);
            success = false;
        }

        try
        {
            if (success)
            {
                OnBatchSendCompleted(batch, generation);
            }
            else
            {
                OnBatchSendFailed(batch, generation);
            }
        }
        catch (Exception ex)
        {
            ServerLog.Guarded($"[Player] send completion error: player={PlayerId},", ex);
        }
    }

    // 배치 전송 완료: 전송 중 쌓인 배치가 있으면 샤드 작업으로 재큐잉한다 (완료 스레드에서 직접 처리하지 않는다)
    private void OnBatchSendCompleted(PacketBatch batch, int generation)
    {
        Room? room;
        bool flushNeeded;

        lock (_batchLock)
        {
            // 버퍼 소유권은 세대와 무관하게 전송을 시작한 쪽이 정확히 한 번 회수한다
            ReturnBatch(batch);

            if (generation != _sendGeneration) return;

            _sendInFlight = false;

            Room? currentRoom = Room;
            bool roomChanged = !ReferenceEquals(_sendRoom, currentRoom);

            _sendRoom = null;
            flushNeeded = !roomChanged && !_sendAborted
                && ConnectionState == PlayerConnectionState.Live
                && (_batch.WrittenCount > 0 || _pendingBatch.WrittenCount > 0);
            room = currentRoom;
        }

        if (!flushNeeded || room == null) return;

        try
        {
            room.PushJob(() =>
            {
                // 실행 시점에 룸이 바뀌었으면(퇴장/재접속) 재큐잉 작업은 폐기한다
                if (!ReferenceEquals(Room, room)) return;

                FlushQueuedBatches();
            });
        }
        catch (Exception ex)
        {
            ServerLog.Guarded($"[Player] flush requeue failed: player={PlayerId},", ex);
        }
    }

    // 배치 전송 실패: 대기 배치를 비우고 ResetBatches 전까지 전송을 동결한다 (재시도 루프 없음)
    private void OnBatchSendFailed(PacketBatch batch, int generation)
    {
        lock (_batchLock)
        {
            // 버퍼 소유권은 세대와 무관하게 전송을 시작한 쪽이 정확히 한 번 회수한다
            ReturnBatch(batch);

            if (generation != _sendGeneration) return;

            _sendInFlight = false;
            _sendAborted = true;
            _sendRoom = null;
            _batch.Clear();
            _pendingBatch.Clear();
        }
    }

    // 전송 완료 후 재큐잉된 샤드 작업: pending을 먼저 보내고, 이어서 라이브 배치를 보낸다
    private void FlushQueuedBatches()
    {
        FlushPending();
        Flush();
    }
}
