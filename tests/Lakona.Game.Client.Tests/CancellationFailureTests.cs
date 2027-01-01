using Lakona.Game.Client.Sessions;
using Lakona.Tests;
using Xunit;

namespace Lakona.Game.Client.Tests;

public sealed class CancellationFailureTests
{
    private static readonly TimeSpan Guard = TimeSpan.FromSeconds(5);

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Disposal_joins_a_cancelled_attempt_before_reporting_callback_errors(
        bool recovering, bool expire)
    {
        var ct = TestContext.Current.CancellationToken;
        var source = new GameClientTestTransport();
        var candidate = new GameClientTestTransport
        {
            ConnectRelease = GameClientTestTransport.Signal(),
            IgnoreConnectCancellation = true, ConnectCancellationError = new IOException("callback")
        };
        var scheduler = new ControlledRecoveryScheduler();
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
                scheduler.Step();
            }
            await candidate.ConnectEntered.Task.WaitAsync(Guard, ct);
            if (expire)
            {
                scheduler.Now += source.ResumeWindow;
                Assert.IsType<TimeoutException>(await stopped.Task.WaitAsync(Guard, ct));
                Assert.Equal(ClientSessionPhase.StateLost, client.Snapshot.Phase);
            }
            first = client.DisposeAsync().AsTask();
            await candidate.ConnectCanceled.Task.WaitAsync(Guard, ct);
            Assert.Same(first, client.DisposeAsync().AsTask());
            Assert.False(first.IsCompleted);
            Assert.Equal(0, candidate.DisposeCount);
        }
        finally { candidate.ConnectRelease.TrySetResult(); }
        var failure = await Assert.ThrowsAsync<AggregateException>(() => first.WaitAsync(Guard, ct));
        Assert.Contains(candidate.ConnectCancellationError, failure.Flatten().InnerExceptions);
        Assert.Same(first, client.DisposeAsync().AsTask());
        if (!recovering) await Assert.ThrowsAnyAsync<OperationCanceledException>(() => connecting.WaitAsync(Guard, ct));
        Assert.Equal(recovering ? 1 : 0, source.DisposeCount);
        Assert.Equal(1, candidate.DisposeCount);
        Assert.Equal(expire ? 1 : 0, notifications);
    }
}
