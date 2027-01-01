using Lakona.Game.Abstractions;
using Lakona.Game.Client.ReliablePush;
using Lakona.Rpc.Core;
using Lakona.Tests;
using Xunit;

namespace Lakona.Game.Client.Tests;

public sealed class CursorLifetimeTests
{
    private static readonly TimeSpan Guard = TimeSpan.FromSeconds(10);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Core_joins_calls_that_have_seen_cancellation_but_not_exited(bool save)
    {
        var ct = TestContext.Current.CancellationToken;
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var store = new BlockingStore(save);
        var core = new LakonaGameClientCore(store);
        core.StartSession("session");
        Task operation = save
            ? core.ProcessReliablePushAsync(ReliablePushSequence.From(1), 1, (_, _) => default, caller.Token).AsTask()
            : core.StartSessionAsync("other", caller.Token).AsTask();
        await store.Entered.Task.WaitAsync(Guard, ct);
        caller.Cancel();
        await store.Canceled.Task.WaitAsync(Guard, ct);
        var cleanup = core.DisposeAsync().AsTask();
        try
        {
            Assert.False(cleanup.IsCompleted);
            Assert.Same(cleanup, core.DisposeAsync().AsTask());
        }
        finally { store.Release.TrySetResult(); }
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => operation.WaitAsync(Guard, ct));
        await cleanup.WaitAsync(Guard, ct);
        Assert.True(store.Exited.Task.IsCompleted);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Disposal_waits_for_the_store_to_exit_after_cancellation(bool save)
    {
        var ct = TestContext.Current.CancellationToken;
        var store = new BlockingStore(save);
        var peer = new GameClientTestTransport();
        var client = new LakonaGameClientLifecycle(new LakonaGameClientOptions(peer, new IntegerSerializer())
            { ReliablePushCursorStore = store }, rpc => rpc.RegisterNotificationHandler<int>(
                new RpcNotificationMethod<int>(42, 2), _ => default));
        Task cleanup;
        await client.ConnectAsync(ct);
        try
        {
            peer.EstablishSession();
            if (save)
            {
                await peer.EstablishedAcknowledged.Task.WaitAsync(Guard, ct);
                peer.Push(42, 2, BitConverter.GetBytes(1), new RpcPushMetadata
                {
                    Type = LakonaInternalCodec.ReliablePushMetadataType,
                    Payload = LakonaInternalCodec.EncodeReliablePushMetadata(Metadata(1))
                });
            }
            await store.Entered.Task.WaitAsync(Guard, ct);
            cleanup = client.DisposeAsync().AsTask();
            await store.Canceled.Task.WaitAsync(Guard, ct);
            Assert.Same(cleanup, client.DisposeAsync().AsTask());
            Assert.False(cleanup.IsCompleted);
        }
        finally { store.Release.TrySetResult(); }
        await cleanup.WaitAsync(Guard, ct);
        Assert.True(store.Exited.Task.IsCompleted);
        Assert.Equal(save, peer.EstablishedAcknowledged.Task.IsCompleted);
        Assert.Equal(1, peer.DisposeCount);
    }

    [Fact]
    public async Task Only_one_automatic_writer_waits_even_during_a_large_burst()
    {
        var ct = TestContext.Current.CancellationToken;
        var store = new BlockingStore(true);
        var inbox = new ReliablePushInbox(store);
        inbox.StartSession("session");
        var generation = await inbox.WaitForSessionAsync("session", ct);
        int admitted = 0;
        var first = inbox.ReceiveCoreAsync(Metadata(1), () => admitted++, ct, generation).AsTask();
        try
        {
            await store.Entered.Task.WaitAsync(Guard, ct);
            for (int i = 2; i <= 4096; i++)
            {
                var next = inbox.ReceiveCoreAsync(Metadata(i), () => admitted++, ct, generation);
                Assert.True(next.IsCompletedSuccessfully);
                Assert.True((await next).Decision.ShouldApply);
            }
            Assert.Equal(4096, admitted);
            Assert.Equal(4096, inbox.LastReceivedSequence);
            Assert.False(first.IsCompleted);
        }
        finally { store.Release.TrySetResult(); }
        await first.WaitAsync(Guard, ct);
        Assert.Equal(new long[] { 1, 4096 }, store.Saves);
    }

