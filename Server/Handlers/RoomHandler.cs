using Protocol;

namespace Server;

public class RoomHandler : PacketHandlerBase
{
    [PacketHandler(PacketId.C_CreateRoom)]
    public static void CreateRoom(Session session, PacketPackageInfo package)
    {
        var packet = DeSerialize<CreateRoomPacket>(package.Body);
        ServerContext context = ServerContext.Instance;
        Player player = session.Player;

        // 단일 룸 P2P 정책:
        // - 루프백 호스트 모드에서는 로컬 호스트만 룸 생성/설정이 가능하다.
        // - 원격 전용 모드(!EnableLoopback)에서는 룸이 아직 없을 때 첫 피어만 룸을 생성할 수 있다.
        if (context.Config.EnableLoopback && !session.Connection.IsLocalLoopback)
        {
            JoinFail(session, isRoomNull: false);
            return;
        }

        string roomName = packet.RoomName ?? string.Empty;
        string roomPassword = packet.RoomPassword ?? string.Empty;

        if (context.RoomManager.TryCreateRoom(roomName, roomPassword, out Room hostRoom))
        {
            // 방 생성은 참가 확정 게임 루프 작업과 묶는다: 참가가 펜싱으로 폐기되면(종료 경합)
            // 생성된 빈 방을 회수해 유령 방이 남지 않게 한다.
            PushJoin(
                session,
                player,
                hostRoom,
                onDropped: () => context.RoomManager.RemoveRoomIfEmpty(hostRoom.Id));
            return;
        }

        // 원격 전용 모드에서 이미 호스트 룸이 존재하면 두 번째 방 생성을 거부한다
        if (!context.Config.EnableLoopback)
        {
            JoinFail(session, isRoomNull: false);
            return;
        }

        // 호스트가 AutoCreateRoomOnStart 등으로 이미 생성된 룸에 C_CreateRoom을 보낸 경우:
        // 게임 루프 스레드에서 빈 룸일 때만 이름/비밀번호를 갱신한 뒤 호스트를 참가시킨다
        PushJoin(
            session,
            player,
            hostRoom,
            beforeJoin: targetRoom =>
            {
                if (!targetRoom.IsDestroyed && targetRoom.PlayerCnt == 0)
                {
                    targetRoom.UpdateRoomInfo(roomName, roomPassword);
                }
            });
    }

    [PacketHandler(PacketId.C_GetRoom)]
    public static void GetRoom(Session session, PacketPackageInfo package)
    {
        var packet = DeSerialize<GetRoomPacket>(package.Body);
        RoomManager roomManager = ServerContext.Instance.RoomManager;

        // RoomDatas에 1건의 Id가 담겨 오면 공개 여부와 무관한 방 코드 조회(비밀번호 필요 여부 사전 확인 포함)로 처리한다
        if (packet.RoomDatas != null && packet.RoomDatas.Count == 1 && !string.IsNullOrWhiteSpace(packet.RoomDatas[0].Id))
        {
            string queryCode = packet.RoomDatas[0].Id.Trim();
            packet.RoomDatas.Clear();

            Room? matchedRoom = roomManager.GetRoom(queryCode);

            if (matchedRoom != null && matchedRoom.IsEnable())
            {
                packet.RoomDatas.Add(new RoomData()
                {
                    Id = matchedRoom.Id,
                    Name = matchedRoom.Name,
                    BIsPrivate = !string.IsNullOrEmpty(matchedRoom.Password)
                });
            }

            session.Player.Send(PacketSerializer.Serialize(packet, true));
            return;
        }

        var rooms = roomManager.GetEnableRooms();

        packet.RoomDatas ??= new();
        packet.RoomDatas.Clear();

        foreach (var room in rooms)
        {
            packet.RoomDatas.Add(new RoomData()
            {
                Id = room.Id,
                Name = room.Name,
                BIsPrivate = !string.IsNullOrEmpty(room.Password)
            });
        }

        session.Player.Send(PacketSerializer.Serialize(packet, true));
    }

    [PacketHandler(PacketId.C_JoinRoom)]
    public static void JoinRoom(Session session, PacketPackageInfo package)
    {
        var packet = DeSerialize<JoinRoomPacket>(package.Body);

        // RoomId가 비어 있으면 호스트의 단일 룸으로 직접 참가를 허용한다
        var room = ServerContext.Instance.RoomManager.GetRoom(packet.RoomId);

        if (room == null)
        {
            JoinFail(session, isRoomNull: true);
            return;
        }

        PushJoin(session, session.Player, room, checkPassword: true, password: packet.RoomPassword);
    }

    [PacketHandler(PacketId.C_LeaveRoom)]
    public static void LeaveRoom(Session session, PacketPackageInfo package)
    {
        // 룸 퇴장도 펜싱 경로로 통일한다 (Player.LeaveRoom에서 수신 세션 기준 재검증)
        session.Player.LeaveRoom(session);
    }

    public static void JoinRoom(Session session, Room room)
    {
        if (room == null)
        {
            JoinFail(session);
            return;
        }

        PushJoin(session, session.Player, room);
    }

