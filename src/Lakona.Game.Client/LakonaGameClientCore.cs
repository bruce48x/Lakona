using System;
using System.Threading;
using System.Threading.Tasks;
using Lakona.Game.Abstractions;
using Lakona.Game.Abstractions.Sessions;
using Lakona.Game.Client.ReliablePush;
using Lakona.Game.Client.Sessions;
using Lakona.Rpc.Client;
using Lakona.Rpc.Core;

namespace Lakona.Game.Client
{
    /// <summary>Owns Game session protocol state, reliable push, and heartbeat across connection generations.</summary>
    /// <remarks>Connection creation, recovery scheduling, and client disposal are coordinated by <see cref="LakonaGameClientLifecycle"/>.</remarks>
    public sealed class LakonaGameClientCore : IAsyncDisposable
    {
        private readonly RpcClientScheduler _scheduler;
        private readonly ClientSessionController _sessions;
        private readonly ReliablePushInbox _reliablePush;
        private readonly object _heartbeatLock = new object();
        private readonly object _receiptLock = new object();
        private TaskCompletionSource<bool>? _disposal;
        private RpcClientRuntime? _receiptRuntime;
        private LakonaGameHeartbeatLoop? _heartbeat;
        private TimeSpan _heartbeatInterval = TimeSpan.FromSeconds(15);
        private TimeSpan _heartbeatTimeout = TimeSpan.FromSeconds(45);
        private TimeSpan _sessionResumeWindow = TimeSpan.FromSeconds(60);

        internal event Action<RpcClientRuntime, GameHeartbeatReply?, Exception?>? HeartbeatCompleted;

        public LakonaGameClientCore(IReliablePushCursorStore? cursorStore = null)
            : this(cursorStore, RpcClientScheduler.Default) { }

        internal LakonaGameClientCore(IReliablePushCursorStore? cursorStore, RpcClientScheduler scheduler)
        {
            _scheduler = scheduler;
            _reliablePush = new ReliablePushInbox(cursorStore, error =>
            {
                lock (_receiptLock) TryMarkCursorSaveFailed(error);
            }, scheduler);
            _sessions = new ClientSessionController(_reliablePush);
        }

        public ClientSessionSnapshot Snapshot
        {
            get { return _sessions.Snapshot; }
        }

        public bool ReliablePushEnabled { get; private set; } = true;

        public bool ReliablePushAckRequired => false;

        public TimeSpan HeartbeatInterval
        {
            get { return _heartbeatInterval; }
        }

        public TimeSpan HeartbeatTimeout
        {
            get { return _heartbeatTimeout; }
        }

        public TimeSpan SessionResumeWindow
        {
            get { return _sessionResumeWindow; }
        }

        public string? ResumeTicket
        {
            get { return _sessions.ReadBinding().Ticket; }
        }

        public async ValueTask ApplyGameSessionEstablishedAsync(
            GameSessionEstablished established,
            CancellationToken cancellationToken = default)
        {
            using var load = BeginGameSessionEstablished(established);
            if (load is null) return;
            var sequence = await load.LoadAsync(cancellationToken).ConfigureAwait(_scheduler.IsSingleThreaded);
            load.TryCommit(sequence);
        }

        internal ClientSessionController.SessionLoad? BeginGameSessionEstablished(GameSessionEstablished established)
        {
            if (established == null) throw new ArgumentNullException(nameof(established));
            var ticket = established.ResumeTicket;
            if (string.IsNullOrWhiteSpace(ticket))
                throw new InvalidOperationException("Game session resume ticket is required.");
            return _sessions.BeginLoad(established.SessionId, ticket);
        }

        public void ApplyServerHello(GameServerHello hello)
        {
            ValidateServerHello(hello, _scheduler.UtcNow);
            PublishServerHello(hello);
        }

        internal static void ValidateServerHello(GameServerHello hello, DateTimeOffset now)
        {
            if (hello == null) throw new ArgumentNullException(nameof(hello));
            if (hello.SelectedProtocolVersion != GameClientHello.CurrentProtocolVersion)
            {
                throw new InvalidOperationException(
                    $"Unsupported Lakona game handshake protocol version '{hello.SelectedProtocolVersion}'.");
            }

            var remaining = DateTimeOffset.MaxValue - now;
            var resume = hello.SessionResume ?? new GameSessionResumeHandshakeSettings();
            if (resume.Window <= TimeSpan.Zero || resume.Window > remaining)
            {
                throw new ArgumentOutOfRangeException(
                    "SessionResume.Window",
                    resume.Window,
                    "Lakona game session resume window must be positive and fit a UTC deadline.");
            }

            ValidateHeartbeatPolicy(hello.Heartbeat ?? new GameHeartbeatHandshakeSettings(), remaining);
        }

