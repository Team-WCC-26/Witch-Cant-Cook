using System;
using System.Collections.Generic;
using System.Threading;
using Cysharp.Threading.Tasks;
using Protocol;
using UnityEngine;
using Wcc.P2P;

namespace Server
{
    /// <summary>
    /// 연결 재활용 기반 클래스. ServerManager가 하나를 소유한다.
    /// <para/> P2P 규칙:
    /// - 호스트 로컬 루프백(IsLocalLoopback)에서는 워치독/keepalive/원격 재접속을 수행하지 않는다.
    /// - HostShutdown(1001), ServerFull(1002), 재접속 핸드셰이크 거절(1001/1002), 또는 Steam 로비의 원래 호스트 퇴장 감지 시
    ///   재접속을 즉시 중단하고 타이틀 복귀(또는 세션 정리)로 전환한다.
    /// - 워치독/keepalive 백그라운드 루프는 _lifecycleCts로 관리해 앱 종료/비-도메인리로드 재시작 시 누수를 방지한다.
    /// </summary>
    public class SessionReconnector
    {
        // === 상수 (서버 값과의 관계) ===
        private const int HelloTicketWaitMs = 3000;
        private const int IdleCheckIntervalMs = 1000;
        private const int IdleTimeoutMs = 15000;
        private const int KeepAliveIntervalMs = 5000;
        private const int ResultWaitMs = 10000;
        private const int AttemptIntervalMs = 5000;
        private const int ReconnectDeadlineMs = 90000;
        private const int AttemptWaitPollMs = 50;
        private const int EchoedHeartbeatHistoryCap = 32;
        private const int SnapshotApplyWaitMs = 20000;

        private enum ReconnectAttemptOutcome
        {
            Accepted,
            Rejected,
            RetryableRejected,
            Timeout,
            Aborted,
            TerminalHostClosed,
        }

        // === 세션 티켓 상태 ===
        private string _reconnectToken;
        private string _stablePlayerId;
        private long _tokenExpiresAtMs;

        private int _sessionSeq;
        private int _recoveringFlag;
        private volatile PacketReceiver _watchedReceiver;
        private volatile ReconnectResultPacket _pendingReconnectResult;
        private int _reconnectRequestId;

        private readonly ReconnectSnapshotApplier _snapshotApplier = new();
        private ReconnectResultPacket _acceptedReconnectResult;
        private readonly HashSet<long> _echoedHeartbeatTimestamps = new();

        private CancellationTokenSource _lifecycleCts;
        private CancellationTokenSource _recoveryCts;
        private int _terminalExitFlag;

        public static SessionReconnector Current { get; private set; }

        public bool HasTicket => _reconnectToken != null;
        public string ReconnectToken => _reconnectToken;
        public string StablePlayerId => _stablePlayerId;
        public long TokenExpiresAtMs => _tokenExpiresAtMs;
        public bool IsRecovering => Volatile.Read(ref _recoveringFlag) != 0;

        public volatile bool KeepAlivePaused = false;

        public void Initialize()
        {
            Current = this;

            CancelLifecycleLoops();

            if (!ServerManager.Instance.UseReconnectSequence) return;

            ServerManager.Instance.RegisterHandler(PacketId.S_SessionTicket, HandleSessionTicket);
            ServerManager.Instance.RegisterHandler(PacketId.S_ReconnectResult, HandleReconnectResult);
            ServerManager.Instance.RegisterHandler(PacketId.S_Heartbeat, HandleHeartbeat);
            ServerManager.Instance.RegisterHandler(PacketId.S_ReconnectSnapshot, HandleReconnectSnapshot);

            _lifecycleCts = new CancellationTokenSource();
            CancellationToken lifecycleToken = _lifecycleCts.Token;

            _ = RunIdleWatchdogAsync(lifecycleToken);
            _ = RunKeepAliveLoopAsync(lifecycleToken);
        }

        /// <summary>
        /// 앱 종료 또는 매니저 정리 시 워치독/keepalive 및 진행 중 재접속 루프를 모두 취소한다.
        /// </summary>
        public void Shutdown()
        {
            CancelLifecycleLoops();
            ResetSessionState();
        }

