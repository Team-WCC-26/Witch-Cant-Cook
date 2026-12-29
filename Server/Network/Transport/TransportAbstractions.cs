namespace Server;

/// <summary>
/// 전송 계층 패킷 송신 모드
/// </summary>
public enum TransportSendMode
{
    Reliable = 0,
    ReliableNoNagle = 1,
    Unreliable = 2,
    UnreliableNoDelay = 3,
}

/// <summary>
/// 전송 계층 연결 종료 사유 (1000..1999는 Steam 앱 종료 사유 범위와 일치시킨다)
/// </summary>
public enum TransportCloseReason
{
    Normal = 0,
    PeerClosed = 1,
    LocalClosing = 2,
    Timeout = 3,
    ProtocolError = 4,
    HostShutdown = 1001,
    ServerFull = 1002,
}

/// <summary>
/// 단일 피어 연결 추상화 (Steam P2P 원격 연결 및 호스트 로컬 루프백 공용)
/// </summary>
public interface ITransportConnection
{
    string ConnectionId { get; }

    // 플랫폼 검증 식별자 (Steam SDR의 CSteamID.m_SteamID, 미사용/로컬 기본값은 0)
    ulong RemotePlatformId { get; }

    // 호스트 인프로세스 루프백 연결 여부
    bool IsLocalLoopback { get; }

    bool IsClosed { get; }

    ValueTask SendAsync(
        ReadOnlyMemory<byte> payload,
        TransportSendMode mode = TransportSendMode.ReliableNoNagle,
        CancellationToken cancellationToken = default);

    ValueTask CloseAsync(
        TransportCloseReason reason = TransportCloseReason.Normal,
        string? debugMessage = null);
}

/// <summary>
/// 서버 측 전송 계층 추상화 (전용 펌프 스레드에서 Poll을 주기적으로 호출한다)
/// </summary>
public interface ITransportServer : IDisposable
{
    event Action<ITransportConnection>? OnConnected;
    event Action<ITransportConnection, TransportCloseReason>? OnDisconnected;
    event Action<ITransportConnection, ReadOnlyMemory<byte>>? OnMessageReceived;

    void Start();

    void Poll();

    void Stop(TransportCloseReason closeReason = TransportCloseReason.HostShutdown, string? debugMessage = null);
}

/// <summary>
/// 클라이언트 측 전송 계층 추상화 (호스트 로컬 루프백 클라이언트 및 테스트 클라이언트 공용)
/// </summary>
public interface ITransportClient : IDisposable
{
    bool IsConnected { get; }
    bool IsLocalLoopback { get; }
    ulong LocalPlatformId { get; }

    event Action? OnConnected;
    event Action<TransportCloseReason>? OnDisconnected;
    event Action<ReadOnlyMemory<byte>>? OnMessageReceived;

    void Connect();

    void Poll();

    ValueTask SendAsync(
        ReadOnlyMemory<byte> payload,
        TransportSendMode mode = TransportSendMode.ReliableNoNagle,
        CancellationToken cancellationToken = default);

    ValueTask CloseAsync(
        TransportCloseReason reason = TransportCloseReason.Normal,
        string? debugMessage = null);
}