    // 룸 참가 요청을 펜싱 게임 루프 작업으로 푸시한다
    // onDropped: 펜싱 실패로 작업이 폐기될 때의 롤백 (생성 직후 방 회수 등)
    // beforeJoin: 호스트가 자동 생성된 빈 룸에 참가하기 직전 메타데이터를 갱신할 때 사용
    private static void PushJoin(
        Session session,
        Player player,
        Room room,
        Action? onDropped = null,
        bool checkPassword = false,
        string? password = null,
        Action<Room>? beforeJoin = null)
    {
        int generation = session.BindingGeneration;

        player.PushGameplayJob(session, room, targetRoom =>
        {
            // 멱등 재참가 검사를 정원/비밀번호/파괴 검사보다 먼저 수행한다: 만원 방의 같은 룸 재요청도
            // 성공 응답을 받는다 (rebind 직후 같은 방 재참가 / JoinRoom 응답 유실 후 재시도 지원).
            // 이 분기는 Enter를 호출하지 않으므로 중복 등록이 발생하지 않는다
            if (ReferenceEquals(player.Room, targetRoom))
            {
                SendJoinSuccess(player, targetRoom);

                return;
            }

            beforeJoin?.Invoke(targetRoom);

            // 비밀번호 불일치 시 묵시적 드롭 대신 명시적 실패 응답을 보낸다
            if (checkPassword && !string.IsNullOrEmpty(targetRoom.Password) && targetRoom.Password != password)
            {
                JoinFail(session, isRoomNull: false);

                return;
            }

            // 파괴된/만원 방 참가 거부 (참가 작업 대기 중 방이 회수된 경우 포함)
            if (!targetRoom.IsEnable())
            {
                JoinFail(session, false);

                if (onDropped != null)
                {
                    onDropped();
                }

                return;
            }

            // 다른 룸에 속한 플레이어의 참가 요청은 거부한다 (이중 멤버십 방지).
            // 생성 직후 방에 대한 요청이 거부되면(이미 다른 룸 소속) 생성된 방을 회수한다
            if (player.Room != null)
            {
                JoinFail(session, false);

                if (onDropped != null)
                {
                    onDropped();
                }

                return;
            }

            PlayerEnterPacket playerEnterPacket = new()
            {
                NewPlayerID = player.PlayerId
            };

            var packet = PacketSerializer.Serialize(playerEnterPacket, true);

            foreach (var roomPlayer in targetRoom.Players)
            {
                roomPlayer.SendObserved(packet);
            }

            targetRoom.Enter(player);

            // 참가 확정 직후 재검증: 참가 도중 세션이 끊겼으면 즉시 퇴장으로 롤백한다.
            // 레코드가 있으면 record lock으로 종료 처리와 상호 배제한다:
            // 종료 처리가 먼저면 여기서 롤백, 참가가 먼저면 종료 측이 룸을 관측해 정리 job을 큐잉한다
            // (어느 쪽이든 플레이어가 룸에 영구 잔류하지 않는다.
            //  S_PlayerEnter를 받은 클라가 있으면 Leave가 S_PlayerLeave도 브로드캐스트한다)
            if (!IsJoinBindingValid(session, player, generation))
            {
                targetRoom.Leave(player);

                return;
            }

            SendJoinSuccess(player, targetRoom);
        },
        onDropped);
    }

    // 참가 확정 직후 바인딩 유효성 검사 (샤드 작업 내 재검증)
    private static bool IsJoinBindingValid(Session session, Player player, int generation)
    {
        SessionRecord? record = session.BoundRecord;

        if (record == null)
        {
            return player.ConnectionState == PlayerConnectionState.Live
                && ReferenceEquals(player.Session, session)
                && session.BindingGeneration == generation;
        }

        lock (record.Lock)
        {
            return record.State == SessionRecordState.Active
                && player.ConnectionState == PlayerConnectionState.Live
                && ReferenceEquals(player.Session, session)
                && session.BindingGeneration == generation;
        }
    }

    // 참가 성공 응답 전송 (최초 참가와 멱등 재요청이 동일한 응답을 받는다)
    // OtherPlayerId는 요청 플레이어 자신을 제외한 첫 번째 상대 플레이어 ID다 (룸에 상대가 없으면 빈 값).
    // 3인 이상 확장 방에서는 OtherPlayerId 외 나머지 기존 참가자도 S_PlayerEnter로 전달한다.
    private static void SendJoinSuccess(Player player, Room targetRoom)
    {
        Player? firstOther = targetRoom.Players.FirstOrDefault(other => !ReferenceEquals(other, player));

        JoinRoomPacket joinRoomPacket = new()
        {
            PlayerId = player.PlayerId,
            RoomId = targetRoom.Id,
            PlayerCnt = targetRoom.PlayerCnt,
            OtherPlayerId = firstOther?.PlayerId ?? ""
        };

        player.Send(PacketSerializer.Serialize(joinRoomPacket, true));

        // 2인 이하에서는 firstOther 외 추가 상대가 없으므로 기존 패킷 시퀀스와 동일하다
        foreach (var other in targetRoom.Players)
        {
            if (ReferenceEquals(other, player) || ReferenceEquals(other, firstOther)) continue;

            PlayerEnterPacket existingPlayerPacket = new()
            {
                NewPlayerID = other.PlayerId
            };

            player.Send(PacketSerializer.Serialize(existingPlayerPacket, true));
        }

        RoomMoneyPacket roomMoneyPacket = new()
        {
            Money = targetRoom.Money
        };

        player.Send(PacketSerializer.Serialize(roomMoneyPacket, true));

        targetRoom.SendLeaveRoomTriggerState(player);

        // 참가 시점 코스튬 동기화 (기존 플레이어 ↔ 새 참가자 양방향)
        targetRoom.SyncCostumes(player);
    }

    private static void JoinFail(Session session, bool isRoomNull = true)
    {
        JoinRoomPacket packet = new()
        {
            RoomId = isRoomNull ? "N" : "F"
        };

        session.Player.Send(PacketSerializer.Serialize(packet, true));
    }
}
