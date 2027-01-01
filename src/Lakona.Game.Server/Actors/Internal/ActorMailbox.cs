using System.Diagnostics;
using Lakona.Game.Server.Observability;
using System.Threading.Channels;

namespace Lakona.Game.Server.Actors.Internal;

internal sealed class ActorMailbox
{
    private static long _totalQueuedCount;

    private readonly ActorId _actorId;
    private readonly Type _actorType;
    private readonly Channel<ActorMailboxEntry> _channel;
    private readonly SemaphoreSlim _availableSlots;
    private readonly Func<ActorWorkItem, ValueTask<object?>> _dispatch;
    private readonly Func<ActorCallContext?> _getCurrentCallContext;
    private readonly Action<ActorCallContext?> _setCurrentCallContext;
    private readonly ActorRuntimeDiagnosticsPublisher _diagnostics;
    private readonly TimeSpan? _slowMessageThreshold;
    private readonly Task _completion;
    private readonly object _stopGate = new();
    private readonly CancellationToken _catalogDraining;
    private Task? _stopTask;
    private int _stopping;
    private int _admissionOpen;
    private long _queuedCount;
    private long _enqueuedCount;
    private long _processedCount;
    private long _rejectedCount;

    internal ActorMailbox(
        ActorId actorId,
        Type actorType,
        int capacity,
        TimeSpan? slowMessageThreshold,
        Func<ActorWorkItem, ValueTask<object?>> dispatch,
        Func<ActorCallContext?> getCurrentCallContext,
        Action<ActorCallContext?> setCurrentCallContext,
        ActorRuntimeDiagnosticsPublisher diagnostics,
        CancellationToken catalogDraining)
    {
        _catalogDraining = catalogDraining;
        _actorId = actorId;
        _actorType = actorType;
        _dispatch = dispatch;
        _getCurrentCallContext = getCurrentCallContext;
        _setCurrentCallContext = setCurrentCallContext;
        _diagnostics = diagnostics;
        _slowMessageThreshold = slowMessageThreshold;
        Capacity = capacity;
        _availableSlots = new SemaphoreSlim(capacity, capacity);
        _channel = Channel.CreateBounded<ActorMailboxEntry>(new BoundedChannelOptions(capacity)
        {
            FullMode = BoundedChannelFullMode.Wait,
            SingleReader = true,
            SingleWriter = false,
            AllowSynchronousContinuations = false
        });
        // The mailbox outlives its creator's request. Do not inherit that request's
        // Hotfix generation (or other ambient state) into independently scheduled turns.
        using var flow = ExecutionContext.IsFlowSuppressed() ? default : ExecutionContext.SuppressFlow();
        _completion = ProcessAsync();
    }

    internal int Capacity { get; }

    internal Task Completion => _completion;

    internal bool IsStopping => _catalogDraining.IsCancellationRequested || Volatile.Read(ref _stopping) != 0;

    // Monotonic for this exact activation. Stopping blocks new writes without
    // erasing whether the startup sequence ever reached business admission.
    internal bool HasOpenedAdmission => Volatile.Read(ref _admissionOpen) != 0;

    internal void OpenAdmission() => Volatile.Write(ref _admissionOpen, 1);

    internal ActorTellResult TryPost(
        ActorWorkItem work,
        CancellationToken cancellationToken = default,
        ActorAdmissionDeadline deadline = default)
    {
        if (IsStopping || !HasOpenedAdmission)
        {
            Reject(work, "stopping", "Actor is stopping.");
            return ActorTellResult.ActorUnavailable;
        }

        // Acceptance-only posts do not keep the sender waiting for this turn.
        // Preserve tracing separately, but start a new wait-dependency chain.
        ActorMailboxEntry entry = CreateEntry(work, response: null, Array.Empty<ActorId>());
        if (TryWrite(entry, allowStopping: false, cancellationToken, deadline))
        {
            return ActorTellResult.Accepted;
        }

        bool completed = Completion.IsCompleted || IsStopping;
        Reject(
            work,
            completed ? "completed" : "full",
            completed ? "Actor mailbox is completed." : "Actor mailbox is full.");
        return completed ? ActorTellResult.ActorUnavailable : ActorTellResult.MailboxFull;
    }

