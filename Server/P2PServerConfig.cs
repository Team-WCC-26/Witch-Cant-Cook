using Newtonsoft.Json;

namespace Server;

/// <summary>
/// 단일 룸 P2P 리슨 서버 설정.
/// JSON 파일 로드/저장을 지원하며, 최대 플레이어 수(기본 2인, 1~8인 확장)로부터
/// 원격 피어 상한(MaxRemotePeers)과 문 상호작용 필요 인원(DoorRequiredPlayers)을 일관되게 파생한다.
/// </summary>
public sealed class P2PServerConfig
{
    public const int DefaultMaxPlayers = 2;
    public const int MinSupportedPlayers = 1;
    public const int MaxSupportedPlayers = 8;

    public const int DefaultTickIntervalMs = 50;
    public const int MinTickIntervalMs = 10;
    public const int MaxTickIntervalMs = 1000;

    public const int DefaultPollIntervalMs = 5;
    public const int MinPollIntervalMs = 1;
    public const int MaxPollIntervalMs = 100;

    public const string DefaultRoomName = "Host Room";

    // 최대 플레이어 수 (호스트 포함, 기본 2인, 1..8인 지원)
    [JsonProperty("maxPlayers")]
    public int MaxPlayers { get; set; } = DefaultMaxPlayers;

    // 문(로비/주방) 개방에 필요한 동시 상호작용 인원 (null이면 MaxPlayers와 동일)
    [JsonProperty("doorRequiredPlayers")]
    public int? DoorRequiredPlayers { get; set; }

    // 외부 지정 룸 ID (SteamP2P에서는 Steam LobbyId 문자열을 그대로 주입해 단일 ID로 통일, 비어 있으면 랜덤 생성)
    [JsonProperty("roomId")]
    public string? RoomId { get; set; }

    // 자동 생성 호스트 룸 이름
    [JsonProperty("roomName")]
    public string RoomName { get; set; } = DefaultRoomName;

    // 자동 생성 호스트 룸 비밀번호 (빈 문자열이면 비밀번호 없음 — 공개 여부와 독립)
    [JsonProperty("roomPassword")]
    public string RoomPassword { get; set; } = string.Empty;

    // 룸 목록 공개 여부 (true: 공개방 목록 노출, false: 비공개방 — 목록 숨김, 코드/초대로만 입장)
    [JsonProperty("isPublic")]
    public bool IsPublic { get; set; } = true;

    // ServerHost 시작 시 호스트의 단일 룸을 즉시 자동 생성할지 여부
    [JsonProperty("autoCreateRoomOnStart")]
    public bool AutoCreateRoomOnStart { get; set; } = true;

    // Steam SDR P2P 리슨 가상 포트
    [JsonProperty("virtualPort")]
    public int VirtualPort { get; set; } = SteamP2PTransportServer.DefaultVirtualPort;

    // 단일 게임 루프 틱 주기 (ms, 10..1000)
    [JsonProperty("tickIntervalMs")]
    public int TickIntervalMs { get; set; } = DefaultTickIntervalMs;

    // 전송 펌프 스레드 Poll 주기 (ms, 1..100)
    [JsonProperty("pollIntervalMs")]
    public int PollIntervalMs { get; set; } = DefaultPollIntervalMs;

    // 수신 단일 패킷 본문 크기 상한 (바이트)
    [JsonProperty("maxPacketSize")]
    public int MaxPacketSize { get; set; } = PacketFrameParser.DefaultMaxPacketSize;

    // 호스트 로컬 플레이어용 인프로세스 루프백 전송 활성화 여부
    [JsonProperty("enableLoopback")]
    public bool EnableLoopback { get; set; } = true;

    // 호스트 로컬 루프백 클라이언트에 부여할 플랫폼 ID (선택, 기본값 0)
    [JsonProperty("hostPlatformId")]
    public ulong HostPlatformId { get; set; }

    // 로컬 JSON 데이터 디렉터리 (null이면 기본 HTTP 시트 로드를 사용)
    [JsonProperty("dataDirectory")]
    public string? DataDirectory { get; set; }

    // DB 초기화를 생략할지 여부 (단위/스모크 테스트 또는 사전 로드 완료 시)
    [JsonProperty("skipDataBaseInit")]
    public bool SkipDataBaseInit { get; set; }

    // 재시작 시 이미 로드된 DataBase 캐시를 재사용할지 여부
    [JsonProperty("preserveDataBaseOnRestart")]
    public bool PreserveDataBaseOnRestart { get; set; } = true;

    // 원격 피어 최대 연결 수: 호스트가 로컬 루프백으로 참여하면 (MaxPlayers - 1), 아니면 MaxPlayers
    [JsonIgnore]
    public int MaxRemotePeers => EnableLoopback ? Math.Max(0, MaxPlayers - 1) : MaxPlayers;

    /// <summary>
    /// 문 개방에 필요한 최종 인원 수를 계산한다 (1..MaxPlayers 범위로 클램프).
    /// </summary>
    public int ResolveDoorRequiredPlayers()
    {
        int clampedMax = Math.Clamp(MaxPlayers, MinSupportedPlayers, MaxSupportedPlayers);

        return Math.Clamp(DoorRequiredPlayers ?? clampedMax, 1, clampedMax);
    }

