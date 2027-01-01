using System.ComponentModel;
using System.Diagnostics;

namespace Lakona.Rpc.Core;

/// <summary>Optional execution policy of a transport bound to a single-threaded event loop.</summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public interface IRpcScheduledTransport
{
    RpcClientScheduler Scheduler { get; }
}

/// <summary>
/// Runtime cooperation between a transport and its connection owners. A host with no workers
/// supplies a posting context and calls Tick on that context. Other transports use the CLR.
/// </summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public sealed class RpcClientScheduler
{
    private readonly Func<TimeSpan>? _elapsed;
    private readonly DateTimeOffset _origin;
    private readonly LinkedList<Deadline>? _deadlines;

    public static RpcClientScheduler Default { get; } = new();

    private RpcClientScheduler() { }

    /// <summary>The context must enqueue posts, never run them inline. Elapsed time must be monotonic.</summary>
    public RpcClientScheduler(SynchronizationContext context, Func<TimeSpan>? elapsed = null)
    {
        Context = context ?? throw new ArgumentNullException(nameof(context));
        if (elapsed is null)
        {
            var clock = Stopwatch.StartNew();
            elapsed = () => clock.Elapsed;
        }
        _elapsed = elapsed;
        _origin = DateTimeOffset.UtcNow - elapsed();
        _deadlines = new LinkedList<Deadline>();
    }

    public static RpcClientScheduler For(ITransport transport) =>
        (transport as IRpcScheduledTransport)?.Scheduler ?? Default;

    public SynchronizationContext? Context { get; }
    public bool IsSingleThreaded => Context != null;
    public DateTimeOffset UtcNow => _elapsed == null ? DateTimeOffset.UtcNow : _origin + _elapsed();
    public TimeSpan DefaultConnectTimeout => IsSingleThreaded ? TimeSpan.FromSeconds(8) : Timeout.InfiniteTimeSpan;

    public void Post(Action action)
    {
        if (Context == null) ThreadPool.QueueUserWorkItem(_ => action());
        else Context.Post(state => ((Action)state!)(), action);
    }

    // Always leave the initiating lock/callback before starting a loop that may join it.
    public Task RunAsync(Func<Task> work)
    {
        if (Context == null) return Task.Run(work);
        var completion = new TaskCompletionSource<bool>();
        Context.Post(async _ =>
        {
            try { await work(); completion.TrySetResult(true); }
            catch (OperationCanceledException error) { completion.TrySetCanceled(error.CancellationToken); }
            catch (Exception error) { completion.TrySetException(error); }
        }, null);
        return completion.Task;
    }

    public Task DelayAsync(TimeSpan delay, CancellationToken token)
    {
        if (!IsSingleThreaded) return Task.Delay(delay, token);
        if (token.IsCancellationRequested) return Task.FromCanceled(token);
        if (delay == TimeSpan.Zero) return Task.CompletedTask;
        return DelayOnLoopAsync(delay, token);
    }

    private async Task DelayOnLoopAsync(TimeSpan delay, CancellationToken token)
    {
        var completion = new TaskCompletionSource<bool>();
        using var timer = Schedule(delay, () => completion.TrySetResult(true));
        using var registration = token.Register(() => completion.TrySetCanceled(token));
        await completion.Task;
    }

    /// <summary>Arm a fresh, scoped cancellation source. Dispose the registration before the source.</summary>
    public IDisposable? CancelAfter(CancellationTokenSource source, TimeSpan timeout)
    {
        if (timeout == Timeout.InfiniteTimeSpan) return null;
        if (IsSingleThreaded) return Schedule(timeout, source.Cancel);
        source.CancelAfter(timeout);
        return new NativeDeadline(source);
    }

    private IDisposable? Schedule(TimeSpan delay, Action callback)
    {
        if (delay == Timeout.InfiniteTimeSpan) return null;
        if (delay < TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(delay));
        var timer = new Deadline(_elapsed!() + delay, callback);
        var previous = _deadlines!.Last;
        while (previous != null && previous.Value.Due > timer.Due) previous = previous.Previous;
        timer.Node = previous == null ? _deadlines.AddFirst(timer) : _deadlines.AddAfter(previous, timer);
        return timer;
    }

    /// <summary>Run expired deadlines on the owning loop, including elapsed time between frames.</summary>
    public void Tick()
    {
        if (_deadlines?.First == null) return;
        var now = _elapsed!();
        List<Exception>? errors = null;
        while (_deadlines.First is { } first && first.Value.Due <= now)
        {
            // Callbacks can remove other deadlines or register a replacement.
            _deadlines.RemoveFirst();
            try { first.Value.Callback(); }
            catch (Exception error) { (errors ??= new List<Exception>()).Add(error); }
        }
        // A callback may throw after cancelling its own operation. Surface it
        // to the host only when every other due operation has also progressed.
        if (errors is not null) throw new AggregateException("RPC deadline callbacks failed.", errors);
    }

    private sealed class NativeDeadline : IDisposable
    {
        private readonly CancellationTokenSource _source;
        public NativeDeadline(CancellationTokenSource source) => _source = source;
        public void Dispose() => _source.CancelAfter(Timeout.InfiniteTimeSpan);
    }

    private sealed class Deadline : IDisposable
    {
        public readonly TimeSpan Due;
        public readonly Action Callback;
        public LinkedListNode<Deadline>? Node;
        public Deadline(TimeSpan due, Action callback) { Due = due; Callback = callback; }
        public void Dispose() => Node?.List?.Remove(Node);
    }
}
