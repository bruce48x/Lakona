using System;
using System.ComponentModel;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Lakona.Game.Abstractions;
using Lakona.Game.Abstractions.Sessions;
using Lakona.Game.Client.ReliablePush;
using Lakona.Game.Client.Sessions;
using Lakona.Rpc;
using Lakona.Rpc.Client;
using Lakona.Rpc.Core;
using Microsoft.Extensions.Logging;

namespace Lakona.Game.Client
{
    /// <summary>Coordinates connection, recovery, and disposal for the generated Game client facade.</summary>
    /// <remarks>Owns connection generations and delegates Game session protocol state to <see cref="LakonaGameClientCore"/>.</remarks>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public sealed class LakonaGameClientLifecycle : IAsyncDisposable
    {
        private readonly LakonaGameClientOptions _options;
        private readonly Action<IRpcClient>? _bindCallbacks;
        private readonly LakonaGameClientCore _core;
        private readonly ReconnectableRpcClient _dispatcher = new ReconnectableRpcClient();
        private readonly CancellationTokenSource _lifetime = new CancellationTokenSource();
        private readonly RpcClientScheduler _scheduler;
        private readonly ClientAsyncGate _connectionGate;
        private readonly object _stateGate = new object();
        private RpcClientRuntime? _rpcClient;
        private ITransport? _reservedTransport;
        private SynchronizationContext? _dispatchContext;
        private Task? _recoveryTask;
        private RecoveryOperation? _recovery;
        private TaskCompletionSource<bool>? _disposal;
        private bool _connectStarted;
        private LakonaGameConnectionState _connectionState;
        private bool _apiReady;
        private Exception? _receiptFailure;
        private Exception? _cleanupError;
        private readonly ILogger _connectionLogger;
        private readonly Queue<(LakonaGameConnectionStateChange Change, Action<LakonaGameConnectionStateChange> Observers)> _stateChanges = new Queue<(LakonaGameConnectionStateChange, Action<LakonaGameConnectionStateChange>)>();
        private bool _stateChangesDispatching;

        public LakonaGameClientLifecycle(LakonaGameClientOptions options, Action<IRpcClient>? bindCallbacks = null)
        {
            _options = options ?? throw new ArgumentNullException(nameof(options));
            _bindCallbacks = bindCallbacks;
            _reservedTransport = options.HasTransportFactory ? options.ClaimTransport() : null;
            _scheduler = RpcClientScheduler.For(_reservedTransport ?? options.Transport);
            _connectionGate = new ClientAsyncGate(_scheduler);
            _core = new LakonaGameClientCore(options.ReliablePushCursorStore, _scheduler);
            _core.HeartbeatCompleted += HandleHeartbeatCompleted;
            _connectionLogger = RpcDiagnosticLogger.Create(options.LoggerFactory, "Lakona.Game.Client.Connection");
        }

        public event Action<Exception?>? Disconnected;
        /// <summary>Raised for each local connection state transition after subscribing.</summary>
        /// <remarks>
        /// Notifications are serialized outside lifecycle locks on the thread pool or single-threaded host loop. Subscriber failures
        /// are logged and isolated. The payload describes the transition; ConnectionState may already
        /// be newer. UI subscribers must marshal to their main thread. Connection and disposal do not
        /// wait for subscribers, and subscribing does not replay the current state.
        /// </remarks>
        public event Action<LakonaGameConnectionStateChange>? ConnectionStateChanged;
        /// <summary>Gets the synchronized state of the current connection generation, independent of session phase.</summary>
        public LakonaGameConnectionState ConnectionState
        {
            get
            {
                lock (_stateGate)
                {
                    // RPC termination is visible before its Disconnected event finishes draining
                    // queued work. Recovery still waits for that event before replacing the connection.
                    if (_connectionState == LakonaGameConnectionState.Connected &&
                        _rpcClient!.ConnectionState != RpcClientConnectionState.Connected)
                        return LakonaGameConnectionState.Reconnecting;
                    return _connectionState;
                }
            }
        }
        public IRpcClient Dispatcher => _dispatcher;
        public ClientSessionSnapshot Snapshot => _core.Snapshot;
        public bool ReliablePushEnabled { get { lock (_stateGate) return _core.ReliablePushEnabled; } }
        public bool ReliablePushAckRequired => _core.ReliablePushAckRequired;
        public TimeSpan SessionResumeWindow { get { lock (_stateGate) return _core.SessionResumeWindow; } }

        public async ValueTask StartSessionAsync(string sessionId, CancellationToken cancellationToken = default)
        {
            RpcClientRuntime owner;
            ClientSessionController.SessionLoad? load;
            lock (_stateGate)
            {
                owner = RequireLiveConnection();
                cancellationToken.ThrowIfCancellationRequested();
                load = _core.BeginManualSession(sessionId);
            }
            if (load is null) return;
            using (load)
            {
                var sequence = await load.LoadAsync(cancellationToken).ConfigureAwait(_scheduler.IsSingleThreaded);
                lock (_stateGate)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (!ReferenceEquals(RequireLiveConnection(), owner) || !load.TryCommit(sequence))
                        throw new InvalidOperationException("The Game Session changed during cursor loading.");
                }
            }
        }

