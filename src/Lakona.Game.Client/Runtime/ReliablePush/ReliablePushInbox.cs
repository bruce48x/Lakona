using System;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;
using Lakona.Game.Abstractions;
using Lakona.Rpc.Core;

namespace Lakona.Game.Client.ReliablePush
{
    public sealed class ReliablePushInbox
    {
        private const int MaxSaveAttempts = 3;
        private static readonly TimeSpan SaveRetryDelay = TimeSpan.FromMilliseconds(50);

        private readonly ReliablePushTracker _tracker = new ReliablePushTracker();
        private readonly IReliablePushCursorStore _cursorStore;
        private readonly Action<ReliablePushCursorSaveException>? _onManualCursorSaveFailure;
        private readonly object _gate = new object();
        private readonly RpcClientScheduler _scheduler;
        private readonly ClientAsyncGate _commitGate;
        private readonly CancellationTokenSource _storageLifetime = new CancellationTokenSource();
        private bool _closed;
        private int? _automaticWriter;
        private TaskCompletionSource<bool> _ready = NewReady();
        private int _generation;
        private long _savedSequence;
        private ReliablePushCursorSaveException? _saveFailure;

        public ReliablePushInbox(IReliablePushCursorStore? cursorStore = null)
            : this(cursorStore, null, RpcClientScheduler.Default) { }

        internal ReliablePushInbox(IReliablePushCursorStore? cursorStore, Action<ReliablePushCursorSaveException>? onManualCursorSaveFailure, RpcClientScheduler scheduler)
        {
            _scheduler = scheduler;
            _commitGate = new ClientAsyncGate(scheduler);
            _cursorStore = cursorStore ?? new InMemoryReliablePushCursorStore();
            _onManualCursorSaveFailure = onManualCursorSaveFailure;
        }

        public string? CurrentSessionId { get; private set; }
        public long LastReceivedSequence { get { lock (_gate) return _tracker.LastReceivedSequence; } }

        public void StartSession(string sessionId, long lastReceivedSequence = 0)
        {
            if (string.IsNullOrWhiteSpace(sessionId)) throw new ArgumentException("Session id is required.", nameof(sessionId));
            lock (_gate)
            {
                _generation++;
                _saveFailure = null;
                if (!StringComparer.Ordinal.Equals(CurrentSessionId, sessionId))
                {
                    _tracker.Reset();
                    _savedSequence = 0;
                }
                CurrentSessionId = sessionId;
                _tracker.MarkReceived(lastReceivedSequence);
                _ready.TrySetResult(true);
            }
        }

        public async ValueTask StartSessionAsync(string sessionId, CancellationToken cancellationToken = default)
        {
            var sequence = await LoadSessionSequenceAsync(sessionId, cancellationToken).ConfigureAwait(_scheduler.IsSingleThreaded);
            StartSession(sessionId, sequence);
        }

