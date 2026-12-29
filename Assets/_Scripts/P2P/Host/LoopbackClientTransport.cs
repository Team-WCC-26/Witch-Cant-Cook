using System;
using System.Threading;
using System.Threading.Tasks;
using Server;

namespace Wcc.P2P.Host
{
    /// <summary>
    /// 호스트 로컬 플레이어용 인프로세스 LoopbackTransportClient를 IClientTransport로 감싼 어댑터.
    /// </summary>
    internal sealed class LoopbackClientTransport : IClientTransport
    {
        public bool IsConnected => _client.IsConnected;
        public bool IsLocalLoopback => true;
        public int LastCloseReason => Volatile.Read(ref _lastCloseReason);

        public event Action<ReadOnlyMemory<byte>> OnMessageReceived;
        public event Action<int, string> OnDisconnected;

        private readonly LoopbackTransportClient _client;
        private int _lastCloseReason = ClientCloseReasons.Normal;
        private int _disposed;

        public LoopbackClientTransport(LoopbackTransportClient client)
        {
            _client = client ?? throw new ArgumentNullException(nameof(client));
            _client.OnMessageReceived += HandleMessageReceived;
            _client.OnDisconnected += HandleDisconnected;
        }

        public Task ConnectAsync(CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            _client.Connect();
            return Task.CompletedTask;
        }

        public void Poll()
        {
            _client.Poll();
        }

        public Task SendAsync(ReadOnlyMemory<byte> payload, CancellationToken ct = default)
        {
            if (ct.IsCancellationRequested)
            {
                return Task.FromCanceled(ct);
            }

            ValueTask task = _client.SendAsync(payload, TransportSendMode.ReliableNoNagle, ct);
            return task.IsCompletedSuccessfully ? Task.CompletedTask : task.AsTask();
        }

        public bool TrySendSync(ReadOnlyMemory<byte> payload, bool flush = false)
        {
            if (!IsConnected || payload.IsEmpty) return false;

            try
            {
                _client.SendAsync(payload, TransportSendMode.ReliableNoNagle).GetAwaiter().GetResult();
                return true;
            }
            catch (Exception)
            {
                return false;
            }
        }

        public void Close(int reason = ClientCloseReasons.Normal, string debug = null, bool linger = false)
        {
            Volatile.Write(ref _lastCloseReason, reason);
            _ = _client.CloseAsync(MapToServerReason(reason), debug);
        }

        public void SimulateDrop(bool abrupt)
        {
            _ = _client.CloseAsync(
                TransportCloseReason.PeerClosed,
                abrupt ? "Simulated abrupt loopback drop" : "Simulated graceful loopback close");
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;

            _client.OnMessageReceived -= HandleMessageReceived;
            _client.OnDisconnected -= HandleDisconnected;
            _client.Dispose();
        }

        private void HandleMessageReceived(ReadOnlyMemory<byte> payload)
        {
            OnMessageReceived?.Invoke(payload);
        }

        private void HandleDisconnected(TransportCloseReason reason)
        {
            int mapped = MapToClientReason(reason);
            Volatile.Write(ref _lastCloseReason, mapped);
            OnDisconnected?.Invoke(mapped, reason.ToString());
        }

        private static int MapToClientReason(TransportCloseReason reason)
        {
            switch (reason)
            {
                case TransportCloseReason.HostShutdown:
                    return ClientCloseReasons.HostShutdown;

                case TransportCloseReason.ServerFull:
                    return ClientCloseReasons.ServerFull;

                case TransportCloseReason.PeerClosed:
                    return ClientCloseReasons.RemoteClosed;

                case TransportCloseReason.LocalClosing:
                    return ClientCloseReasons.LocalClosing;

                case TransportCloseReason.Timeout:
                    return ClientCloseReasons.Timeout;

                case TransportCloseReason.ProtocolError:
                    return ClientCloseReasons.ProtocolError;

                default:
                    return ClientCloseReasons.Normal;
            }
        }

        private static TransportCloseReason MapToServerReason(int reason)
        {
            switch (reason)
            {
                case ClientCloseReasons.HostShutdown:
                    return TransportCloseReason.HostShutdown;

                case ClientCloseReasons.ServerFull:
                    return TransportCloseReason.ServerFull;

                case ClientCloseReasons.LocalClosing:
                    return TransportCloseReason.LocalClosing;

                case ClientCloseReasons.RemoteClosed:
                    return TransportCloseReason.PeerClosed;

                case ClientCloseReasons.Timeout:
                    return TransportCloseReason.Timeout;

                case ClientCloseReasons.ProtocolError:
                    return TransportCloseReason.ProtocolError;

                default:
                    return TransportCloseReason.Normal;
            }
        }
    }
}