        public void BeginSession(PacketReceiver receiver)
        {
            CancelRecoveryLoop();

            _watchedReceiver = receiver;
            _echoedHeartbeatTimestamps.Clear();
            Interlocked.Exchange(ref _terminalExitFlag, 0);

            if (ServerManager.Instance != null &&
                ServerManager.Instance.UseReconnectSequence &&
                !ServerManager.Instance.IsLocalLoopback)
            {
                CancellationToken token = _lifecycleCts != null ? _lifecycleCts.Token : CancellationToken.None;
                _ = RunTicketWaitTimerAsync(++_sessionSeq, token);
            }

            Interlocked.Exchange(ref _recoveringFlag, 0);
        }

        /// <summary>
        /// 의도적 종료(StopSessionAndHost) 시 재접속 루프/티켓/감시 상태를 완전히 초기화한다.
        /// </summary>
        public void ResetSessionState()
        {
            CancelRecoveryLoop();

            _watchedReceiver = null;
            _pendingReconnectResult = null;
            _acceptedReconnectResult = null;
            _reconnectToken = null;
            _stablePlayerId = null;
            _tokenExpiresAtMs = 0;
            _echoedHeartbeatTimestamps.Clear();
            Interlocked.Increment(ref _sessionSeq);
            Interlocked.Exchange(ref _recoveringFlag, 0);
            Interlocked.Exchange(ref _terminalExitFlag, 0);
        }

        /// <summary>
        /// Steam 로비에서 원래 호스트(host_steam_id)가 퇴장했을 때 호출된다.
        /// 진행 중인 재접속 루프를 즉시 취소하고 타이틀 복귀를 트리거한다.
        /// </summary>
        public void NotifyHostLeftLobby(string reason)
        {
            ServerManager manager = ServerManager.Instance;
            if (manager == null || manager.IsHosting || manager.IsLocalLoopback) return;

            CancelRecoveryLoop();
            TriggerTerminalReturn(ClientCloseReasons.HostShutdown, reason ?? "호스트가 퇴장했습니다.");
        }

        /// <summary>
        /// 끊김 진입점 (PacketReceiver.NotifyTransportClosed 및 워치독 공용).
        /// </summary>
        public void NotifyConnectionLost(
            PacketReceiver source,
            int closeReason = ClientCloseReasons.RemoteClosed,
            string debug = null)
        {
            ServerManager manager = ServerManager.Instance;
            if (manager == null) return;

            // 호스트 로컬 루프백은 원격 재접속 대상이 아니다
            if (manager.IsLocalLoopback) return;

            // HostShutdown(1001) 또는 ServerFull(1002)는 재접속 불가 종료 사유 -> 즉시 복귀
            if (ClientCloseReasons.IsTerminalHostReason(closeReason))
            {
                CancelRecoveryLoop();
                TriggerTerminalReturn(closeReason, debug);
                return;
            }

            if (!manager.UseReconnectSequence) return;
            if (!ReferenceEquals(_watchedReceiver, source)) return;
            if (Interlocked.CompareExchange(ref _recoveringFlag, 1, 0) != 0) return;

            CancellationTokenSource recoveryCts = ReplaceRecoveryCts();
            manager.PushJob(() => _ = RunRecoveryFlowAsync(recoveryCts.Token));
        }

        public void DebugTriggerConnectionLost()
        {
            NotifyConnectionLost(ServerManager.Instance.CurrentReceiver, ClientCloseReasons.RemoteClosed, "DebugTrigger");
        }