    [Fact]
    public async Task A_canceled_automatic_write_cannot_hold_the_writer_slot()
    {
        var ct = TestContext.Current.CancellationToken;
        var store = new BlockingStore(true);
        var inbox = new ReliablePushInbox(store);
        inbox.StartSession("session");
        var generation = await inbox.WaitForSessionAsync("session", ct);
        using var first = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var pending = inbox.ReceiveCoreAsync(Metadata(1), () => { }, first.Token, generation).AsTask();
        await store.Entered.Task.WaitAsync(Guard, ct);
        first.Cancel();
        store.Release.TrySetResult();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending.WaitAsync(Guard, ct));
        await inbox.ReceiveCoreAsync(Metadata(2), () => { }, ct, generation);
        Assert.Equal(new long[] { 1, 2 }, store.Saves);
    }

    [Fact]
    public async Task Canceling_a_queued_writer_cannot_release_another_writers_gate_or_stall_the_next_receipt()
    {
        var ct = TestContext.Current.CancellationToken;
        var store = new BlockingStore(true);
        var inbox = new ReliablePushInbox(store);
        inbox.StartSession("session");
        var generation = await inbox.WaitForSessionAsync("session", ct);
        using var pending = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var first = inbox.ReceiveAsync(Metadata(1), () => { }, ct).AsTask();
        Task<ReliablePushProcessResult> third;
        try
        {
            await store.Entered.Task.WaitAsync(Guard, ct);
            var second = inbox.ReceiveCoreAsync(Metadata(2), () => { }, pending.Token, generation).AsTask();
            pending.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => second.WaitAsync(Guard, ct));
            third = inbox.ReceiveCoreAsync(Metadata(3), () => { }, ct, generation).AsTask();
            Assert.False(third.IsCompleted);
            Assert.Single(store.Saves);
        }
        finally { store.Release.TrySetResult(); }
        await Task.WhenAll(first, third).WaitAsync(Guard, ct);
        Assert.Equal(new long[] { 1, 3 }, store.Saves);
    }

    [Fact]
    public async Task Cancellation_from_storage_without_caller_cancellation_is_a_retryable_write_failure()
    {
        var ct = TestContext.Current.CancellationToken;
        var store = new BlockingStore(true) { CancelFirst = true };
        store.Release.TrySetResult();
        var inbox = new ReliablePushInbox(store);
        inbox.StartSession("session");
        var generation = await inbox.WaitForSessionAsync("session", ct);
        await inbox.ReceiveCoreAsync(Metadata(1), () => { }, ct, generation);
        await inbox.ReceiveCoreAsync(Metadata(2), () => { }, ct, generation);
        Assert.Equal(new long[] { 1, 1, 2 }, store.Saves);
    }

    [Fact]
    public async Task Manual_receipts_still_await_their_own_storage_decision()
    {
        var ct = TestContext.Current.CancellationToken;
        var store = new BlockingStore(true);
        var inbox = new ReliablePushInbox(store);
        inbox.StartSession("session");
        var first = inbox.ReceiveAsync(Metadata(1), () => { }, ct).AsTask();
        var second = inbox.ReceiveAsync(Metadata(2), () => { }, ct).AsTask();
        try { Assert.False(second.IsCompleted); }
        finally { store.Release.TrySetResult(); }
        await Task.WhenAll(first, second).WaitAsync(Guard, ct);
        Assert.Equal(new long[] { 1, 2 }, store.Saves);
    }

    private static ReliablePushMetadata Metadata(long sequence) =>
        new("session", ReliablePushSequence.From(sequence), "test");

    private sealed class BlockingStore(bool save) : IReliablePushCursorStore
    {
        public TaskCompletionSource Entered { get; } = GameClientTestTransport.Signal();
        public TaskCompletionSource Canceled { get; } = GameClientTestTransport.Signal();
        public TaskCompletionSource Release { get; } = GameClientTestTransport.Signal();
        public TaskCompletionSource Exited { get; } = GameClientTestTransport.Signal();
        public List<long> Saves { get; } = [];
        public bool CancelFirst { get; init; }
        public async ValueTask<long> LoadAsync(string sessionId, CancellationToken cancellationToken = default)
        {
            if (!save) await BlockAsync(cancellationToken);
            return 0;
        }
        public async ValueTask SaveAsync(string sessionId, long sequence, CancellationToken cancellationToken = default)
        {
            Saves.Add(sequence);
            if (CancelFirst && Saves.Count == 1) throw new OperationCanceledException("storage timeout");
            if (save) await BlockAsync(cancellationToken);
        }
        private async Task BlockAsync(CancellationToken token)
        {
            using var registration = token.Register(() => Canceled.TrySetResult());
            Entered.TrySetResult();
            try
            {
                await Release.Task.WaitAsync(Guard, TestContext.Current.CancellationToken);
                token.ThrowIfCancellationRequested();
            }
            finally { Exited.TrySetResult(); }
        }
        public ValueTask ClearAsync(string sessionId, CancellationToken cancellationToken = default) => default;
    }
}
