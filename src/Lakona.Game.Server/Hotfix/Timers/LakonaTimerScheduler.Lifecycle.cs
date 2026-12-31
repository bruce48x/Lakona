using System.Runtime.ExceptionServices;

namespace Lakona.Game.Server.Hotfix.Timers;

internal sealed partial class LakonaTimerScheduler
{
    private readonly CancellationTokenSource stopping = new();
    private Task? loopTask;
    private Task? dispatchTask;
    private int activeDispatches;
    private TaskCompletionSource? drained;
    private volatile Task<Exception?>? stopTask;
    private volatile Task? disposal;

    public Task StartAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (gate)
        {
            ThrowIfUnavailable();
            if (loopTask is not null) return Task.CompletedTask;
            LoopCount++;
            // Neither worker can invoke host callbacks on the StartAsync call stack.
            loopTask = Task.Run(() => RunLoopAsync(stopping.Token));
            dispatchTask = Task.Run(() => RunDispatchLoopAsync(stopping.Token));
        }
        Signal();
        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        var error = await BeginStop().WaitAsync(cancellationToken).ConfigureAwait(false);
        if (error is not null) ExceptionDispatchInfo.Throw(error);
    }

    // A worker can initiate shutdown itself. Publish a result even if no host
    // is waiting yet, so failures remain observable without a detached faulted task.
    private Task<Exception?> BeginStop()
    {
        TaskCompletionSource<Exception?> completion;
        lock (gate)
        {
            if (stopTask is not null) return stopTask;
            if (loopTask is null && disposal is null) return Task.FromResult<Exception?>(null);
            completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
            stopTask = completion.Task;
        }

        _ = DrainAsync(completion);
        return completion.Task;
    }

    private async Task DrainAsync(TaskCompletionSource<Exception?> completion)
    {
        Exception? error = null;
        Task callbacks;
        try { callbacks = stopping.CancelAsync(); }
        catch (Exception failure) { callbacks = Task.FromException(failure); }
        Signal();
        dispatches.Writer.TryComplete();

        // Only the dispatch worker registers new operations. Once it exits the
        // count can only decrease, even if the scheduling loop failed earlier.
        if (loopTask is not null)
        {
            try { await Task.WhenAll(loopTask, dispatchTask!).ConfigureAwait(false); }
            catch (Exception failure) { error = failure; }
        }
        Task? pending = null;
        lock (gate)
        {
            if (activeDispatches != 0)
            {
                drained = new(TaskCreationOptions.RunContinuationsAsynchronously);
                pending = drained.Task;
            }
        }
        if (pending is not null) await pending.ConfigureAwait(false);
        try { await callbacks.ConfigureAwait(false); }
        catch (Exception failure) { error = Combine(error, failure); }
        try { ClearRegistrations(); }
        catch (Exception failure) { error = Combine(error, failure); }
        completion.TrySetResult(Combine(terminalFailure, error));
    }

    private void ClearRegistrations()
    {
        lock (gate)
        {
            foreach (var registration in registrations.Values)
            {
                registration.Destroy();
                registration.OwnerCancellation.Unregister();
            }
            registrations.Clear();
            heap.Clear();
            staleHeapEntryCount = 0;
        }
    }

    public ValueTask DisposeAsync()
    {
        TaskCompletionSource completion;
        lock (gate)
        {
            if (disposal is not null) return new ValueTask(disposal);
            completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
            disposal = completion.Task;
        }
        _ = DisposeCoreAsync(completion);
        return new ValueTask(completion.Task);
    }

    private async Task DisposeCoreAsync(TaskCompletionSource completion)
    {
        var error = await BeginStop().ConfigureAwait(false);
        try { diagnostics.Dispose(); }
        catch (Exception failure) { error = Combine(error, failure); }
        try { stopping.Dispose(); }
        catch (Exception failure) { error = Combine(error, failure); }
        wakeSignal.Writer.TryComplete();

        if (error is null) completion.TrySetResult();
        else completion.TrySetException(error);
    }

    public void Dispose() => DisposeAsync().AsTask().GetAwaiter().GetResult();

    private static Exception? Combine(Exception? earlier, Exception? later) =>
        earlier is null ? later : later is null ? earlier : new AggregateException(earlier, later);
}