        internal async ValueTask<long> LoadSessionSequenceAsync(string sessionId, CancellationToken cancellationToken)
        {
            await _commitGate.WaitAsync(cancellationToken).ConfigureAwait(_scheduler.IsSingleThreaded);
            try
            {
                // Close already invalidated the session reservation. A direct
                // Core load keeps its existing superseded-result semantics.
                lock (_gate) if (_closed) return 0;
                using var operation = CancellationTokenSource.CreateLinkedTokenSource(
                    _storageLifetime.Token, cancellationToken);
                var sequence = await _cursorStore.LoadAsync(sessionId, operation.Token).ConfigureAwait(_scheduler.IsSingleThreaded);
                cancellationToken.ThrowIfCancellationRequested();
                return sequence;
            }
            catch (OperationCanceledException) when (_storageLifetime.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
            {
                return 0;
            }
            finally { _commitGate.Release(); }
        }

        // The store is borrowed. Joining its single serialization gate covers
        // admitted reads and writes, independently of application callbacks.
        internal async ValueTask StopStorageAsync()
        {
            lock (_gate)
            {
                _closed = true;
                _generation++;
                _ready.TrySetCanceled();
            }
            try { _storageLifetime.Cancel(); }
            finally
            {
                await _commitGate.WaitAsync().ConfigureAwait(_scheduler.IsSingleThreaded);
                _storageLifetime.Dispose();
                _commitGate.Release();
            }
        }

        internal void BindConnection()
        {
            lock (_gate)
            {
                _generation++;
                _saveFailure = null;
            }
        }

        internal bool IsCurrentFailure(ReliablePushCursorSaveException failure)
        {
            lock (_gate) return ReferenceEquals(_saveFailure, failure);
        }

        internal async ValueTask<int> WaitForSessionAsync(string sessionId, CancellationToken cancellationToken)
        {
            Task ready;
            lock (_gate) ready = _ready.Task;
            var canceled = NewReady();
            using (cancellationToken.Register(() => canceled.TrySetCanceled(cancellationToken)))
                await await Task.WhenAny(ready, canceled.Task).ConfigureAwait(_scheduler.IsSingleThreaded);
            lock (_gate)
            {
                if (!StringComparer.Ordinal.Equals(CurrentSessionId, sessionId))
                    throw new InvalidOperationException("Reliable push metadata belongs to a different session.");
                return _generation;
            }
        }

        public ReliablePushApplyDecision Decide(ReliablePushSequence sequence)
        {
            lock (_gate) { EnsureStarted(); return _tracker.Decide(sequence.Value); }
        }

        // The enqueue delegate must synchronously transfer ownership to the inbound queue.
        // Only its success, never business completion, advances the receive cursor.
        public ValueTask<ReliablePushProcessResult> ReceiveAsync(
            ReliablePushMetadata metadata, Action enqueue,
            CancellationToken cancellationToken = default) =>
            ObserveManualReceiptAsync(ReceiveCoreAsync(metadata, enqueue, cancellationToken));

        internal ValueTask<ReliablePushProcessResult> ReceiveCoreAsync(
            ReliablePushMetadata metadata, Action enqueue,
            CancellationToken cancellationToken, int? expectedGeneration = null)
        {
            if (enqueue is null) throw new ArgumentNullException(nameof(enqueue));
            Task turn;
            int generation;
            ReliablePushApplyDecision decision;
            lock (_gate)
            {
                if (expectedGeneration.HasValue && expectedGeneration.Value != _generation)
                    return default;
                if (_closed) throw new ObjectDisposedException(nameof(LakonaGameClientCore));
                var session = EnsureStarted();
                if (!StringComparer.Ordinal.Equals(session, metadata.SessionId))
                    throw new InvalidOperationException("Reliable push metadata belongs to a different session.");
                cancellationToken.ThrowIfCancellationRequested();
                if (_saveFailure is not null)
                    return new ValueTask<ReliablePushProcessResult>(Task.FromException<ReliablePushProcessResult>(_saveFailure));
                decision = _tracker.Decide(metadata.Sequence.Value);
                if (!decision.ShouldApply)
                    return new ValueTask<ReliablePushProcessResult>(new ReliablePushProcessResult(decision));
                enqueue();
                _tracker.MarkReceived(metadata.Sequence.Value);
                generation = _generation;
                if (expectedGeneration.HasValue)
                {
                    // Automatic admission is complete. One writer follows the
                    // contiguous high-water mark for this connection generation.
                    if (_automaticWriter == generation)
                        return new ValueTask<ReliablePushProcessResult>(new ReliablePushProcessResult(decision));
                    _automaticWriter = generation;
                }
                turn = _commitGate.WaitAsync(cancellationToken);
            }
            return CommitAsync(turn, generation, metadata.SessionId, decision, cancellationToken, expectedGeneration.HasValue);
        }

        private async ValueTask<ReliablePushProcessResult> CommitAsync(Task turn, int generation, string session,
            ReliablePushApplyDecision decision,
            CancellationToken cancellationToken, bool automatic)
        {
            while (true)
            {
                bool entered = false;
                try
                {
                    await turn.ConfigureAwait(_scheduler.IsSingleThreaded);
                    entered = true;
                    lock (_gate) if (_closed || generation != _generation) return new ReliablePushProcessResult(decision);
                    using var operation = CancellationTokenSource.CreateLinkedTokenSource(
                        _storageLifetime.Token, cancellationToken);
                    await SaveReceivedSequenceAsync(generation, session, operation.Token).ConfigureAwait(_scheduler.IsSingleThreaded);
                }
                catch
                {
                    if (automatic)
                    {
                        lock (_gate)
                            if (_automaticWriter == generation) _automaticWriter = null;
                    }
                    throw;
                }
                finally { if (entered) _commitGate.Release(); }
                if (!automatic) return new ReliablePushProcessResult(decision);
                lock (_gate)
                {
                    if (generation != _generation) return new ReliablePushProcessResult(decision);
                    // Admission and departure use the same lock. A new receipt
                    // either extends our work or claims the next writer.
                    if (_savedSequence >= _tracker.LastReceivedSequence)
                    {
                        _automaticWriter = null;
                        return new ReliablePushProcessResult(decision);
                    }
                    turn = _commitGate.WaitAsync(cancellationToken);
                }
            }
        }

        // Only the holder of _commitGate writes. A retry can cover all contiguous admissions
        // made during backoff. The live receive cursor advances independently of storage.
        private async ValueTask SaveReceivedSequenceAsync(int generation, string session, CancellationToken cancellationToken)
        {
            for (var attempt = 1; ; attempt++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                long sequence;
                lock (_gate)
                {
                    if (generation != _generation) return;
                    if (_saveFailure is not null) throw _saveFailure;
                    sequence = _tracker.LastReceivedSequence;
                    if (sequence <= _savedSequence) return;
                }
                try
                {
                    await _cursorStore.SaveAsync(session, sequence, cancellationToken).ConfigureAwait(_scheduler.IsSingleThreaded);
                }
                catch (Exception error)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    lock (_gate)
                    {
                        if (generation != _generation) return;
                        if (attempt == MaxSaveAttempts)
                        {
                            _saveFailure = new ReliablePushCursorSaveException(error);
                            throw _saveFailure;
                        }
                    }
                    await _scheduler.DelayAsync(TimeSpan.FromTicks(SaveRetryDelay.Ticks * attempt), cancellationToken).ConfigureAwait(_scheduler.IsSingleThreaded);
                    continue;
                }
                lock (_gate)
                {
                    if (generation != _generation) return;
                    _savedSequence = sequence;
                    return;
                }
            }
        }