        internal void PublishServerHello(GameServerHello hello)
        {
            var heartbeat = hello.Heartbeat ?? new GameHeartbeatHandshakeSettings();
            ReliablePushEnabled = hello.ReliablePush.Enabled;
            _sessionResumeWindow = (hello.SessionResume ?? new GameSessionResumeHandshakeSettings()).Window;
            _heartbeatInterval = heartbeat.Interval;
            _heartbeatTimeout = heartbeat.Timeout;
        }

        public void ApplyRecoveryRejection(GameSessionRecoveryHandshakeResult recovery)
        {
            if (recovery == null) throw new ArgumentNullException(nameof(recovery));
            ApplyRejection(recovery.Status, recovery.Reason, SessionTerminationReason.Application);
        }

        internal void ApplyRejection(GameSessionRecoveryRejectedException rejection) =>
            ApplyRejection(rejection.Status, rejection.Reason, rejection.TerminationReason);

        private void ApplyRejection(GameSessionRecoveryStatus status, string? reason, SessionTerminationReason terminationReason)
        {
            switch (status)
            {
                case GameSessionRecoveryStatus.StateRefreshRequired:
                    _sessions.MarkRefreshRequired();
                    break;
                case GameSessionRecoveryStatus.Terminated:
                    _sessions.ApplySessionTerminationNotice(
                        new SessionTerminationNotice(terminationReason, reason));
                    break;
                default:
                    _sessions.MarkStateLost();
                    break;
            }
        }

        public void StartHeartbeat(RpcClientRuntime rpcClient)
        {
            if (rpcClient == null) throw new ArgumentNullException(nameof(rpcClient));

            lock (_heartbeatLock)
            {
                if (_heartbeat is not null)
                {
                    throw new InvalidOperationException("Lakona game heartbeat loop already started.");
                }

                var heartbeat = new LakonaGameHeartbeatLoop(
                    rpcClient,
                    this,
                    _heartbeatInterval,
                    _heartbeatTimeout);
                heartbeat.Start();
                _heartbeat = heartbeat;
            }
        }

        public async ValueTask ReplaceHeartbeatAsync(RpcClientRuntime rpcClient)
        {
            await StopHeartbeatAsync().ConfigureAwait(_scheduler.IsSingleThreaded);
            StartHeartbeat(rpcClient);
        }

        internal async ValueTask StopHeartbeatAsync(RpcClientRuntime? source = null)
        {
            LakonaGameHeartbeatLoop? previous;
            lock (_heartbeatLock)
            {
                if (source is not null && !ReferenceEquals(_heartbeat?.Client, source)) return;
                previous = _heartbeat;
                _heartbeat = null;
            }
            if (previous is not null) await previous.DisposeAsync().ConfigureAwait(_scheduler.IsSingleThreaded);
        }

        internal void CompleteHeartbeat(RpcClientRuntime source, GameHeartbeatReply? reply, Exception? error)
        {
            var completed = HeartbeatCompleted;
            if (completed is not null)
                completed(source, reply, error);
            else if (error is not null)
                MarkReconnecting();
            else
                ApplyHeartbeatReply(reply!);
        }

        internal void ApplyHeartbeatReply(GameHeartbeatReply reply)
        {
            if (GameSessionRecoveryRejectedException.FromHeartbeat(reply) is { } rejection)
                ApplyRejection(rejection);
        }

        public ValueTask CompleteRecoveryAsync(RpcClientRuntime rpcClient, CancellationToken cancellationToken = default) =>
            CompleteRecoveryAsync(rpcClient, _heartbeatTimeout, cancellationToken);

        internal async ValueTask CompleteRecoveryAsync(RpcClientRuntime rpcClient, TimeSpan heartbeatTimeout,
            CancellationToken cancellationToken)
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            using var timeout = rpcClient.Scheduler.CancelAfter(deadline, heartbeatTimeout);
            var request = LakonaInternalCodec.EncodeGameHeartbeatRequest(new GameHeartbeatRequest { SessionId = Snapshot.SessionId });
            using var payload = await rpcClient.CallRawAsync(GameHeartbeatRpcIds.ServiceId,
                GameHeartbeatRpcIds.HeartbeatMethodId, request, deadline.Token).ConfigureAwait(_scheduler.IsSingleThreaded);
            var reply = LakonaInternalCodec.DecodeGameHeartbeatReply(payload.Memory);
            if (GameSessionRecoveryRejectedException.FromHeartbeat(reply) is { } rejection)
                throw rejection;
        }

