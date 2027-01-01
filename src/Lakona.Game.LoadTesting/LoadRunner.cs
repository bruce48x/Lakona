using Lakona.Game.LoadTesting.Internal;

namespace Lakona.Game.LoadTesting;

public sealed class LoadRunner
{
    private readonly TimeProvider clock;

    public LoadRunner() : this(TimeProvider.System) { }

    public LoadRunner(TimeProvider clock) => this.clock = clock ?? throw new ArgumentNullException(nameof(clock));

    public async ValueTask<LoadRunSummary> RunAsync(
        ILoadScenario scenario,
        LoadRunOptions options,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(scenario);
        ArgumentNullException.ThrowIfNull(options);
        cancellationToken.ThrowIfCancellationRequested();

        var recorder = new LoadRunRecorder(scenario.Name, options.Users);
        var timestamp = clock.GetTimestamp();
        var duration = options.RampUp + options.Duration;

        using var plannedRun = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        using var finished = new CancellationTokenSource();
        var tasks = new List<Task>();
        var expiry = ExpireAsync(timestamp, duration, plannedRun, finished.Token);
        try
        {
            for (var userIndex = 0; userIndex < options.Users; userIndex++)
            {
                plannedRun.Token.ThrowIfCancellationRequested();
                var offset = options.Users == 1 ? 0L :
                    (long)((Int128)options.RampUp.Ticks * userIndex / (options.Users - 1));
                await DelayUntilAsync(timestamp, TimeSpan.FromTicks(offset), plannedRun.Token).ConfigureAwait(false);
                plannedRun.Token.ThrowIfCancellationRequested();
                if (clock.GetElapsedTime(timestamp) >= duration)
                {
                    await plannedRun.CancelAsync().ConfigureAwait(false);
                    break;
                }
                tasks.Add(RunUserAsync(userIndex, scenario, recorder, plannedRun.Token));
            }
        }
        catch (OperationCanceledException) when (plannedRun.IsCancellationRequested)
        {
            // Planned expiry returns a summary; caller cancellation is propagated after draining.
        }
        catch
        {
            await plannedRun.CancelAsync().ConfigureAwait(false);
            throw;
        }
        finally
        {
            // Scenario tasks own their cleanup. Never abandon them with a canceled wait token.
            try { await Task.WhenAll(tasks).ConfigureAwait(false); }
            finally
            {
                await finished.CancelAsync().ConfigureAwait(false);
                await expiry.ConfigureAwait(false);
            }
        }

        cancellationToken.ThrowIfCancellationRequested();
        return recorder.CreateSummary(clock.GetElapsedTime(timestamp));
    }

    private async Task ExpireAsync(long origin, TimeSpan duration, CancellationTokenSource run, CancellationToken finished)
    {
        try
        {
            await DelayUntilAsync(origin, duration, finished).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (finished.IsCancellationRequested) { return; }
        await run.CancelAsync().ConfigureAwait(false);
    }

    private async ValueTask DelayUntilAsync(long origin, TimeSpan target, CancellationToken token)
    {
        // Start offsets and run expiry use one clock. Recheck after each bounded timer.
        while (true)
        {
            var elapsed = clock.GetElapsedTime(origin);
            if (elapsed >= target) return;
            var remaining = target - elapsed;
            var milliseconds = Math.Min(int.MaxValue, Math.Ceiling(remaining.TotalMilliseconds));
            await Task.Delay(TimeSpan.FromMilliseconds(milliseconds), clock, token).ConfigureAwait(false);
        }
    }

    private static async Task RunUserAsync(
        int userIndex,
        ILoadScenario scenario,
        LoadRunRecorder recorder,
        CancellationToken cancellationToken)
    {
        var context = new LoadUserContext(userIndex, $"user-{userIndex + 1}", recorder, cancellationToken);
        recorder.RecordStartedUser();
        try
        {
            await scenario.RunUserAsync(context, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            if (!context.IsRecordedException(ex))
            {
                recorder.RecordFailedUser(ex);
            }
        }
        finally
        {
            recorder.RecordCompletedUser();
        }
    }
}
