using Microsoft.Extensions.Logging;

namespace Lakona.Game.Server.Actors;

/// <summary>
/// Owns the local, monotonic lifetime of one cluster invocation.
/// </summary>
internal sealed class ClusterInvocationLifetime : IAsyncDisposable
{
    private readonly object gate = new();
    private readonly CancellationTokenSource cancellationSource;
    private readonly ITimer timer;
    private readonly ILogger? logger;
    private Task? timeoutCallbacks;
    private volatile bool timedOut;
    private bool disposing;

    private ClusterInvocationLifetime(
        TimeSpan timeToLive,
        TimeProvider timeProvider,
        CancellationToken cancellationToken,
        ILogger? logger)
    {
        if (timeToLive <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(
                nameof(timeToLive),
                "Cluster invocation time-to-live must be positive.");
        }

        ArgumentNullException.ThrowIfNull(timeProvider);
        this.logger = logger;
        Deadline = new ActorAdmissionDeadline(timeProvider, timeToLive);
        cancellationSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        try
        {
            timer = timeProvider.CreateTimer(
                static state => ((ClusterInvocationLifetime)state!).OnTimeout(),
                this,
                timeToLive,
                Timeout.InfiniteTimeSpan);
        }
        catch
        {
            cancellationSource.Dispose();
            throw;
        }
    }

    public CancellationToken Token => cancellationSource.Token;

    public ActorAdmissionDeadline Deadline { get; }

    public TimeSpan Remaining => Deadline.Remaining;

    public bool IsExpired => timedOut || Remaining == TimeSpan.Zero;

    internal Exception? CleanupFailure { get; private set; }

    public static ClusterInvocationLifetime FromDeadline(
        DateTimeOffset deadline,
        TimeProvider timeProvider,
        CancellationToken cancellationToken = default,
        ILogger? logger = null)
    {
        ArgumentNullException.ThrowIfNull(timeProvider);
        var remaining = deadline - timeProvider.GetUtcNow();
        return new ClusterInvocationLifetime(remaining, timeProvider, cancellationToken, logger);
    }

    public static ClusterInvocationLifetime FromTimeToLive(
        TimeSpan timeToLive,
        TimeProvider timeProvider,
        CancellationToken cancellationToken = default,
        ILogger? logger = null) =>
        new(timeToLive, timeProvider, cancellationToken, logger);

    public RemoteActorInvocationResult ToCancellationResult(
        CancellationToken callerCancellationToken,
        Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);
        return callerCancellationToken.IsCancellationRequested
            ? RemoteActorInvocationResult.Failed(
                RemoteActorStatus.Cancelled,
                exception.Message,
                RemoteActorRetrySafety.Indeterminate)
            : RemoteActorInvocationResult.Failed(
                RemoteActorStatus.Timeout,
                exception.Message,
                RemoteActorRetrySafety.Indeterminate);
    }

    public async ValueTask DisposeAsync()
    {
        Task? callbacks;
        lock (gate)
        {
            disposing = true;
            callbacks = timeoutCallbacks;
        }

        try
        {
            try { await timer.DisposeAsync().ConfigureAwait(false); }
            catch (Exception error) { ReportFailure(error); }
            if (callbacks is not null)
            {
                try { await callbacks.ConfigureAwait(false); }
                catch (Exception error) { ReportFailure(error); }
            }
        }
        finally { cancellationSource.Dispose(); }
    }

    private void OnTimeout()
    {
        lock (gate)
        {
            if (disposing || timedOut) return;
            timedOut = true;
            // Publish cancellation now. The invocation owner observes all callback
            // failures outside the timer and keeps the source alive until they exit.
            timeoutCallbacks = cancellationSource.CancelAsync();
        }
    }

    private void ReportFailure(Exception error)
    {
        CleanupFailure = CleanupFailure is null ? error : new AggregateException(CleanupFailure, error);
        try
        {
            logger?.LogError(error, "Cluster Actor invocation deadline cleanup failed.");
        }
        catch (Exception loggingError)
        {
            CleanupFailure = new AggregateException(CleanupFailure, loggingError);
        }
    }
}