        // Called under _stateGate. The API proxy can outlive a draining connection.
        private RpcClientRuntime RequireLiveConnection()
        {
            if (_disposal is not null) throw new ObjectDisposedException("LakonaGameClient");
            if (!_apiReady || _connectionState != LakonaGameConnectionState.Connected ||
                _rpcClient is null || _rpcClient.ConnectionState != RpcClientConnectionState.Connected)
                throw new InvalidOperationException("A manual Game Session requires a live connection.");
            return _rpcClient;
        }

        public void EnsureApiReady()
        {
            lock (_stateGate)
            {
                // Preserve the facade's existing proxy-access boundary while queued callbacks drain.
                // ConnectionState separately reports an RPC stop before the terminal event arrives.
                if (!_apiReady)
                    throw new InvalidOperationException("LakonaGameClient is not connected. Call ConnectAsync first.");
            }
        }

        public async ValueTask ConnectAsync(CancellationToken ct = default)
        {
            ValueTask connecting;
            lock (_stateGate)
            {
                if (_disposal is not null)
                    throw new ObjectDisposedException("LakonaGameClient");
                if (_connectStarted)
                    throw new InvalidOperationException("LakonaGameClient is single-use and has already started connecting.");
                _connectStarted = true;
                SetConnectionState(LakonaGameConnectionState.Connecting);
                _dispatchContext = SynchronizationContext.Current ?? _scheduler.Context;
                _core.MarkConnecting();
                connecting = ConnectInitialAsync(ct);
            }
            await connecting.ConfigureAwait(_scheduler.IsSingleThreaded);
        }

        private async ValueTask ConnectInitialAsync(CancellationToken ct)
        {
            try
            {
                await ConnectGenerationAsync(null, ct).ConfigureAwait(_scheduler.IsSingleThreaded);
            }
            catch (Exception ex)
            {
                lock (_stateGate)
                {
                    if (_receiptFailure is not null) throw _receiptFailure;
                    // Setup can fail before a candidate owns the connection.
                    if (_core.Snapshot.Phase != ClientSessionPhase.ConnectionFailed)
                        _core.MarkConnectionFailed(new ClientConnectionFailure(ClientConnectionFailureKind.ConnectFailed, ex.Message));
                }
                try { await DisposeAsync().ConfigureAwait(_scheduler.IsSingleThreaded); }
                catch (Exception error) { _connectionLogger.LogError(error, "Failed to clean up initial connection."); }
                throw;
            }
        }