        private async UniTask RunRecoveryFlowAsync(CancellationToken ct)
        {
            try
            {
                long deadlineMs = TimeUtil.NowMs() + ReconnectDeadlineMs;

                if (_reconnectToken != null)
                {
                    while (TimeUtil.NowMs() < deadlineMs && !ct.IsCancellationRequested)
                    {
                        ReconnectAttemptOutcome outcome = await TryReconnectAttemptAsync(ct);

                        if (outcome == ReconnectAttemptOutcome.Aborted || ct.IsCancellationRequested)
                        {
                            return;
                        }

                        if (outcome == ReconnectAttemptOutcome.TerminalHostClosed)
                        {
                            int terminalReason = ServerManager.Instance != null
                                ? ServerManager.Instance.LastReconnectCloseReason
                                : ClientCloseReasons.HostShutdown;
                            Debug.LogWarning($"[Session] 재접속 중 호스트 종료/만원 감지 (reason={terminalReason}) - 재접속 즉시 중단");
                            TriggerTerminalReturn(terminalReason, "호스트가 종료되었거나 방이 가득 찼습니다.");
                            return;
                        }

                        if (outcome == ReconnectAttemptOutcome.Accepted)
                        {
                            _snapshotApplier.OnReconnectAccepted(_acceptedReconnectResult);

                            long waitStartMs = TimeUtil.NowMs();

                            while (!_snapshotApplier.IsFinished &&
                                   TimeUtil.NowMs() - waitStartMs < SnapshotApplyWaitMs &&
                                   !ct.IsCancellationRequested)
                            {
                                await UniTask.Delay(AttemptWaitPollMs, DelayType.UnscaledDeltaTime, cancellationToken: ct);
                            }

                            if (ct.IsCancellationRequested) return;

                            if (_snapshotApplier.Applied)
                            {
                                PacketReceiver receiver = ServerManager.Instance.CurrentReceiver;

                                if (receiver == null)
                                {
                                    Debug.LogWarning("[Session] 재접속 수신 인스턴스 없음 - 소켓을 닫고 재시도");
                                    ServerManager.Instance.TeardownConnection();
                                    await UniTask.Delay(AttemptIntervalMs, DelayType.UnscaledDeltaTime, cancellationToken: ct);
                                    continue;
                                }

                                BeginSession(receiver);
                                Debug.Log("[Session] 재접속 스냅샷 적용 완료 - Live 복귀");
                                return;
                            }

                            Debug.LogWarning("[Session] 재접속 스냅샷 조립/적용 실패 - 연결 정리 후 재시도");
                            ServerManager.Instance.TeardownConnection();
                            await UniTask.Delay(AttemptIntervalMs, DelayType.UnscaledDeltaTime, cancellationToken: ct);
                            continue;
                        }

                        if (outcome == ReconnectAttemptOutcome.Rejected)
                        {
                            Debug.LogWarning("[Session] 재접속 영구 거절 - P2P 세션을 종료합니다.");
                            break;
                        }

                        if (outcome == ReconnectAttemptOutcome.RetryableRejected)
                        {
                            ServerManager.Instance.TeardownConnection();
                            await UniTask.Delay(AttemptIntervalMs, DelayType.UnscaledDeltaTime, cancellationToken: ct);
                            continue;
                        }

                        await UniTask.Delay(AttemptIntervalMs, DelayType.UnscaledDeltaTime, cancellationToken: ct);
                    }
                }

                if (ct.IsCancellationRequested) return;

                // P2P 환경에서는 호스트가 사라졌을 수 있으므로 무한 신규 접속 루프를 돌지 않고 종료/타이틀 복귀한다
                TriggerTerminalReturn(ClientCloseReasons.Timeout, "재접속 기한 만료 또는 세션 거절");
            }
            catch (OperationCanceledException)
            {
                // 의도적 종료 또는 HostShutdown으로 취소됨
            }
            catch (Exception ex)
            {
                Debug.LogError($"[Session] 회복 흐름 예외 - {ex.GetType().Name}: {ex.Message}");
                Interlocked.Exchange(ref _recoveringFlag, 0);
            }
        }