        private static void ValidateHeartbeatPolicy(GameHeartbeatHandshakeSettings heartbeat, TimeSpan remaining)
        {
            if (heartbeat.Interval <= TimeSpan.Zero || heartbeat.Interval > remaining)
            {
                throw new ArgumentOutOfRangeException(
                    "Heartbeat.Interval",
                    heartbeat.Interval,
                    "Lakona game heartbeat interval must be positive and fit a UTC deadline.");
            }

            if (heartbeat.Timeout <= TimeSpan.Zero || heartbeat.Timeout > remaining)
            {
                throw new ArgumentOutOfRangeException(
                    "Heartbeat.Timeout",
                    heartbeat.Timeout,
                    "Lakona game heartbeat timeout must be positive and fit a UTC deadline.");
            }

            if (heartbeat.Timeout < heartbeat.Interval)
            {
                throw new ArgumentOutOfRangeException(
                    "Heartbeat.Timeout",
                    heartbeat.Timeout,
                    "Lakona game heartbeat timeout must not be shorter than interval.");
            }
        }

        public void BindReliablePush(RpcClientRuntime rpcClient) => BindReliablePush(rpcClient, null);

        internal void BindReliablePush(RpcClientRuntime rpcClient, Action<Exception>? receiptFailed)
        {
            if (rpcClient == null) throw new ArgumentNullException(nameof(rpcClient));
            lock (_receiptLock)
            {
                if (_disposal is not null) throw new ObjectDisposedException(nameof(LakonaGameClientCore));
                if (!ReferenceEquals(_receiptRuntime, rpcClient))
                {
                    _reliablePush.BindConnection();
                    _receiptRuntime = rpcClient;
                }
            }

            rpcClient.SetNotificationReceiveMiddleware(async (metadata, enqueue, ct) =>
            {
                if (metadata is null || !StringComparer.Ordinal.Equals(metadata.Type, LakonaInternalCodec.ReliablePushMetadataType))
                {
                    enqueue();
                    return;
                }
                var reliableMetadata = LakonaInternalCodec.DecodeReliablePushMetadata(metadata.Payload);
                ValueTask<int> ready;
                lock (_receiptLock)
                {
                    if (!AcceptsReceipts(rpcClient)) return;
                    ready = _reliablePush.WaitForSessionAsync(reliableMetadata.SessionId, ct);
                }
                var generation = await ready.ConfigureAwait(_scheduler.IsSingleThreaded);
                lock (_receiptLock)
                {
                    if (!AcceptsReceipts(rpcClient)) return;
                }
                // A replacement between this check and admission is fenced inside the inbox.
                // The custom store can now start its write outside the connection owner's lock.
                var receipt = _reliablePush.ReceiveCoreAsync(reliableMetadata, enqueue, ct, generation);
                _ = ObserveReceiptAsync(rpcClient, receipt, ct, receiptFailed);
            });
        }

        internal GameClientHello CreateHello()
        {
            lock (_receiptLock)
            {
                var binding = _sessions.ReadBinding();
                if (binding.Ticket is not null && ReliablePushEnabled && _receiptRuntime?.HasDiscardedNotifications == true)
                    throw new GameSessionRecoveryRejectedException(GameSessionRecoveryStatus.StateRefreshRequired,
                        "Shutdown discarded queued notifications before dispatch.");
                return new GameClientHello
                {
                    ResumeTicket = binding.Ticket,
                    LastReceivedSequence = binding.Ticket is null || !ReliablePushEnabled ? 0 : binding.Session.LastReliableSequence
                };
            }
        }

        private bool AcceptsReceipts(RpcClientRuntime source) =>
            ReferenceEquals(_receiptRuntime, source) && Snapshot.Phase is not (ClientSessionPhase.ConnectionFailed or ClientSessionPhase.RefreshRequired);