    internal async ValueTask<object?> CallAsync(
        ActorWorkItem work,
        TimeSpan queueTimeout,
        TimeSpan responseTimeout,
        CancellationToken cancellationToken,
        bool allowStopping = false,
        ActorAdmissionDeadline deadline = default)
    {
        if (queueTimeout < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(queueTimeout));
        }

        if (responseTimeout <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(responseTimeout));
        }

        if ((!HasOpenedAdmission || IsStopping) && !allowStopping)
        {
            Reject(work, "stopping", "Actor is stopping.");
            throw new InvalidOperationException($"Actor {_actorId} is stopping.");
        }

        ActorCallContext? caller = GetActiveCallContext();
        IReadOnlyList<ActorId> callChain = caller?.CallChain ?? Array.Empty<ActorId>();
        ThrowIfCircularCall(caller);

        cancellationToken.ThrowIfCancellationRequested();
        DiagnosticSink.Write(static () => LakonaActorDiagnostics.CallStartedCounter.Add(1));

        long startedAt = Stopwatch.GetTimestamp();
        TaskCompletionSource<object?> response = new(TaskCreationOptions.RunContinuationsAsynchronously);
        ActorMailboxEntry entry = CreateEntry(work, response, callChain, caller);

        using CancellationTokenRegistration cancellationRegistration = cancellationToken.Register(
            static state => ((TaskCompletionSource<object?>)state!).TrySetCanceled(),
            response);

        await QueueCallAsync(
            work,
            entry,
            queueTimeout,
            responseTimeout,
            cancellationToken,
            caller,
            callChain,
            startedAt,
            allowStopping,
            deadline).ConfigureAwait(false);

        return await WaitForResponseAsync(
            work,
            response,
            queueTimeout,
            responseTimeout,
            cancellationToken,
            caller,
            callChain,
            startedAt).ConfigureAwait(false);
    }

    // Timer work waits for both capacity and actual completion, never an RPC response deadline.
    // Cancellation before execution skips the callback; started callbacks run to completion.
    internal async ValueTask InvokeTimerAsync(ActorWorkItem work)
    {
        work.CancellationToken.ThrowIfCancellationRequested();
        TaskCompletionSource<object?> response = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var entry = CreateEntry(work, response, Array.Empty<ActorId>());
        await WriteAsync(entry, work.CancellationToken, allowStopping: false).ConfigureAwait(false);
        await response.Task.ConfigureAwait(false);
    }

    internal ActorMailboxMetrics GetMetrics()
    {
        return new ActorMailboxMetrics(
            Capacity,
            checked((int)Volatile.Read(ref _queuedCount)),
            Interlocked.Read(ref _enqueuedCount),
            Interlocked.Read(ref _processedCount),
            Interlocked.Read(ref _rejectedCount),
            Completion.IsCompleted);
    }

    internal Task RequestStopAsync()
    {
        lock (_stopGate)
        {
            if (_stopTask is not null)
            {
                return _stopTask;
            }

            BeginStopping();
            _channel.Writer.TryComplete();
            _stopTask = Completion;
            return _stopTask;
        }
    }

    internal void BeginStopping()
    {
        lock (_stopGate) Volatile.Write(ref _stopping, 1);
    }

    internal async ValueTask<ActorMailboxStopResult> StopAsync(TimeSpan timeout)
    {
        Task stopTask = RequestStopAsync();
        using CancellationTokenSource timeoutCts = new(timeout);

        try
        {
            await stopTask.WaitAsync(timeoutCts.Token).ConfigureAwait(false);
            return ActorMailboxStopResult.Stopped;
        }
        catch (OperationCanceledException) when (timeoutCts.IsCancellationRequested)
        {
            return ActorMailboxStopResult.TimedOut;
        }
    }

    internal static long GetTotalQueuedCount()
    {
        return Volatile.Read(ref _totalQueuedCount);
    }

    private ActorMailboxEntry CreateEntry(
        ActorWorkItem work,
        TaskCompletionSource<object?>? response,
        IReadOnlyList<ActorId> callChain,
        ActorCallContext? caller = null)
    {
        return new ActorMailboxEntry(
            work,
            response,
            callChain,
            Activity.Current?.Context ?? default, caller);
    }

    private async ValueTask QueueCallAsync(
        ActorWorkItem work,
        ActorMailboxEntry entry,
        TimeSpan queueTimeout,
        TimeSpan responseTimeout,
        CancellationToken cancellationToken,
        ActorCallContext? caller,
        IReadOnlyList<ActorId> callChain,
        long startedAt,
        bool allowStopping,
        ActorAdmissionDeadline deadline)
    {
        if (queueTimeout == TimeSpan.Zero)
        {
            if (TryWrite(entry, allowStopping, cancellationToken, deadline))
            {
                return;
            }

            if (Completion.IsCompleted || IsStopping && !allowStopping)
            {
                bool stopping = IsStopping && !Completion.IsCompleted;
                string reason = stopping ? "Actor is stopping." : "Actor mailbox is completed.";
                Reject(work, stopping ? "stopping" : "completed", reason);
                throw new InvalidOperationException($"Actor {_actorId} is unavailable: {reason}");
            }

            TimeoutException exception = PublishTimeout(
                caller,
                work,
                queueTimeout,
                responseTimeout,
                Stopwatch.GetElapsedTime(startedAt),
                ActorCallTimeoutReason.QueueTimeout,
                callChain,
                "The actor call timed out before it could be queued.");
            throw exception;
        }

        using CancellationTokenSource queueTimeoutCts = new(queueTimeout);
        using CancellationTokenSource linkedQueueCts = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken,
            queueTimeoutCts.Token);

        try
        {
            await WriteAsync(entry, linkedQueueCts.Token, allowStopping, deadline).ConfigureAwait(false);
        }
        catch (InvalidOperationException)
        {
            bool stopping = IsStopping && !Completion.IsCompleted;
            Reject(
                work,
                stopping ? "stopping" : "completed",
                stopping ? "Actor is stopping." : "Actor mailbox is completed.");
            throw;
        }
        catch (OperationCanceledException) when (
            queueTimeoutCts.IsCancellationRequested &&
            !cancellationToken.IsCancellationRequested)
        {
            TimeoutException exception = PublishTimeout(
                caller,
                work,
                queueTimeout,
                responseTimeout,
                Stopwatch.GetElapsedTime(startedAt),
                ActorCallTimeoutReason.QueueTimeout,
                callChain,
                "The actor call timed out before it could be queued.");
            throw exception;
        }
    }

    private async ValueTask<object?> WaitForResponseAsync(
        ActorWorkItem work,
        TaskCompletionSource<object?> response,
        TimeSpan queueTimeout,
        TimeSpan responseTimeout,
        CancellationToken cancellationToken,
        ActorCallContext? caller,
        IReadOnlyList<ActorId> callChain,
        long startedAt)
    {
        using CancellationTokenSource responseTimeoutCts = new(responseTimeout);
        using CancellationTokenSource linkedResponseCts = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken,
            responseTimeoutCts.Token);

        try
        {
            return await response.Task.WaitAsync(linkedResponseCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (linkedResponseCts.IsCancellationRequested)
        {
            // The caller has left. Seal its wait edge without publishing a second
            // failure to a response task that nobody will await. A simultaneous
            // business failure may already own that task.
            if (!response.TrySetCanceled(linkedResponseCts.Token)) _ = response.Task.Exception;
            if (cancellationToken.IsCancellationRequested) throw;
            TimeoutException exception = PublishTimeout(
                caller,
                work,
                queueTimeout,
                responseTimeout,
                Stopwatch.GetElapsedTime(startedAt),
                ActorCallTimeoutReason.ResponseTimeout,
                callChain,
                "The actor call timed out.");
            throw exception;
        }
    }

    private TimeoutException PublishTimeout(
        ActorCallContext? caller,
        ActorWorkItem work,
        TimeSpan queueTimeout,
        TimeSpan responseTimeout,
        TimeSpan elapsed,
        ActorCallTimeoutReason reason,
        IReadOnlyList<ActorId> callChain,
        string message)
    {
        return _diagnostics.PublishCallTimeout(
            caller?.ActorId,
            _actorId,
            work,
            queueTimeout,
            responseTimeout,
            elapsed,
            reason,
            callChain,
            message);
    }

    private async ValueTask WriteAsync(
        ActorMailboxEntry entry,
        CancellationToken cancellationToken,
        bool allowStopping,
        ActorAdmissionDeadline deadline = default)
    {
        if (!_availableSlots.Wait(0, cancellationToken))
        {
            if (allowStopping)
            {
                await _availableSlots.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
            else
            {
                // Waiting for capacity is not acceptance. Wake these writers
                // even when an earlier Actor's stop hook prevents local cleanup.
                using var wait = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _catalogDraining);
                try { await _availableSlots.WaitAsync(wait.Token).ConfigureAwait(false); }
                catch (OperationCanceledException) when (_catalogDraining.IsCancellationRequested)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    throw new InvalidOperationException("The actor mailbox is stopping.");
                }
            }
        }

        if (TryPublishReserved(entry, allowStopping, cancellationToken, deadline)) return;
        cancellationToken.ThrowIfCancellationRequested();
        throw new InvalidOperationException(IsStopping && !allowStopping
            ? "The actor mailbox is stopping."
            : "The actor mailbox is completed.");
    }

    private bool TryWrite(
        ActorMailboxEntry entry, bool allowStopping, CancellationToken cancellationToken, ActorAdmissionDeadline deadline) =>
        _availableSlots.Wait(0, cancellationToken) && TryPublishReserved(entry, allowStopping, cancellationToken, deadline);

    private bool TryPublishReserved(
        ActorMailboxEntry entry, bool allowStopping, CancellationToken cancellationToken, ActorAdmissionDeadline deadline)
    {
        // Only publication transfers the reserved slot to the reader. Expiry,
        // cancellation and a concurrent stop all return it to the writer pool.
        var published = false;
        try
        {
            lock (_stopGate)
            {
                if (IsStopping && !allowStopping) return false;
                deadline.ThrowIfExpired(cancellationToken);
                IncrementQueued();
                published = _channel.Writer.TryWrite(entry);
                if (!published)
                {
                    DecrementQueued();
                    return false;
                }
            }
        }
        finally
        {
            if (!published) _availableSlots.Release();
        }

        entry.Work.Admission?.Accept();
        RecordAccepted(entry);
        return true;
    }

    private void RecordAccepted(ActorMailboxEntry entry)
    {
        Interlocked.Increment(ref _enqueuedCount);
        DiagnosticSink.Write(entry, static item => LakonaActorDiagnostics.MessageAcceptedCounter.Add(1, CreateKindTag(item)));
    }

    private async Task ProcessAsync()
    {
        try
        {
            while (await _channel.Reader.WaitToReadAsync().ConfigureAwait(false))
            {
                while (_channel.Reader.TryRead(out ActorMailboxEntry? entry))
                {
                    DecrementQueued();
                    try
                    {
                        await DispatchAsync(entry).ConfigureAwait(false);
                    }
                    catch (Exception failure)
                    {
                        FailAccepted(entry, failure);
                        throw;
                    }
                    finally
                    {
                        Interlocked.Increment(ref _processedCount);
                        _availableSlots.Release();
                    }
                }
            }
        }
        catch (Exception exception)
        {
            BeginStopping();
            _channel.Writer.TryComplete(exception);
            while (_channel.Reader.TryRead(out var entry))
            {
                DecrementQueued();
                FailAccepted(entry, exception);
                _availableSlots.Release();
            }

            throw;
        }
    }

    private void FailAccepted(ActorMailboxEntry entry, Exception failure)
    {
        // A terminal reader failure must settle each accepted item, including
        // posts with no response and callers that have already stopped waiting.
        try { entry.Work.Admission?.Complete(); }
        catch (Exception cleanup) { failure = new AggregateException(failure, cleanup); }
        if (entry.Response is { } response) response.TrySetException(failure);
        else _diagnostics.PublishDeadLetter(_actorId, entry.Work, "Actor mailbox terminated.");
    }

    private async ValueTask DispatchAsync(ActorMailboxEntry entry)
    {
        ActorCallContext? previousCallContext = GetActiveCallContext();
        IReadOnlyList<ActorId> callChain = AppendCallChain(entry.CallChain, _actorId);
        ActorCallContext currentCallContext = new(_actorId, callChain, entry.Caller, entry.Response?.Task);
        long startedAt = _slowMessageThreshold is null ? 0 : Stopwatch.GetTimestamp();

        using var trace = ActorDispatchTrace.Start(entry, _actorType);
        Exception? error = null;
        object? result = null;
        try
        {
            _setCurrentCallContext(currentCallContext);
            result = await _dispatch(entry.Work).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            error = exception;
        }
        finally
        {
            currentCallContext.Deactivate();
            _setCurrentCallContext(previousCallContext);
        }

        entry.Work.Admission?.Complete();
        if (error is null) entry.Response?.TrySetResult(result);
        else entry.Response?.TrySetException(error);

        trace.Finish(error);
        DiagnosticSink.Write(entry, static item => LakonaActorDiagnostics.MessageProcessedCounter.Add(1, CreateKindTag(item)));
        if (_slowMessageThreshold is { } threshold)
        {
            TimeSpan elapsed = Stopwatch.GetElapsedTime(startedAt);
            if (elapsed >= threshold)
            {
                trace.Slow(elapsed);
                _diagnostics.PublishSlowMessage(_actorId, entry.Work, elapsed);
            }
        }
    }

    internal void ThrowIfCircularCall() => ThrowIfCircularCall(GetActiveCallContext());

    private void ThrowIfCircularCall(ActorCallContext? caller)
    {
        if (caller is null) return;
        for (var frame = caller; frame is not null; frame = frame.WaitingCaller)
        {
            if (frame.ActorId != _actorId) continue;
            throw new InvalidOperationException(
                $"Circular actor call detected. The target actor {_actorId.Value} is already in the call chain " +
                $"({string.Join(" -> ", caller.CallChain.Select(static id => id.Value))}). " +
                "Restructure the actors to avoid circular dependencies.");
        }
    }

    private ActorCallContext? GetActiveCallContext()
    {
        ActorCallContext? context = _getCurrentCallContext();
        return context is { IsActive: true } ? context : null;
    }

    private void Reject(ActorWorkItem work, string metricReason, string reason)
    {
        Interlocked.Increment(ref _rejectedCount);
        DiagnosticSink.Write(metricReason, static value => LakonaActorDiagnostics.MessageRejectedCounter.Add(
            1, new KeyValuePair<string, object?>("reason", value)));
        _diagnostics.PublishDeadLetter(_actorId, work, reason);
    }

    private void IncrementQueued()
    {
        Interlocked.Increment(ref _queuedCount);
        Interlocked.Increment(ref _totalQueuedCount);
    }

    private void DecrementQueued()
    {
        Interlocked.Decrement(ref _queuedCount);
        Interlocked.Decrement(ref _totalQueuedCount);
    }

    private static IReadOnlyList<ActorId> AppendCallChain(
        IReadOnlyList<ActorId> callChain,
        ActorId actorId)
    {
        ActorId[] next = new ActorId[callChain.Count + 1];
        for (int index = 0; index < callChain.Count; index++)
        {
            next[index] = callChain[index];
        }

        next[^1] = actorId;
        return next;
    }

    private static KeyValuePair<string, object?> CreateKindTag(ActorMailboxEntry entry)
    {
        return new KeyValuePair<string, object?>("kind", entry.Response is null ? "send" : "call");
    }
}