        private async UniTask<ReconnectAttemptOutcome> TryReconnectAttemptAsync(CancellationToken ct)
        {
            _pendingReconnectResult = null;
            _acceptedReconnectResult = null;
            _snapshotApplier.Reset();

            try
            {
                bool reconnected = await ServerManager.Instance.ReconnectTransportAsync(ct);

                if (ct.IsCancellationRequested) return ReconnectAttemptOutcome.Aborted;

                if (!reconnected)
                {
                    // 핸드셰이크 단계에서 호스트 종료(1001) 또는 만원(1002)으로 거절되었으면 90초 대기 없이 즉시 중단한다
                    if (ClientCloseReasons.IsTerminalHostReason(ServerManager.Instance.LastReconnectCloseReason))
                    {
                        return ReconnectAttemptOutcome.TerminalHostClosed;
                    }

                    return ReconnectAttemptOutcome.Timeout;
                }

                ReconnectRequestPacket requestPacket = new()
                {
                    ReconnectToken = _reconnectToken,
                    RequestId = Interlocked.Increment(ref _reconnectRequestId),
                };
                await ServerManager.Instance.SendData(PacketSerializer.Serialize(requestPacket));

                long waitedMs = 0;

                while (waitedMs < ResultWaitMs)
                {
                    if (ct.IsCancellationRequested) return ReconnectAttemptOutcome.Aborted;

                    await UniTask.Delay(AttemptWaitPollMs, DelayType.UnscaledDeltaTime, cancellationToken: ct);
                    waitedMs += AttemptWaitPollMs;

                    ReconnectResultPacket result = _pendingReconnectResult;
                    if (result == null) continue;

                    if (result.Accepted)
                    {
                        _acceptedReconnectResult = result;
                        return ReconnectAttemptOutcome.Accepted;
                    }

                    if (result.FailureReason is ReconnectFailureReason.SessionActive or ReconnectFailureReason.ServerBusy)
                    {
                        Debug.LogWarning($"[Session] 재접속 일시 거절 - 사유 {result.FailureReason}, 간격 후 재시도");
                        return ReconnectAttemptOutcome.RetryableRejected;
                    }

                    Debug.LogWarning($"[Session] 재접속 거절 - 사유 {result.FailureReason}");
                    return ReconnectAttemptOutcome.Rejected;
                }

                Debug.LogWarning($"[Session] 재접속 응답 없음 ({ResultWaitMs}ms 타임아웃) - 간격 후 재시도");
                return ReconnectAttemptOutcome.Timeout;
            }
            catch (OperationCanceledException)
            {
                return ReconnectAttemptOutcome.Aborted;
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"[Session] 재접속 시도 실패 - {ex.GetType().Name}: {ex.Message}");
                return ReconnectAttemptOutcome.Timeout;
            }
        }

        private void TriggerTerminalReturn(int closeReason, string debug)
        {
            if (Interlocked.Exchange(ref _terminalExitFlag, 1) != 0) return;

            ServerManager manager = ServerManager.Instance;
            if (manager == null) return;

            manager.PushJob(() => _ = HandleTerminalReturnAsync(closeReason, debug));
        }

        private async UniTask HandleTerminalReturnAsync(int closeReason, string debug)
        {
            ServerManager manager = ServerManager.Instance;
            if (manager == null) return;

            bool wasInRoom = manager.IsEnterRoom;

            Debug.LogWarning($"[Session] P2P 연결 종료 (reason={closeReason}, inRoom={wasInRoom}): {debug}");

            if (wasInRoom)
            {
                try
                {
                    await RoomTitleReturn.RunAsync(serverAlreadyRemovedPlayer: true);
                }
                catch (Exception ex)
                {
                    Debug.LogWarning($"[Session] 타이틀 복귀 중 예외: {ex.Message}");
                    manager.StopSessionAndHost();
                }
            }
            else
            {
                manager.StopSessionAndHost();
            }
        }

        private CancellationTokenSource ReplaceRecoveryCts()
        {
            CancelRecoveryLoop();
            _recoveryCts = _lifecycleCts != null
                ? CancellationTokenSource.CreateLinkedTokenSource(_lifecycleCts.Token)
                : new CancellationTokenSource();
            return _recoveryCts;
        }

        private void CancelRecoveryLoop()
        {
            CancellationTokenSource cts = Interlocked.Exchange(ref _recoveryCts, null);
            if (cts == null) return;

            try
            {
                cts.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // 이미 Dispose됨
            }

            cts.Dispose();
        }

        private void CancelLifecycleLoops()
        {
            CancellationTokenSource cts = Interlocked.Exchange(ref _lifecycleCts, null);
            if (cts == null) return;

            try
            {
                cts.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // 이미 Dispose됨
            }

            cts.Dispose();
        }

        // === 감시 (워치독 / keepalive / 티켓 대기) ===

