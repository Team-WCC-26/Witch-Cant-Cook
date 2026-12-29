namespace Server;

/// <summary>
/// 복수의 전송 서버(예: 호스트 로컬 Loopback + 원격 Steam P2P)를 단일 ITransportServer로 다중화한다.
/// </summary>
public sealed class CompositeTransportServer : ITransportServer
{
    public event Action<ITransportConnection>? OnConnected;
    public event Action<ITransportConnection, TransportCloseReason>? OnDisconnected;
    public event Action<ITransportConnection, ReadOnlyMemory<byte>>? OnMessageReceived;

    private readonly ITransportServer[] _transports;
    private int _started;
    private int _disposed;

    public CompositeTransportServer(params ITransportServer[] transports)
    {
        if (transports == null || transports.Length == 0)
        {
            throw new ArgumentException("최소 하나 이상의 ITransportServer가 필요합니다.", nameof(transports));
        }

        _transports = new ITransportServer[transports.Length];

        for (int i = 0; i < transports.Length; i++)
        {
            ITransportServer child = transports[i] ?? throw new ArgumentNullException(nameof(transports));

            _transports[i] = child;
            child.OnConnected += HandleChildConnected;
            child.OnDisconnected += HandleChildDisconnected;
            child.OnMessageReceived += HandleChildMessageReceived;
        }
    }

    public void Start()
    {
        if (Interlocked.Exchange(ref _started, 1) != 0) return;

        int startedCount = 0;

        try
        {
            for (int i = 0; i < _transports.Length; i++)
            {
                _transports[i].Start();
                startedCount++;
            }
        }
        catch
        {
            // 일부 전송 시작 실패 시 이미 시작된 하위 전송을 정리한다
            for (int i = startedCount - 1; i >= 0; i--)
            {
                try
                {
                    _transports[i].Stop(TransportCloseReason.HostShutdown, "Startup rollback");
                }
                catch (Exception ex)
                {
                    ServerLog.Guarded("[CompositeTransportServer] rollback stop error:", ex);
                }
            }

            Interlocked.Exchange(ref _started, 0);
            throw;
        }
    }

    public void Poll()
    {
        if (Volatile.Read(ref _started) == 0) return;

        for (int i = 0; i < _transports.Length; i++)
        {
            _transports[i].Poll();
        }
    }

    public void Stop(TransportCloseReason closeReason = TransportCloseReason.HostShutdown, string? debugMessage = null)
    {
        if (Interlocked.Exchange(ref _started, 0) == 0) return;

        for (int i = 0; i < _transports.Length; i++)
        {
            try
            {
                _transports[i].Stop(closeReason, debugMessage);
            }
            catch (Exception ex)
            {
                ServerLog.Guarded("[CompositeTransportServer] child stop error:", ex);
            }
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;

        Stop(TransportCloseReason.HostShutdown, "Composite transport disposed");

        for (int i = 0; i < _transports.Length; i++)
        {
            ITransportServer child = _transports[i];
            child.OnConnected -= HandleChildConnected;
            child.OnDisconnected -= HandleChildDisconnected;
            child.OnMessageReceived -= HandleChildMessageReceived;

            try
            {
                child.Dispose();
            }
            catch (Exception ex)
            {
                ServerLog.Guarded("[CompositeTransportServer] child dispose error:", ex);
            }
        }
    }

    private void HandleChildConnected(ITransportConnection connection)
    {
        OnConnected?.Invoke(connection);
    }

    private void HandleChildDisconnected(ITransportConnection connection, TransportCloseReason reason)
    {
        OnDisconnected?.Invoke(connection, reason);
    }

    private void HandleChildMessageReceived(ITransportConnection connection, ReadOnlyMemory<byte> payload)
    {
        OnMessageReceived?.Invoke(connection, payload);
    }
}
