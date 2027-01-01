using Lakona.Game.Server.ReliablePush;
using Lakona.Game.Server.Sessions;
using Xunit;

namespace Lakona.Game.Server.Tests;

public sealed class ReliablePushByteBudgetTests
{
    private static readonly GameSessionKey A = new("player", "session-a");
    private static readonly GameSessionKey B = new("player", "session-b");
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Rejected_first_publication_keeps_the_stream_for_a_waiting_valid_publisher()
    {
        var history = new ReliablePushReplayBuffer(new ReliablePushOptions());
        var decision = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var rejected = history.TryPublishAsync(A, "event", 1, () => new(decision.Task),
            _ => throw new InvalidOperationException("A rejected item cannot be delivered."), Token).AsTask();
        var valid = history.TryPublishAsync(A, "event", 2, static () => new(true), _ => default, Token).AsTask();
        Assert.False(valid.IsCompleted);
        decision.SetResult(false);
        Assert.Null(await rejected.WaitAsync(TimeSpan.FromSeconds(5), Token));
        Assert.Equal(1L, await valid.WaitAsync(TimeSpan.FromSeconds(5), Token));
        Assert.True(history.CanReplayFrom(A, 1));
        await history.RemoveAsync(A, Token);
        Assert.Equal(0, history.StreamCount);
    }

    [Fact]
    public async Task Live_delivery_is_independent_of_history_and_only_a_complete_suffix_can_replay()
    {
        var history = new ReliablePushReplayBuffer(new ReliablePushOptions());
        var delivered = new List<long>();
        ValueTask Send(ReliablePushRecord record) { delivered.Add(record.Sequence); return default; }

        for (var i = 1; i <= 1801; i++)
            Assert.Equal(i, await history.TryPublishAsync(A, "change", i, static () => new(true), Send, Token));
        Assert.Equal(Enumerable.Range(1, 1801).Select(i => (long)i), delivered);

        delivered.Clear();
        foreach (var cursor in new long[] { -1, 0, 1544, 1802, long.MaxValue })
        {
            Assert.False(history.CanReplayFrom(A, cursor));
            Assert.False(await history.TryReplayAsync(A, () => new(cursor), Send, () => throw new InvalidOperationException(), Token));
        }
        Assert.True(await history.TryReplayAsync(A, static () => new(1801L), Send, cancellationToken: Token));
        Assert.Empty(delivered);
        Assert.True(await history.TryReplayAsync(A, static () => new(1545L), Send, cancellationToken: Token));
        Assert.Equal(Enumerable.Range(1546, 256).Select(i => (long)i), delivered);
        Assert.Equal(1802, await history.TryPublishAsync(A, "next", 1802, static () => new(true), Send, Token));
    }

    [Fact]
    public async Task Process_eviction_is_oldest_first_and_an_oversized_record_advances_only_its_own_floor()
    {
        var history = new ReliablePushReplayBuffer(new ReliablePushOptions
            { MaxPendingBytesPerSession = 512, MaxPendingBytesPerProcess = 768 });
        var delivered = new List<long>();
        ValueTask<long?> Publish(GameSessionKey key, int bytes = 128) =>
            history.TryPublishAsync(key, "data", new byte[bytes], static () => new(true), r => { delivered.Add(r.Sequence); return default; },
                Token, retainedBytes: bytes);

        await Publish(A);
        await Publish(B);
        await Publish(A);
        await Publish(B);
        Assert.False(history.CanReplayFrom(A, 0));
        Assert.True(history.CanReplayFrom(A, 1));
        Assert.True(history.CanReplayFrom(B, 0));
        await Publish(B);
        Assert.True(history.CanReplayFrom(A, 1));
        Assert.False(history.CanReplayFrom(B, 0));
        Assert.True(history.CanReplayFrom(B, 1));
        await Publish(A, 513);
        Assert.False(history.CanReplayFrom(A, 2));
        Assert.True(history.CanReplayFrom(A, 3));
        Assert.True(history.CanReplayFrom(B, 1));
        await Publish(A);
        Assert.True(history.CanReplayFrom(A, 3));
        Assert.Equal([1, 1, 2, 2, 3, 3, 4], delivered);
        await history.RemoveAsync(A, Token);
        Assert.False(history.CanReplayFrom(A, 4));
        Assert.True(history.CanReplayFrom(A, 0));
        Assert.True(history.CanReplayFrom(B, 1));
    }

    [Fact]
    public async Task Process_eviction_preserves_pinned_bytes_until_the_send_finishes()
    {
        var history = new ReliablePushReplayBuffer(new ReliablePushOptions { MaxPendingBytesPerProcess = 768 });
        ValueTask<long?> Publish(GameSessionKey key, int retainedBytes) =>
            history.TryPublishAsync(key, "event", 1, static () => new(true), _ => default, Token, retainedBytes);

        // A owns the oldest 256 bytes. The B stream needs 512 new bytes and
        // must evict both old records because evicting A cannot release its pin.
        await history.TryPublishAsync(A, "event", 1, static () => new(true), async _ =>
        {
            await Publish(B, 128);
            await Publish(B, 384);
            Assert.False(history.CanReplayFrom(A, 0));
            Assert.False(history.CanReplayFrom(B, 0));
            Assert.True(history.CanReplayFrom(B, 1));
        }, Token, retainedBytes: 128);

        await Publish(A, 128);
        Assert.True(history.CanReplayFrom(A, 1));
        Assert.True(history.CanReplayFrom(B, 1));
    }

    [Fact]
    public async Task Active_replay_pins_bytes_without_blocking_other_streams_and_canceled_wait_does_not_take_a_sequence()
    {
        var history = new ReliablePushReplayBuffer(new ReliablePushOptions
            { MaxPendingBytesPerSession = 512, MaxPendingBytesPerProcess = 512 });
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        ValueTask<long?> Publish(GameSessionKey key, CancellationToken ct) =>
            history.TryPublishAsync(key, "event", 1, static () => new(true), _ => default, ct, 128);
        await Publish(A, Token);
        await Publish(A, Token);
        var delivered = new List<long>();
        var replay = history.TryReplayAsync(A, static () => new(0L), async record =>
        {
            entered.TrySetResult();
            await release.Task.WaitAsync(Token);
            delivered.Add(record.Sequence);
        }, cancellationToken: Token).AsTask();
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5), Token);
            using var canceled = CancellationTokenSource.CreateLinkedTokenSource(Token);
            var waiting = Publish(A, canceled.Token).AsTask();
            Assert.False(waiting.IsCompleted);
            canceled.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting);
            Assert.Equal(1, await Publish(B, Token));
            Assert.False(history.CanReplayFrom(B, 0));
        }
        finally { release.TrySetResult(); }
        Assert.True(await replay);
        Assert.Equal([1, 2], delivered);
        Assert.Equal(3, await Publish(A, Token));
        Assert.Equal(2, await Publish(B, Token));
        Assert.True(history.CanReplayFrom(B, 1));
    }
}
