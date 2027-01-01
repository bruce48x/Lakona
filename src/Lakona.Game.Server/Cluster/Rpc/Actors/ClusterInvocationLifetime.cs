using System.Diagnostics.CodeAnalysis;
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
    private volatile Exception? schedulingFailure;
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
                Timeout.InfiniteTimeSpan,
                Timeout.InfiniteTimeSpan);
            ArmTimer();
        }
        catch
        {
            try { timer?.Dispose(); }
            catch (Exception error) { ReportFailure(error); }
            cancellationSource.Dispose();
            throw;
        }
    }

    public CancellationToken Token => cancellationSource.Token;

    public ActorAdmissionDeadline Deadline { get; }

    public TimeSpan Remaining => Deadline.Remaining;

    public bool IsExpired => schedulingFailure is null && (timedOut || Remaining == TimeSpan.Zero);

    public bool SchedulingFailed => schedulingFailure is not null;

    internal const string SchedulingFailureMessage = "Could not schedule the remote Actor deadline.";

    public static void LogSchedulingFailure(ILogger? logger, Exception error)
    {
        try { logger?.LogError(error, SchedulingFailureMessage); }
        catch (Exception) { /* A diagnostic failure cannot change the response or retry safety. */ }
    }

    internal Exception? CleanupFailure { get; private set; }

    internal static bool TryStart(
        DateTimeOffset deadline, TimeProvider clock, CancellationToken caller, ILogger? logger,
        [NotNullWhen(true)] out ClusterInvocationLifetime? lifetime,
        [NotNullWhen(false)] out RemoteActorInvocationResult? failure)
    {
        lifetime = null;
        if (caller.IsCancellationRequested)
        {
            failure = RemoteActorInvocationResult.Failed(RemoteActorStatus.Cancelled,
                "Remote Actor invocation was cancelled by its caller.", RemoteActorRetrySafety.Indeterminate);
            return false;
        }

        try
        {
            lifetime = FromDeadline(deadline, clock, caller, logger);
        }
        catch (Exception error)
        {
            LogSchedulingFailure(logger, error);
            failure = RemoteActorInvocationResult.Failed(RemoteActorStatus.ExecutionFailed,
                SchedulingFailureMessage, RemoteActorRetrySafety.DefinitelyNotExecuted);
            return false;
        }

        failure = lifetime is null
            ? RemoteActorInvocationResult.Failed(RemoteActorStatus.Expired,
                "Remote Actor invocation deadline has expired.", RemoteActorRetrySafety.DefinitelyNotExecuted)
            : null;
        return lifetime is not null;
    }

    public static ClusterInvocationLifetime? FromDeadline(
        DateTimeOffset deadline,
        TimeProvider timeProvider,
        CancellationToken cancellationToken = default,
        ILogger? logger = null)
    {
        ArgumentNullException.ThrowIfNull(timeProvider);
        var remaining = deadline - timeProvider.GetUtcNow();
        return remaining <= TimeSpan.Zero
            ? null
            : new ClusterInvocationLifetime(remaining, timeProvider, cancellationToken, logger);
    }

    public static ClusterInvocationLifetime FromTimeToLive(
        TimeSpan timeToLive,
        TimeProvider timeProvider,
        CancellationToken cancellationToken = default,
        ILogger? logger = null) =>
        new(timeToLive, timeProvider, cancellationToken, logger);

    public RemoteActorInvocationResult ToCancellationResult(
        CancellationToken callerCancellationToken,
        Exception exception,
        RemoteActorRetrySafety retrySafety = RemoteActorRetrySafety.Indeterminate)
    {
        ArgumentNullException.ThrowIfNull(exception);
        if (!callerCancellationToken.IsCancellationRequested && SchedulingFailed)
            return RemoteActorInvocationResult.Failed(RemoteActorStatus.ExecutionFailed,
                SchedulingFailureMessage, retrySafety);

        return callerCancellationToken.IsCancellationRequested
            ? RemoteActorInvocationResult.Failed(
                RemoteActorStatus.Cancelled,
                exception.Message,
                retrySafety)
            : RemoteActorInvocationResult.Failed(
                RemoteActorStatus.Timeout,
                exception.Message,
                retrySafety);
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
            if (schedulingFailure is { } failure) LogSchedulingFailure(logger, failure);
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

    private void ArmTimer()
    {
        if (!timer.Change(Deadline.NextDelay, Timeout.InfiniteTimeSpan))
            throw new InvalidOperationException(SchedulingFailureMessage);
    }

    private void OnTimeout()
    {
        lock (gate)
        {
            if (disposing || timeoutCallbacks is not null) return;
            try
            {
                // A tick may end one timer slice or arrive early. Only the clock decides expiry.
                if (Deadline.Remaining > TimeSpan.Zero)
                {
                    ArmTimer();
                    return;
                }

                timedOut = true;
            }
            catch (Exception error)
            {
                // Do not leave the operation running without a deadline.
                schedulingFailure = error;
            }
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
