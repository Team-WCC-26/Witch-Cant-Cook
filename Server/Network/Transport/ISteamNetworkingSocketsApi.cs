namespace Server;

/// <summary>
/// Steam ESteamNetworkingConnectionState에 대응하는 순수 C# 연결 상태 열거형
/// </summary>
public enum SteamConnectionState
{
    None = 0,
    Connecting = 1,
    FindingRoute = 2,
    Connected = 3,
    ClosedByPeer = 4,
    ProblemDetectedLocally = 5,
}

/// <summary>
/// Steam k_nSteamNetworkingSend_* 비트 플래그에 대응하는 송신 플래그
/// </summary>
[Flags]
public enum SteamSendFlags
{
    Unreliable = 0,
    NoNagle = 1 << 0,
    NoDelay = 1 << 2,
    Reliable = 1 << 3,
    ReliableNoNagle = Reliable | NoNagle,
    UnreliableNoDelay = Unreliable | NoDelay | NoNagle,
}

/// <summary>
/// SteamNetConnectionStatusChangedCallback_t의 불변 스냅샷 이벤트.
/// Unity 메인 스레드(SteamAPI.RunCallbacks)에서 생성해 락 없이 큐에 전달한다.
/// </summary>
public readonly struct SteamConnectionStatusChangedEvent
{
    public readonly uint ConnectionHandle;
    public readonly uint ListenSocketHandle;
    public readonly ulong RemoteSteamId;
    public readonly SteamConnectionState State;
    public readonly SteamConnectionState OldState;
    public readonly int EndReason;
    public readonly string? EndDebug;

    public SteamConnectionStatusChangedEvent(
        uint connectionHandle,
        uint listenSocketHandle,
        ulong remoteSteamId,
        SteamConnectionState state,
        SteamConnectionState oldState,
        int endReason = 0,
        string? endDebug = null)
    {
        ConnectionHandle = connectionHandle;
        ListenSocketHandle = listenSocketHandle;
        RemoteSteamId = remoteSteamId;
        State = state;
        OldState = oldState;
        EndReason = endReason;
        EndDebug = endDebug;
    }
}

/// <summary>
/// ReceiveMessagesOnPollGroup으로 수신·복사된 단일 Steam SDR 메시지.
/// 어댑터는 네이티브 m_pData를 byte[]로 복사한 직후 반드시 static SteamNetworkingMessage_t.Release(IntPtr)를 호출해야 한다.
/// </summary>
public readonly struct SteamReceivedMessage
{
    public readonly uint ConnectionHandle;
    public readonly byte[] Payload;

    public SteamReceivedMessage(uint connectionHandle, byte[] payload)
    {
        ConnectionHandle = connectionHandle;
        Payload = payload;
    }
}

/// <summary>
/// Steamworks.NET의 ISteamNetworkingSockets 네이티브 호출을 감싸는 얇은 경계 인터페이스.
/// Server 어셈블리는 Steamworks.NET/UnityEngine을 직접 참조하지 않으며,
/// Unity 호스트 또는 테스트가 이 인터페이스 구현체를 주입한다.
/// </summary>
public interface ISteamNetworkingSocketsApi
{
    // Steamworks EResult.k_EResultOK
    const int ResultOk = 1;

    // Steamworks HSteamListenSocket.Invalid / HSteamNetPollGroup.Invalid / HSteamNetConnection.Invalid
    const uint InvalidHandle = 0;

    uint CreateListenSocketP2P(int localVirtualPort);

    uint CreatePollGroup();

    bool CloseListenSocket(uint listenSocket);

    bool DestroyPollGroup(uint pollGroup);

    bool AcceptConnection(uint connection);

    bool SetConnectionPollGroup(uint connection, uint pollGroup);

    bool CloseConnection(uint connection, int reason, string? debugMessage, bool enableLinger);

    // 반환값은 Steam EResult 정수 코드 (1 == k_EResultOK)
    int SendMessageToConnection(uint connection, ReadOnlySpan<byte> data, SteamSendFlags sendFlags);

    // 폴 그룹에서 최대 maxMessages개의 메시지를 수신해 buffer에 채우고 실제 수신 개수를 반환한다.
    // 구현체는 네이티브 메시지 포인터마다 반드시 static SteamNetworkingMessage_t.Release(IntPtr)를 호출해야 한다.
    int ReceiveMessagesOnPollGroup(uint pollGroup, SteamReceivedMessage[] buffer, int maxMessages);

    void FlushMessagesOnConnection(uint connection);
}
