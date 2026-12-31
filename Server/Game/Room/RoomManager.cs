// [DISCARDED] 데디케이티드 서버 다중 룸 관리자 레거시 — 단일 룸 P2P(ServerContext 직접 소유)로 통합

// using System.Security.Cryptography;
//
// namespace Server;
//
// /// <summary>
// /// 단일 룸 P2P 호스트 전용 룸 관리자.
// /// 호스트당 최대 1개의 활성 룸만 유지하며, 정원/문 인원은 P2PServerConfig에서 주입한다.
// /// </summary>
// public class RoomManager
// {
//     public Room? CurrentRoom => Volatile.Read(ref _currentRoom);
//     private Room? _currentRoom;
//
//     // [DISCARDED] 데디케이티드 서버 다중 룸 딕셔너리 관리 — 단일 룸 P2P 리슨 서버 전환으로 미사용
//     // public ConcurrentDictionary<string, Room> Rooms => _rooms;
//     // private readonly ConcurrentDictionary<string, Room> _rooms = new();
//     // private readonly ShardManager _shardManager;
//
//     private readonly Shard _gameLoop;
//     private readonly P2PServerConfig _config;
//     private readonly SessionRegistry? _sessionRegistry;
//
//     private readonly object _lock = new();
//
//     private const string IdChars = "ABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789";
//     private const int IdLength = 6;
//
//     public RoomManager(Shard gameLoop, P2PServerConfig config, SessionRegistry? sessionRegistry = null)
//     {
//         _gameLoop = gameLoop ?? throw new ArgumentNullException(nameof(gameLoop));
//         _config = config ?? throw new ArgumentNullException(nameof(config));
//         _sessionRegistry = sessionRegistry;
//     }
//
//     /// <summary>
//     /// 호스트의 단일 룸을 생성한다. 이미 활성 룸이 존재하면 두 번째 룸을 만들지 않고 false와 기존 룸을 반환한다.
//     /// </summary>
//     public bool TryCreateRoom(
//         string roomName,
//         string roomPassword,
//         out Room room,
//         int? maxPlayers = null,
//         int? doorRequiredPlayers = null,
//         bool? isPublic = null,
//         string? roomId = null)
//     {
//         Room created;
//
//         lock (_lock)
//         {
//             Room? existing = _currentRoom;
//
//             if (existing != null && !existing.IsDestroyed)
//             {
//                 room = existing;
//                 return false;
//             }
//
//             string? preferredId = !string.IsNullOrWhiteSpace(roomId) ? roomId.Trim() : _config.RoomId;
//             string id = !string.IsNullOrWhiteSpace(preferredId) ? preferredId.Trim() : CreateRandomRoomId();
//             int resolvedMaxPlayers = Math.Clamp(
//                 maxPlayers ?? _config.MaxPlayers,
//                 P2PServerConfig.MinSupportedPlayers,
//                 P2PServerConfig.MaxSupportedPlayers);
//             int resolvedDoorRequired = Math.Clamp(
//                 doorRequiredPlayers
//                 ?? (maxPlayers.HasValue
//                     ? (_config.DoorRequiredPlayers ?? resolvedMaxPlayers)
//                     : _config.ResolveDoorRequiredPlayers()),
//                 1,
//                 resolvedMaxPlayers);
//             bool resolvedIsPublic = isPublic ?? _config.IsPublic;
//
//             created = new(id, roomName, roomPassword, resolvedMaxPlayers, resolvedDoorRequired, resolvedIsPublic);
//             created.Init();
//
//             Volatile.Write(ref _currentRoom, created);
//         }
//
//         _gameLoop.RegisterRoom(created);
//
//         room = created;
//         return true;
//     }
//
//     /// <summary>
//     /// 호스트의 단일 룸이 이미 있으면 그대로 반환하고, 없으면 생성해 반환한다.
//     /// </summary>
//     public Room EnsureHostRoom(
//         string roomName,
//         string roomPassword,
//         int? maxPlayers = null,
//         int? doorRequiredPlayers = null,
//         bool? isPublic = null,
//         string? roomId = null)
//     {
//         TryCreateRoom(roomName, roomPassword, out Room room, maxPlayers, doorRequiredPlayers, isPublic, roomId);
//
//         return room;
//     }
//
//     // [DISCARDED] 데디케이티드 서버 다중 룸 생성 — 단일 룸 P2P 전환으로 TryCreateRoom/EnsureHostRoom으로 대체
//     // public Room CreateRoom(string roomName, string roomPassword)
//     // {
//     //     Room room;
//     //
//     //     lock (_lock)
//     //     {
//     //         string id = CreateUniqueRoomId();
//     //         room = new(id, roomName, roomPassword);
//     //         _rooms.TryAdd(id, room);
//     //     }
//     //
//     //     try
//     //     {
//     //         room.Init();
//     //     }
//     //     catch
//     //     {
//     //         _rooms.TryRemove(room.Id, out _);
//     //         throw;
//     //     }
//     //
//     //     _shardManager.RegisterRoom(room);
//     //
//     //     return room;
//     // }
//
//     /// <summary>
//     /// roomId가 비어 있으면 호스트의 현재 활성 룸을 반환하고(직접 P2P 참가 지원),
//     /// 지정되어 있으면 공개 여부와 무관하게 현재 활성 룸의 ID와 대소문자 무시 일치할 때 반환한다.
//     /// </summary>
//     public Room? GetRoom(string? roomId = null)
//     {
//         Room? room = Volatile.Read(ref _currentRoom);
//
//         if (room == null || room.IsDestroyed) return null;
//
//         if (string.IsNullOrWhiteSpace(roomId)) return room;
//
//         return string.Equals(room.Id, roomId.Trim(), StringComparison.OrdinalIgnoreCase) ? room : null;
//     }
//
//     /// <summary>
//     /// 공개방 목록 조회용: 참가 가능하면서 IsPublic == true인 룸만 반환한다.
//     /// </summary>
//     public List<Room> GetEnableRooms()
//     {
//         List<Room> rooms = new();
//         Room? room = Volatile.Read(ref _currentRoom);
//
//         if (room != null && room.IsEnable() && room.IsPublic)
//         {
//             rooms.Add(room);
//         }
//
//         return rooms;
//     }
//
//     public void RemoveRoom(string roomId)
//     {
//         Room? room = null;
//
//         lock (_lock)
//         {
//             if (_currentRoom != null && _currentRoom.Id == roomId)
//             {
//                 room = _currentRoom;
//                 Volatile.Write(ref _currentRoom, null);
//             }
//         }
//
//         if (room == null) return;
//
//         // 소멸된 룸에 묶인 Detached 세션 레코드의 토큰을 무효화한다 (정적 ServerContext.Instance 역참조 회피)
//         _sessionRegistry?.InvalidateRoomRecords(roomId);
//
//         // 소멸 플래그를 Stop() 전에 설정 (이후 실행되는 게임 루프 등록 job이 소멸된 룸을 등록하지 않도록)
//         room.MarkDestroyed();
//         room.Stop();
//         room.GetShard()?.UnregisterRoom(roomId);
//     }
//
//     // 참가 롤백 전용 회수: 파괴되지 않았고 플레이어가 없는 방만 제거한다.
//     // 플레이어가 남아 있으면 파괴를 보류한다 (이후 그 플레이어의 Leave → 인원 0 → RemoveRoom 경로로 회수된다)
//     // 게임 루프 작업 안에서 호출해야 한다 (인원/파괴 여부는 단일 게임 루프 기준으로 판정한다)
//     public void RemoveRoomIfEmpty(string roomId)
//     {
//         Room? room = Volatile.Read(ref _currentRoom);
//
//         if (room == null || room.Id != roomId) return;
//         if (room.IsDestroyed || room.PlayerCnt != 0) return;
//
//         RemoveRoom(roomId);
//     }
//
//     // 서버 종료/재시작 시 활성 호스트 룸을 직접 정리한다 (게임 루프 정지 후 호출되므로 UnregisterRoom/정적 Instance 참조 없이 정리)
//     public void ClearAllRooms()
//     {
//         Room? room;
//
//         lock (_lock)
//         {
//             room = _currentRoom;
//             Volatile.Write(ref _currentRoom, null);
//         }
//
//         if (room == null) return;
//
//         room.MarkDestroyed();
//         room.Stop();
//     }
//
//     // [DISCARDED] 데디케이티드 서버 다중 룸 ID 중복 회피 루프 — 단일 룸 전환으로 미사용
//     // private string CreateUniqueRoomId()
//     // {
//     //     string newId;
//     //     int attempts = 0;
//     //
//     //     do
//     //     {
//     //         newId = CreateRandomRoomId();
//     //
//     //         if (++attempts > 1000) throw new Exception("Id 생성 실패 -> 서버 분리 필요");
//     //     } while (_rooms.ContainsKey(newId));
//     //
//     //     return newId;
//     // }
//
//     // netstandard2.1/net9.0 공용 암호학적 난수 문자열 생성
//     private static string CreateRandomRoomId()
//     {
//         Span<byte> randomBytes = stackalloc byte[IdLength];
//         Span<char> chars = stackalloc char[IdLength];
//
//         RandomNumberGenerator.Fill(randomBytes);
//
//         for (int i = 0; i < IdLength; i++)
//         {
//             chars[i] = IdChars[randomBytes[i] % IdChars.Length];
//         }
//
//         return new string(chars);
//     }
// }