        private async ValueTask ConnectGenerationAsync(RecoveryOperation? recovery, CancellationToken ct)
        {
            var recovering = recovery is not null;
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _lifetime.Token);
            var token = linked.Token;
            await _connectionGate.WaitAsync(token).ConfigureAwait(_scheduler.IsSingleThreaded);
            try
            {
                token.ThrowIfCancellationRequested();
                var transport = _reservedTransport ?? _options.ClaimTransport();
                _reservedTransport = null;
                RpcClientRuntime client;
                try { client = _options.CreateConnectionGeneration(transport).CreateRpcClient(); }
                catch
                {
                    // The runtime never accepted ownership, including failures
                    // while configuring transport wrappers.
                    await CleanupAsync(transport.DisposeAsync).ConfigureAwait(_scheduler.IsSingleThreaded);
                    throw;
                }
                RpcClientRuntime? previous = null;
                // A candidate can disconnect before it is published as the current generation.
                bool disconnected = false;
                bool candidate = true;
                var candidateRecovery = recovery;
                var failureKind = ClientConnectionFailureKind.ConnectFailed;
                client.ConnectionStateChanged += change =>
                {
                    if (change.CurrentState != RpcClientConnectionState.Stopped &&
                        change.CurrentState != RpcClientConnectionState.Disposed) return;
                    lock (_stateGate)
                    {
                        if (_disposal is null && ReferenceEquals(_rpcClient, client) &&
                            _connectionState == LakonaGameConnectionState.Connected)
                            SetConnectionState(LakonaGameConnectionState.Reconnecting);
                    }
                };
                client.Disconnected += ex =>
                {
                    lock (_stateGate)
                    {
                        disconnected = true;
                        HandleDisconnected(client, ex);
                    }
                };
                try
                {
                    client.SetDispatchSynchronizationContext(_dispatchContext);
                    _bindCallbacks?.Invoke(client);
                    _dispatcher.Prepare(client);
                    GameServerHello hello;
                    // One budget across the socket and Game hello, bounded by the recovery window.
                    using (_scheduler.CancelAfter(linked, _options.ConnectTimeout))
                    {
                        try
                        {
                            await client.StartAsync(token).ConfigureAwait(_scheduler.IsSingleThreaded);
                            failureKind = ClientConnectionFailureKind.HandshakeFailed;
                            hello = await _core.ExchangeHelloAsync(client, _core.CreateHello(), token).ConfigureAwait(_scheduler.IsSingleThreaded);
                            LakonaGameClientCore.ValidateServerHello(hello, _options.RecoveryScheduler.GetUtcNow());
                            token.ThrowIfCancellationRequested();
                            failureKind = ClientConnectionFailureKind.ConnectFailed;
                        }
                        catch (OperationCanceledException error) when (token.IsCancellationRequested &&
                            !ct.IsCancellationRequested && !_lifetime.IsCancellationRequested)
                        {
                            throw new TimeoutException("Game connection or handshake timed out.", error);
                        }
                    }
                    lock (_stateGate) ThrowIfRecoveryEnded(recovery, token);
                    if (recovering && hello.Recovery.Status != GameSessionRecoveryStatus.Resumed)
                        throw new GameSessionRecoveryRejectedException(hello.Recovery.Status, hello.Recovery.Reason);
                    bool IsCandidate() => candidate && !disconnected && !token.IsCancellationRequested &&
                        (candidateRecovery is null || (ReferenceEquals(_recovery, candidateRecovery) &&
                            !candidateRecovery.Completed && !RecoveryTimeExpired(candidateRecovery)));
                    _core.BindReliablePush(client, error => HandleReceiptFailure(client, IsCandidate, error));
                    BindFrameworkNotifications(client, IsCandidate, token);
                    if (recovering)
                        await _core.CompleteRecoveryAsync(client, hello.Heartbeat.Timeout, token).ConfigureAwait(_scheduler.IsSingleThreaded);
                    await _core.StopHeartbeatAsync().ConfigureAwait(_scheduler.IsSingleThreaded);

                    lock (_stateGate)
                    {
                        if (_disposal is not null)
                            throw new OperationCanceledException("Lakona game client is being disposed.", token);
                        ThrowIfRecoveryEnded(recovery, token);
                        if (disconnected || client.ConnectionState != RpcClientConnectionState.Connected)
                            throw new InvalidOperationException("RPC connection closed before becoming ready.");
                        previous = _rpcClient;
                        _rpcClient = client;
                        // Publish the owner before a new heartbeat can report an outcome.
                        _core.PublishServerHello(hello);
                        _core.StartHeartbeat(client);
                        _dispatcher.SetCurrent(client);
                        if (recovering) _core.MarkRecovered();
                        else _core.MarkReady();
                        _apiReady = true;
                        candidate = false;
                        // Live notification handlers must not retain the retired connection through this operation.
                        candidateRecovery = null;
                        SetConnectionState(LakonaGameConnectionState.Connected);
                        if (recovery is not null)
                        {
                            recovery.Completed = true;
                            _recovery = null;
                        }
                    }
                    if (recovery is not null) Cleanup(recovery.StopDeadline);
                }
                catch (Exception failure)
                {
                    _dispatcher.ClearCurrent(client);
                    lock (_stateGate)
                    {
                        candidate = false;
                        candidateRecovery = null;
                        if (!recovering && _receiptFailure is null)
                            _core.MarkConnectionFailed(new ClientConnectionFailure(failureKind, failure.Message));
                    }
                    // Decide the outcome before cleanup. A failed disposal is diagnostic only.
                    try
                    {
                        if (recovery is not null && failure is GameSessionRecoveryRejectedException rejection)
                        {
                            FailRecovery(recovery, rejection, () => _core.ApplyRejection(rejection));
                            return;
                        }
                        throw;
                    }
                    finally
                    {
                        try { await client.DisposeAsync().ConfigureAwait(_scheduler.IsSingleThreaded); }
                        catch (Exception error) { _connectionLogger.LogError(error, "Game connection candidate cleanup failed."); }
                    }
                }
                // Publication completes recovery. Cleanup cannot revoke a healthy replacement.
                if (previous is not null)
                {
                    try { await previous.DisposeAsync().ConfigureAwait(_scheduler.IsSingleThreaded); }
                    catch (Exception error) { _connectionLogger.LogError(error, "Previous game connection cleanup failed."); }
                }
            }
            finally
            {
                _connectionGate.Release();
            }
        }

        private bool CanApplyFrameworkNotification(RpcClientRuntime client, Func<bool> isCandidate)
        {
            return _disposal is null && _receiptFailure is null &&
                ((ReferenceEquals(_rpcClient, client) && _apiReady) || isCandidate());
        }

        private void BindFrameworkNotifications(RpcClientRuntime client, Func<bool> isCandidate, CancellationToken candidateToken)
        {
            client.RegisterRawNotificationHandler(GameSessionNotificationRpcIds.ServiceId,
                GameSessionNotificationRpcIds.EstablishedNotificationId, async payload =>
                {
                    CancellationToken token;
                    ClientSessionController.SessionLoad? load;
                    var established = LakonaInternalCodec.DecodeGameSessionEstablished(payload);
                    lock (_stateGate)
                    {
                        if (!CanApplyFrameworkNotification(client, isCandidate)) return;
                        token = ReferenceEquals(_rpcClient, client) && _apiReady ? _lifetime.Token : candidateToken;
                        load = _core.BeginGameSessionEstablished(established);
                    }
                    if (load is null) return;
                    using (load)
                    {
                        long sequence;
                        try { sequence = await load.LoadAsync(token).ConfigureAwait(_scheduler.IsSingleThreaded); }
                        catch (Exception error)
                        {
                            if (!token.IsCancellationRequested) HandleReceiptFailure(client, isCandidate, error, load);
                            // Keep the RPC notification diagnostic, including for a retired candidate.
                            throw;
                        }
                        lock (_stateGate)
                        {
                            if (!CanApplyFrameworkNotification(client, isCandidate) || !load.TryCommit(sequence)) return;
                        }
                    }
                    using var acknowledgement = await client.CallRawAsync(GameSessionEstablishedRpcIds.ServiceId,
                        GameSessionEstablishedRpcIds.AckMethodId, ReadOnlyMemory<byte>.Empty, token)
                        .ConfigureAwait(_scheduler.IsSingleThreaded);
                });
            client.RegisterRawNotificationHandler(GameSessionNotificationRpcIds.ServiceId,
                GameSessionNotificationRpcIds.TerminatedNotificationId, payload =>
                {
                    lock (_stateGate)
                    {
                        if (CanApplyFrameworkNotification(client, isCandidate))
                            _core.ApplySessionTerminationNotice(LakonaInternalCodec.DecodeSessionTerminationNotice(payload));
                    }
                    return default;
                });
        }

        private void HandleHeartbeatCompleted(RpcClientRuntime source, GameHeartbeatReply? reply, Exception? error)
        {
            if (reply?.Status == GameHeartbeatStatus.StateRefreshRequired)
            {
                HandleReceiptFailure(source, static () => false, GameSessionRecoveryRejectedException.FromHeartbeat(reply)!);
                return;
            }
            lock (_stateGate)
            {
                // Ignore retired outcomes, including replies already queued when recovery began.
                if (_disposal is not null || !_apiReady || !ReferenceEquals(_rpcClient, source))
                    return;
                if (error is null)
                    _core.ApplyHeartbeatReply(reply!);
                else
                    HandleConnectionFailure(source, error, stopConnection: true);
            }
        }

        private void HandleDisconnected(RpcClientRuntime source, Exception? ex)
        {
            HandleConnectionFailure(source, ex, stopConnection: false);
        }

        private void HandleReceiptFailure(RpcClientRuntime source, Func<bool> isCandidate, Exception error,
            ClientSessionController.SessionLoad? failedLoad = null)
        {
            lock (_stateGate)
            {
                if (!CanApplyFrameworkNotification(source, isCandidate)) return;
                if (failedLoad is not null)
                {
                    if (!failedLoad.TryFail(error)) return;
                }
                else if (error is ReliablePushCursorSaveException saveError && !_core.TryMarkCursorSaveFailed(saveError)) return;
                else if (error is GameSessionRecoveryRejectedException rejection)
                    _core.ApplyRejection(rejection);
                _receiptFailure = error;
                _apiReady = false;
                _dispatcher.ClearCurrent(source);
                _recovery = null;
                SetConnectionState(LakonaGameConnectionState.Disconnected);
                // Retire the failed connection outside its receive loop. A recovery candidate
                // may still be waiting for its replay heartbeat or cleaning up the old source.
                var cleanup = _scheduler.RunAsync(async () =>
                {
                    Cleanup(_lifetime.Cancel);
                    await CleanupAsync(_core.DisposeAsync).ConfigureAwait(_scheduler.IsSingleThreaded);
                    await CleanupAsync(source.DisposeAsync).ConfigureAwait(_scheduler.IsSingleThreaded);
                });
                _recoveryTask = _recoveryTask is null ? cleanup : Task.WhenAll(_recoveryTask, cleanup);
            }
            NotifyDisconnected(failedLoad is null ? error.InnerException ?? error : error);
        }

        // Called under _stateGate; only the current, admitted generation may initiate recovery.
        private void HandleConnectionFailure(RpcClientRuntime source, Exception? ex, bool stopConnection)
        {
            if (_disposal is not null || !_apiReady || !ReferenceEquals(_rpcClient, source))
                return;
            _apiReady = false;
            _dispatcher.ClearCurrent(source);
            var previousRecovery = _recoveryTask;
            if (!_core.TryBeginRecovery(_options.HasTransportFactory, out var failure))
            {
                SetConnectionState(LakonaGameConnectionState.Disconnected);
                var reason = failure is null ? ex : new InvalidOperationException(failure, ex);
                _recoveryTask = _scheduler.RunAsync(() => RetireDisconnectedAsync(previousRecovery, source, reason));
                return;
            }

            var now = _options.RecoveryScheduler.GetUtcNow().ToUniversalTime();
            if (_core.SessionResumeWindow > DateTimeOffset.MaxValue - now)
            {
                var error = new InvalidOperationException("Game session recovery deadline exceeds the UTC range.", ex);
                _core.MarkConnectionFailed(new ClientConnectionFailure(ClientConnectionFailureKind.Disconnected, error.Message));
                SetConnectionState(LakonaGameConnectionState.Disconnected);
                _recoveryTask = _scheduler.RunAsync(() => RetireDisconnectedAsync(previousRecovery, source, error));
                return;
            }
            SetConnectionState(LakonaGameConnectionState.Reconnecting);
            var recovery = new RecoveryOperation(source, now + _core.SessionResumeWindow, ex, _lifetime.Token);
            _recovery = recovery;
            // Register every admitted generation's failure, even while the preceding
            // recovery is finishing cleanup. The worker joins its predecessor first.
            // RPC dispatch and heartbeat callbacks must never join their own loops.
            recovery.DeadlineTask = _scheduler.RunAsync(() => WatchRecoveryDeadlineAsync(recovery));
            _recoveryTask = _scheduler.RunAsync(() => RecoverConnectionAsync(previousRecovery, recovery, stopConnection));
        }

        private async Task JoinPreviousRecoveryAsync(Task? previous)
        {
            if (previous is null) return;
            try { await previous.ConfigureAwait(_scheduler.IsSingleThreaded); }
            catch (Exception error)
            {
                _connectionLogger.LogError(error, "Previous game connection recovery failed during handoff.");
            }
        }

        private async Task RetireDisconnectedAsync(Task? previous, RpcClientRuntime source, Exception? reason)
        {
            // Signal the final outcome without waiting for a slow transport.
            // DisposeAsync joins this worker even when no retry is possible.
            try { NotifyDisconnected(reason); }
            finally
            {
                await JoinPreviousRecoveryAsync(previous).ConfigureAwait(_scheduler.IsSingleThreaded);
                await DisposeRecoverySourceAsync(source).ConfigureAwait(_scheduler.IsSingleThreaded);
            }
        }

        private async Task RecoverConnectionAsync(Task? previousRecovery, RecoveryOperation recovery,
            bool stopConnection)
        {
            try
            {
                await JoinPreviousRecoveryAsync(previousRecovery).ConfigureAwait(_scheduler.IsSingleThreaded);
                lock (_stateGate) ThrowIfRecoveryEnded(recovery, recovery.Token);
                if (stopConnection)
                {
                    await _core.StopHeartbeatAsync().ConfigureAwait(_scheduler.IsSingleThreaded);
                    try { await recovery.Source.DisposeAsync().ConfigureAwait(_scheduler.IsSingleThreaded); }
                    catch (Exception error)
                    {
                        FailRecovery(recovery, error, () => _core.MarkConnectionFailed(new ClientConnectionFailure(
                            ClientConnectionFailureKind.HeartbeatFailed, error.Message)));
                        return;
                    }
                }
                await RecoverAsync(recovery).ConfigureAwait(_scheduler.IsSingleThreaded);
            }
            catch (OperationCanceledException)
            {
                ExpireRecovery(recovery);
            }
            catch (Exception error)
            {
                FailRecovery(recovery, error, () => _core.MarkConnectionFailed(new ClientConnectionFailure(
                    ClientConnectionFailureKind.Disconnected, error.Message)));
            }
            finally
            {
                Cleanup(recovery.StopDeadline);
                try { await recovery.DeadlineTask.ConfigureAwait(_scheduler.IsSingleThreaded); }
                finally
                {
                    // A failed or expired recovery still owns its original connection.
                    try { await DisposeRecoverySourceAsync(recovery.Source).ConfigureAwait(_scheduler.IsSingleThreaded); }
                    finally { recovery.Dispose(); }
                }
            }
        }

        private async Task RecoverAsync(RecoveryOperation recovery)
        {
            var scheduler = _options.RecoveryScheduler;
            var attempt = 0;
            while (!RecoveryTimeExpired(recovery) && !recovery.Token.IsCancellationRequested)
            {
                try
                {
                    var remaining = recovery.Deadline - scheduler.GetUtcNow();
                    if (remaining <= TimeSpan.Zero) break;
                    var delay = scheduler.GetDelay(attempt++);
                    if (delay > remaining) delay = remaining;
                    await scheduler.DelayAsync(delay, recovery.Token).ConfigureAwait(_scheduler.IsSingleThreaded);
                    lock (_stateGate) ThrowIfRecoveryEnded(recovery, recovery.Token);
                    await ConnectGenerationAsync(recovery, recovery.Token).ConfigureAwait(_scheduler.IsSingleThreaded);
                    return;
                }
                catch (OperationCanceledException) when (recovery.Token.IsCancellationRequested || RecoveryTimeExpired(recovery))
                {
                    ExpireRecovery(recovery);
                    return;
                }
                catch (GameSessionRecoveryRejectedException rejection)
                {
                    FailRecovery(recovery, rejection, () => _core.ApplyRejection(rejection));
                    return;
                }
                catch
                {
                }
            }
            ExpireRecovery(recovery);
        }

        // Called under _stateGate, including immediately before publishing a replacement.
        private void ThrowIfRecoveryEnded(RecoveryOperation? recovery, CancellationToken token)
        {
            if (_receiptFailure is not null) throw _receiptFailure;
            token.ThrowIfCancellationRequested();
            if (_disposal is not null || (recovery is not null &&
                (!ReferenceEquals(_recovery, recovery) || recovery.Completed || RecoveryTimeExpired(recovery))))
                throw new OperationCanceledException("Game session recovery has ended.", token);
        }

        private bool RecoveryTimeExpired(RecoveryOperation recovery) =>
            _options.RecoveryScheduler.GetUtcNow() >= recovery.Deadline;

        private async Task WatchRecoveryDeadlineAsync(RecoveryOperation recovery)
        {
            try
            {
                while (true)
                {
                    var remaining = recovery.Deadline - _options.RecoveryScheduler.GetUtcNow();
                    if (remaining <= TimeSpan.Zero) break;
                    await _options.RecoveryScheduler.DelayAsync(remaining, recovery.DeadlineToken).ConfigureAwait(_scheduler.IsSingleThreaded);
                }
                ExpireRecovery(recovery);
                await DisposeRecoverySourceAsync(recovery.Source).ConfigureAwait(_scheduler.IsSingleThreaded);
            }
            catch (OperationCanceledException) when (recovery.DeadlineToken.IsCancellationRequested) { }
            catch (Exception error)
            {
                FailRecovery(recovery, error, () => _core.MarkConnectionFailed(new ClientConnectionFailure(
                    ClientConnectionFailureKind.Disconnected, error.Message)));
                await DisposeRecoverySourceAsync(recovery.Source).ConfigureAwait(_scheduler.IsSingleThreaded);
            }
        }

        private void ExpireRecovery(RecoveryOperation recovery)
        {
            if (!RecoveryTimeExpired(recovery)) return;
            FailRecovery(recovery, RecoveryTimeout(recovery), _core.MarkStateLost);
        }

        private static TimeoutException RecoveryTimeout(RecoveryOperation recovery) =>
            new TimeoutException("Game session recovery window expired.", recovery.Reason);

        private void FailRecovery(RecoveryOperation recovery, Exception? reason, Action applyFailure)
        {
            lock (_stateGate)
            {
                if (_disposal is not null || !ReferenceEquals(_recovery, recovery) || recovery.Completed) return;
                // The clock can reach the deadline before the scheduled watcher runs.
                if (reason is GameSessionRecoveryRejectedException && RecoveryTimeExpired(recovery))
                {
                    reason = RecoveryTimeout(recovery);
                    applyFailure = _core.MarkStateLost;
                }
                recovery.Completed = true;
                _recovery = null;
                applyFailure();
                _apiReady = false;
                SetConnectionState(LakonaGameConnectionState.Disconnected);
            }
            Cleanup(recovery.StopDeadline);
            Cleanup(recovery.Cancel);
            NotifyDisconnected(reason);
        }

        private void NotifyDisconnected(Exception? reason)
        {
            var observers = Disconnected;
            if (observers is null) return;
            foreach (Action<Exception?> observer in observers.GetInvocationList())
            {
                try { observer(reason); }
                catch (Exception error) { _connectionLogger.LogError(error, "Game disconnect subscriber failed."); }
            }
        }

        private async Task DisposeRecoverySourceAsync(RpcClientRuntime source)
        {
            try
            {
                try { await _core.StopHeartbeatAsync(source).ConfigureAwait(_scheduler.IsSingleThreaded); }
                finally { await source.DisposeAsync().ConfigureAwait(_scheduler.IsSingleThreaded); }
            }
            catch (Exception error) { _connectionLogger.LogError(error, "Failed game connection cleanup failed."); }
        }

        private sealed class RecoveryOperation : IDisposable
        {
            private readonly CancellationTokenSource _cancellation;
            private readonly CancellationTokenSource _deadlineCancellation;

            public RecoveryOperation(RpcClientRuntime source, DateTimeOffset deadline, Exception? reason, CancellationToken lifetime)
            {
                Source = source;
                Deadline = deadline;
                Reason = reason;
                _cancellation = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
                _deadlineCancellation = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
                Token = _cancellation.Token;
                DeadlineToken = _deadlineCancellation.Token;
            }

            public RpcClientRuntime Source { get; }
            public DateTimeOffset Deadline { get; }
            public Exception? Reason { get; }
            public CancellationToken Token { get; }
            public CancellationToken DeadlineToken { get; }
            public Task DeadlineTask { get; set; } = Task.CompletedTask;
            public bool Completed { get; set; } // Only read or changed under _stateGate.
            public void Cancel() => _cancellation.Cancel();
            public void StopDeadline() => _deadlineCancellation.Cancel();
            public void Dispose()
            {
                _deadlineCancellation.Dispose();
                _cancellation.Dispose();
            }
        }

        public ValueTask DisposeAsync()
        {
            TaskCompletionSource<bool> completion;
            lock (_stateGate)
            {
                if (_disposal is not null) return new ValueTask(_disposal.Task);
                completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                _disposal = completion;
                // Do not skip an already visible stop if its RPC notification is still queued.
                if (_connectionState == LakonaGameConnectionState.Connected &&
                    _rpcClient!.ConnectionState != RpcClientConnectionState.Connected)
                    SetConnectionState(LakonaGameConnectionState.Reconnecting);
                _apiReady = false;
                SetConnectionState(LakonaGameConnectionState.Disposed);
                if (_rpcClient is not null) _dispatcher.ClearCurrent(_rpcClient);
            }
            _ = CompleteDisposalAsync(completion);
            return new ValueTask(completion.Task);
        }

        private async Task CompleteDisposalAsync(TaskCompletionSource<bool> completion)
        {
            Cleanup(_lifetime.Cancel);
            Task? recovery;
            lock (_stateGate) recovery = _recoveryTask;
            if (recovery is not null)
            {
                try { await recovery.ConfigureAwait(_scheduler.IsSingleThreaded); }
                catch (Exception error) { RecordCleanupError(error); }
            }

            // Join an initial connection that is still creating or handshaking.
            try { await _connectionGate.WaitAsync().ConfigureAwait(_scheduler.IsSingleThreaded); }
            catch (Exception error) { RecordCleanupError(error); }
            await CleanupAsync(_core.DisposeAsync).ConfigureAwait(_scheduler.IsSingleThreaded);
            if (_reservedTransport is { } reserved)
            {
                _reservedTransport = null;
                await CleanupAsync(reserved.DisposeAsync).ConfigureAwait(_scheduler.IsSingleThreaded);
            }
            if (_rpcClient is not null)
                await CleanupAsync(_rpcClient.DisposeAsync).ConfigureAwait(_scheduler.IsSingleThreaded);
            Cleanup(_connectionGate.Dispose);
            Cleanup(_lifetime.Dispose);
            Exception? failure;
            lock (_stateGate) failure = _cleanupError;
            if (failure is null) completion.TrySetResult(true);
            else completion.TrySetException(failure);
        }

        // Callback failures belong to the shared disposal result. They cannot
        // veto an already published outcome or skip a subsequent join.
        private void RecordCleanupError(Exception error)
        {
            lock (_stateGate)
            {
                if (_cleanupError is null) _cleanupError = error;
                else if (!ReferenceEquals(_cleanupError, error)) _cleanupError = new AggregateException(_cleanupError, error);
            }
        }

        private void Cleanup(Action action)
        {
            try { action(); }
            catch (Exception error) { RecordCleanupError(error); }
        }

        private async ValueTask CleanupAsync(Func<ValueTask> action)
        {
            try { await action().ConfigureAwait(_scheduler.IsSingleThreaded); }
            catch (Exception error) { RecordCleanupError(error); }
        }

        // Called under _stateGate; application observers never run under this lock.
        private void SetConnectionState(LakonaGameConnectionState state)
        {
            if (_connectionState == state) return;
            var change = new LakonaGameConnectionStateChange(_connectionState, state);
            _connectionState = state;
            var observers = ConnectionStateChanged;
            if (observers is null) return;
            _stateChanges.Enqueue((change, observers));
            if (_stateChangesDispatching) return;
            _stateChangesDispatching = true;
            _scheduler.Post(DispatchStateChanges);
        }

        private void DispatchStateChanges()
        {
            while (true)
            {
                (LakonaGameConnectionStateChange Change, Action<LakonaGameConnectionStateChange> Observers) notification;
                lock (_stateGate)
                {
                    if (_stateChanges.Count == 0) { _stateChangesDispatching = false; return; }
                    notification = _stateChanges.Dequeue();
                }
                foreach (Action<LakonaGameConnectionStateChange> observer in notification.Observers.GetInvocationList())
                {
                    try { observer(notification.Change); }
                    catch (Exception ex)
                    {
                        _connectionLogger.LogError(ex, "Game connection state subscriber failed for {PreviousState} -> {CurrentState}.",
                            notification.Change.PreviousState, notification.Change.CurrentState);
                    }
                }
            }
        }
    }
}