        public ValueTask<ReliablePushProcessResult> ProcessAsync<TPayload>(ReliablePushSequence sequence, TPayload payload,
            Func<TPayload, CancellationToken, ValueTask> applyAsync,
            CancellationToken cancellationToken = default)
        {
            if (applyAsync is null) throw new ArgumentNullException(nameof(applyAsync));
            return ProcessAsync(new ReliablePushMetadata(EnsureStarted(), sequence, "notification"),
                ct => applyAsync(payload, ct), cancellationToken);
        }

        public async ValueTask<ReliablePushProcessResult> ProcessAsync(ReliablePushMetadata metadata,
            Func<CancellationToken, ValueTask> applyAsync,
            CancellationToken cancellationToken = default)
        {
            if (applyAsync is null) throw new ArgumentNullException(nameof(applyAsync));
            var apply = false;
            var receipt = ReceiveAsync(metadata, () => apply = true, cancellationToken);
            ReliablePushProcessResult result = default;
            try { if (apply) await applyAsync(cancellationToken); }
            finally { result = await receipt.ConfigureAwait(_scheduler.IsSingleThreaded); }
            return result;
        }

        // A manual caller owns its business callback. Notify the session owner as soon as
        // storage fails, even while that callback is suspended, and preserve the public error.
        private async ValueTask<ReliablePushProcessResult> ObserveManualReceiptAsync(ValueTask<ReliablePushProcessResult> receipt)
        {
            try { return await receipt.ConfigureAwait(_scheduler.IsSingleThreaded); }
            catch (ReliablePushCursorSaveException error)
            {
                _onManualCursorSaveFailure?.Invoke(error);
                ExceptionDispatchInfo.Capture(error.InnerException!).Throw();
                throw;
            }
        }

        public async ValueTask ResetAsync(CancellationToken cancellationToken = default)
        {
            string? session;
            Task turn;
            lock (_gate)
            {
                session = CurrentSessionId;
                Reset();
                turn = _commitGate.WaitAsync(cancellationToken);
            }
            await turn.ConfigureAwait(_scheduler.IsSingleThreaded);
            try
            {
                if (session is not null) await _cursorStore.ClearAsync(session, cancellationToken).ConfigureAwait(_scheduler.IsSingleThreaded);
            }
            finally { _commitGate.Release(); }
        }

        public void Reset()
        {
            lock (_gate)
            {
                _generation++;
                _saveFailure = null;
                _savedSequence = 0;
                CurrentSessionId = null;
                _tracker.Reset();
                _ready.TrySetCanceled();
                _ready = NewReady();
            }
        }

        private string EnsureStarted() => CurrentSessionId ?? throw new InvalidOperationException("Reliable push session has not started.");
        private static TaskCompletionSource<bool> NewReady() => new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}
