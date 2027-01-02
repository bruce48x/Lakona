using Lakona.Game.Client.Sessions;
using Lakona.Tests;
using Xunit;

namespace Lakona.Game.Client.Tests;

public sealed class CancellationFailureTests
{
    private static readonly TimeSpan Guard = TimeSpan.FromSeconds(5);

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(true, false, false)]
    [InlineData(true, true, false)]
    [InlineData(true, true, true)]
    public async Task Disposal_joins_a_cancelled_attempt_before_reporting_callback_errors(
        bool recovering, bool expire, bool registerAfterExpiry)
    {
        var ct = TestContext.Current.CancellationToken;
        var source = new GameClientTestTransport();
        var candidate = new GameClientTestTransport
        {
            ConnectRelease = GameClientTestTransport.Signal(),
            IgnoreConnectCancellation = true, ConnectCancellationError = new IOException("callback")
        };
        var registration = registerAfterExpiry ? GameClientTestTransport.Signal() : null;
        var scheduler = new ControlledRecoveryScheduler { DeadlineRegistrationRelease = registration };
        var peers = new Queue<GameClientTestTransport>();
        if (recovering) peers.Enqueue(source);
        peers.Enqueue(candidate);
        var client = new LakonaGameClientLifecycle(new LakonaGameClientOptions(
            () => peers.Dequeue(), new IntegerSerializer()) { RecoveryScheduler = scheduler });
        var stopped = new TaskCompletionSource<Exception?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var notifications = 0;
        client.Disconnected += reason =>
        {
            Interlocked.Increment(ref notifications);
            stopped.TrySetResult(reason);
        };
        var connecting = client.ConnectAsync(ct).AsTask();
        Task first;
        try
        {
            if (recovering)
            {
                await connecting.WaitAsync(Guard, ct);
                source.EstablishSession();
                await source.EstablishedAcknowledged.Task.WaitAsync(Guard, ct);
                source.Disconnect();
                await scheduler.Waiting.Task.WaitAsync(Guard, ct);
                if (expire && !registerAfterExpiry)
                    Assert.Equal(source.ResumeWindow, await scheduler.DeadlineEntries.Reader.ReadAsync(ct).AsTask().WaitAsync(Guard, ct));
                scheduler.Step();
            }
            await candidate.ConnectEntered.Task.WaitAsync(Guard, ct);
            if (expire)
            {
                // Suspend between requesting the deadline and arming the clock.
                var due = await scheduler.DeadlineRequested.Task.WaitAsync(Guard, ct);
                Assert.Equal(scheduler.Now + source.ResumeWindow, due);
                scheduler.Now = due;
                registration?.TrySetResult();
                Assert.IsType<TimeoutException>(await stopped.Task.WaitAsync(Guard, ct));
                Assert.Equal(ClientSessionPhase.StateLost, client.Snapshot.Phase);
            }
            first = client.DisposeAsync().AsTask();
            await candidate.ConnectCanceled.Task.WaitAsync(Guard, ct);
            Assert.Same(first, client.DisposeAsync().AsTask());
            Assert.False(first.IsCompleted);
            Assert.Equal(0, candidate.DisposeCount);
        }
        finally
        {
            registration?.TrySetResult();
            candidate.ConnectRelease.TrySetResult();
        }
        var failure = await Assert.ThrowsAsync<AggregateException>(() => first.WaitAsync(Guard, ct));
        Assert.Contains(candidate.ConnectCancellationError, failure.Flatten().InnerExceptions);
        Assert.Same(first, client.DisposeAsync().AsTask());
        if (!recovering) await Assert.ThrowsAnyAsync<OperationCanceledException>(() => connecting.WaitAsync(Guard, ct));
        Assert.Equal(recovering ? 1 : 0, source.DisposeCount);
        Assert.Equal(1, candidate.DisposeCount);
        Assert.Equal(expire ? 1 : 0, notifications);
    }
}