        private async Task ObserveReceiptAsync(RpcClientRuntime runtime, ValueTask<ReliablePushProcessResult> receipt,
            CancellationToken ct, Action<Exception>? receiptFailed)
        {
            try
            {
                var result = await receipt.ConfigureAwait(_scheduler.IsSingleThreaded);
                if (!result.Decision.IsGap) return;
                lock (_receiptLock)
                {
                    if (ct.IsCancellationRequested || !AcceptsReceipts(runtime)) return;
                    _sessions.MarkRefreshRequired();
                }
                receiptFailed?.Invoke(new GameSessionRecoveryRejectedException(
                    GameSessionRecoveryStatus.StateRefreshRequired, "Reliable push sequence gap detected."));
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
            catch (ReliablePushCursorSaveException error)
            {
                lock (_receiptLock)
                {
                    if (ct.IsCancellationRequested || !ReferenceEquals(_receiptRuntime, runtime)) return;
                    if (receiptFailed is null)
                    {
                        TryMarkCursorSaveFailed(error);
                        return;
                    }
                }
                receiptFailed(error);
            }
            catch
            {
                lock (_receiptLock)
                    if (!ct.IsCancellationRequested && ReferenceEquals(_receiptRuntime, runtime)) _sessions.MarkReconnecting();
            }
        }

        public async ValueTask<GameServerHello> HandshakeAsync(
            RpcClientRuntime rpcClient,
            GameClientHello hello,
            CancellationToken cancellationToken = default)
        {
            var serverHello = await ExchangeHelloAsync(rpcClient, hello, cancellationToken)
                .ConfigureAwait(_scheduler.IsSingleThreaded);
            ApplyServerHello(serverHello);
            return serverHello;
        }

        internal async ValueTask<GameServerHello> ExchangeHelloAsync(
            RpcClientRuntime rpcClient, GameClientHello hello, CancellationToken cancellationToken)
        {
            if (rpcClient == null) throw new ArgumentNullException(nameof(rpcClient));
            if (hello == null) throw new ArgumentNullException(nameof(hello));

            var requestPayload = LakonaInternalCodec.EncodeGameClientHello(hello);
            using var responsePayload = await rpcClient.CallRawAsync(
                GameHandshakeRpcIds.ServiceId,
                GameHandshakeRpcIds.HandshakeMethodId,
                requestPayload,
                cancellationToken).ConfigureAwait(_scheduler.IsSingleThreaded);
            return LakonaInternalCodec.DecodeGameServerHello(responsePayload.Memory);
        }

        public void MarkConnecting()
        {
            _sessions.MarkConnecting();
        }

        public void MarkReady()
        {
            _sessions.MarkReady();
        }

        public void MarkConnectionFailed(ClientConnectionFailure failure)
        {
            _sessions.MarkConnectionFailed(failure);
        }

        internal bool TryMarkCursorSaveFailed(ReliablePushCursorSaveException error)
        {
            if (!_reliablePush.IsCurrentFailure(error)) return false;
            MarkConnectionFailed(new ClientConnectionFailure(ClientConnectionFailureKind.ReliablePushCursorSaveFailed, error.Message));
            return true;
        }

        public void StartSession(string sessionId, long lastReliableSequence = 0)
        {
            _sessions.StartSession(sessionId, lastReliableSequence);
        }

        public async ValueTask StartSessionAsync(
            string sessionId,
            CancellationToken cancellationToken = default)
        {
            using var load = _sessions.BeginLoad(sessionId, null);
            if (load is null) return;
            var sequence = await load.LoadAsync(cancellationToken).ConfigureAwait(_scheduler.IsSingleThreaded);
            load.TryCommit(sequence);
        }

        internal ClientSessionController.SessionLoad? BeginManualSession(string sessionId) =>
            _sessions.BeginLoad(sessionId, null, managedManual: true);

        internal bool TryBeginRecovery(bool hasFactory, out string? failure) =>
            _sessions.TryBeginRecovery(hasFactory, out failure);

        public void MarkReconnecting()
        {
            _sessions.MarkReconnecting();
        }

        public void MarkRecovered()
        {
            _sessions.MarkRecovered();
        }

        public void ApplySessionTerminationNotice(SessionTerminationNotice notice)
        {
            _sessions.ApplySessionTerminationNotice(notice);
        }

        public void MarkStateLost()
        {
            _sessions.MarkStateLost();
        }

        public void EndSession()
        {
            _sessions.EndSession();
        }

        public async ValueTask<ReliablePushProcessResult> ProcessReliablePushAsync<TPayload>(
            ReliablePushSequence sequence,
            TPayload payload,
            Func<TPayload, CancellationToken, ValueTask> applyAsync,
            CancellationToken cancellationToken = default)
        {
            var result = await _reliablePush
                .ProcessAsync(sequence, payload, applyAsync, cancellationToken)
                .ConfigureAwait(_scheduler.IsSingleThreaded);
            if (result.Decision.IsGap) _sessions.MarkRefreshRequired();
            return result;
        }

        public ValueTask DisposeAsync()
        {
            TaskCompletionSource<bool> completion;
            lock (_receiptLock)
            {
                if (_disposal is not null) return new ValueTask(_disposal.Task);
                _disposal = completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                _sessions.Close();
                _receiptRuntime = null;
            }
            _ = FinishDisposalAsync(completion);
            return new ValueTask(completion.Task);
        }

        private async Task FinishDisposalAsync(TaskCompletionSource<bool> completion)
        {
            var storage = _reliablePush.StopStorageAsync();
            Exception? failure = null;
            try { await StopHeartbeatAsync().ConfigureAwait(_scheduler.IsSingleThreaded); }
            catch (Exception error) { failure = error; }
            try { await storage.ConfigureAwait(_scheduler.IsSingleThreaded); }
            catch (Exception error) { failure = failure is null ? error : new AggregateException(failure, error); }
            if (failure is null) completion.TrySetResult(true);
            else completion.TrySetException(failure);
        }
    }
}