        private async UniTask RunIdleWatchdogAsync(CancellationToken ct)
        {
            try
            {
                while (!ct.IsCancellationRequested)
                {
                    await UniTask.Delay(IdleCheckIntervalMs, DelayType.UnscaledDeltaTime, cancellationToken: ct);

                    ServerManager manager = ServerManager.Instance;
                    if (manager == null || manager.IsLocalLoopback || !manager.IsConnected) continue;
                    if (Volatile.Read(ref _recoveringFlag) != 0) continue;

                    PacketReceiver receiver = _watchedReceiver;
                    if (receiver == null) continue;

                    long idleMs = TimeUtil.NowMs() - receiver.LastReceiveTickMs;

                    if (idleMs > IdleTimeoutMs)
                    {
                        Debug.LogWarning($"[Session] 서버 데이터 없음 {idleMs}ms - 끊김 판정 (수신 정지 워치독)");
                        NotifyConnectionLost(receiver, ClientCloseReasons.Timeout, "Idle watchdog timeout");
                    }
                }
            }
            catch (OperationCanceledException)
            {
                // Shutdown에 의한 정상 종료
            }
        }

        private async UniTask RunKeepAliveLoopAsync(CancellationToken ct)
        {
            try
            {
                while (!ct.IsCancellationRequested)
                {
                    await UniTask.Delay(KeepAliveIntervalMs, DelayType.UnscaledDeltaTime, cancellationToken: ct);

                    ServerManager manager = ServerManager.Instance;
                    if (manager == null || manager.IsLocalLoopback || !manager.IsConnected) continue;
                    if (Volatile.Read(ref _recoveringFlag) != 0) continue;

                    PacketReceiver receiver = _watchedReceiver;
                    if (receiver == null) continue;

                    if (KeepAlivePaused) continue;

                    PingPongPacket pingPacket = new()
                    {
                        TimeMs = TimeUtil.NowMs(),
                    };

                    _ = manager.SendData(PacketSerializer.Serialize(pingPacket));
                }
            }
            catch (OperationCanceledException)
            {
                // Shutdown에 의한 정상 종료
            }
        }

        private async UniTask RunTicketWaitTimerAsync(int sessionSeq, CancellationToken ct)
        {
            try
            {
                await UniTask.Delay(HelloTicketWaitMs, DelayType.UnscaledDeltaTime, cancellationToken: ct);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            if (_sessionSeq != sessionSeq) return;

            if (_reconnectToken == null)
            {
                Debug.LogWarning("[Session] 티켓 미수신 - 서버 재접속 스위치가 꺼져 있을 수 있음, 레거시 모드");
            }
        }

        // === 시스템 패킷 핸들러 (JobWorker 큐에서 실행) ===

        private void HandleSessionTicket(ReadOnlyMemory<byte> data)
        {
            SessionTicketPacket packet = PacketSerializer.Deserialize<SessionTicketPacket>(data);

            _reconnectToken = packet.ReconnectToken;
            _stablePlayerId = packet.StablePlayerId;
            _tokenExpiresAtMs = packet.TokenExpiresAtMs;

            Debug.Log($"[Session] 티켓 저장 - stableId={_stablePlayerId}, 만료(UTC ms)={_tokenExpiresAtMs}");
        }

        private void HandleReconnectResult(ReadOnlyMemory<byte> data)
        {
            _pendingReconnectResult = PacketSerializer.Deserialize<ReconnectResultPacket>(data);
        }

        private void HandleHeartbeat(ReadOnlyMemory<byte> data)
        {
            HeartbeatPacket packet = PacketSerializer.Deserialize<HeartbeatPacket>(data);

            if (KeepAlivePaused) return;
            if (_echoedHeartbeatTimestamps.Contains(packet.TimestampMs)) return;

            if (_echoedHeartbeatTimestamps.Count >= EchoedHeartbeatHistoryCap)
            {
                _echoedHeartbeatTimestamps.Clear();
            }

            _echoedHeartbeatTimestamps.Add(packet.TimestampMs);

            HeartbeatPacket echoPacket = new()
            {
                TimestampMs = packet.TimestampMs,
            };

            _ = ServerManager.Instance.SendData(PacketSerializer.Serialize(echoPacket));
        }

        private void HandleReconnectSnapshot(ReadOnlyMemory<byte> data)
        {
            ReconnectSnapshotPacket packet = PacketSerializer.Deserialize<ReconnectSnapshotPacket>(data);
            _snapshotApplier.AddChunk(packet);
        }
    }
}