    /// <summary>
    /// 설정값 범위를 검증하고 문자열 기본값을 정규화한다. 유효하지 않으면 예외를 던진다.
    /// </summary>
    public void Validate()
    {
        if (MaxPlayers < MinSupportedPlayers || MaxPlayers > MaxSupportedPlayers)
        {
            throw new ArgumentOutOfRangeException(
                nameof(MaxPlayers),
                MaxPlayers,
                $"MaxPlayers는 {MinSupportedPlayers}..{MaxSupportedPlayers} 범위여야 합니다.");
        }

        if (DoorRequiredPlayers.HasValue && (DoorRequiredPlayers.Value < 1 || DoorRequiredPlayers.Value > MaxPlayers))
        {
            throw new ArgumentOutOfRangeException(
                nameof(DoorRequiredPlayers),
                DoorRequiredPlayers.Value,
                $"DoorRequiredPlayers는 1..{MaxPlayers} 범위여야 합니다.");
        }

        if (TickIntervalMs < MinTickIntervalMs || TickIntervalMs > MaxTickIntervalMs)
        {
            throw new ArgumentOutOfRangeException(
                nameof(TickIntervalMs),
                TickIntervalMs,
                $"TickIntervalMs는 {MinTickIntervalMs}..{MaxTickIntervalMs}ms 범위여야 합니다.");
        }

        if (PollIntervalMs < MinPollIntervalMs || PollIntervalMs > MaxPollIntervalMs)
        {
            throw new ArgumentOutOfRangeException(
                nameof(PollIntervalMs),
                PollIntervalMs,
                $"PollIntervalMs는 {MinPollIntervalMs}..{MaxPollIntervalMs}ms 범위여야 합니다.");
        }

        if (MaxPacketSize < PacketFrameParser.HeaderSize)
        {
            throw new ArgumentOutOfRangeException(
                nameof(MaxPacketSize),
                MaxPacketSize,
                $"MaxPacketSize는 {PacketFrameParser.HeaderSize}바이트 이상이어야 합니다.");
        }

        if (VirtualPort < 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(VirtualPort),
                VirtualPort,
                "VirtualPort는 0 이상이어야 합니다.");
        }

        RoomId = string.IsNullOrWhiteSpace(RoomId) ? null : RoomId.Trim();
        RoomName = string.IsNullOrWhiteSpace(RoomName) ? DefaultRoomName : RoomName;
        RoomPassword ??= string.Empty;
    }

    /// <summary>
    /// 실행 중 외부 변경에 영향받지 않도록 설정 사본을 생성한다.
    /// </summary>
    public P2PServerConfig Clone()
    {
        return new P2PServerConfig
        {
            MaxPlayers = MaxPlayers,
            DoorRequiredPlayers = DoorRequiredPlayers,
            RoomId = RoomId,
            RoomName = RoomName,
            RoomPassword = RoomPassword,
            IsPublic = IsPublic,
            AutoCreateRoomOnStart = AutoCreateRoomOnStart,
            VirtualPort = VirtualPort,
            TickIntervalMs = TickIntervalMs,
            PollIntervalMs = PollIntervalMs,
            MaxPacketSize = MaxPacketSize,
            EnableLoopback = EnableLoopback,
            HostPlatformId = HostPlatformId,
            DataDirectory = DataDirectory,
            SkipDataBaseInit = SkipDataBaseInit,
            PreserveDataBaseOnRestart = PreserveDataBaseOnRestart,
        };
    }

    /// <summary>
    /// JSON 파일에서 설정을 로드하고 검증한다.
    /// </summary>
    public static P2PServerConfig LoadFromFile(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            throw new ArgumentException("설정 파일 경로가 비어 있습니다.", nameof(path));
        }

        string json = File.ReadAllText(path);
        P2PServerConfig config = JsonConvert.DeserializeObject<P2PServerConfig>(json) ?? new P2PServerConfig();

        config.Validate();

        return config;
    }

    /// <summary>
    /// JSON 파일에서 설정을 안전하게 로드한다. 파일이 없거나 파싱/검증에 실패하면 기본 설정과 함께 false를 반환한다.
    /// </summary>
    public static bool TryLoadFromFile(string path, out P2PServerConfig config)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            config = new P2PServerConfig();
            return false;
        }

        try
        {
            config = LoadFromFile(path);
            return true;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[P2PServerConfig] 설정 로드 실패 ({path}): {ex.Message}");
            config = new P2PServerConfig();
            return false;
        }
    }

    /// <summary>
    /// 현재 설정을 검증한 뒤 들여쓰기된 JSON 파일로 저장한다.
    /// </summary>
    public void SaveToFile(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            throw new ArgumentException("설정 파일 경로가 비어 있습니다.", nameof(path));
        }

        Validate();

        string? directory = Path.GetDirectoryName(path);

        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        string json = JsonConvert.SerializeObject(this, Formatting.Indented);
        File.WriteAllText(path, json);
    }
}
