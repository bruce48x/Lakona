using Lakona.Game.Abstractions;
using Lakona.Game.Abstractions.Sessions;
using Lakona.Game.Client.ReliablePush;
using Lakona.Game.Client.Sessions;
using Lakona.Rpc.Core;
using Lakona.Tests;
using Xunit;

namespace Lakona.Game.Client.Tests;

public sealed class SessionBindingTests
{
    private static readonly TimeSpan Guard = TimeSpan.FromSeconds(5);

    [Fact]
    public async Task Manual_entry_cannot_replace_the_framework_binding_or_reload_its_cursor()
    {
        var ct = TestContext.Current.CancellationToken;
        var store = new Store();
        var peer = new GameClientTestTransport();
        var replacement = new GameClientTestTransport();
        var transports = new Queue<GameClientTestTransport>([peer, replacement]);
        var scheduler = new ControlledRecoveryScheduler();
        await using var client = new LakonaGameClientLifecycle(new LakonaGameClientOptions(
            () => transports.Dequeue(), new IntegerSerializer())
        {
            ReliablePushCursorStore = store, RecoveryScheduler = scheduler
        });
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.StartSessionAsync("other", ct).AsTask());
        await client.ConnectAsync(ct);
        peer.EstablishSession();
        await peer.EstablishedAcknowledged.Task.WaitAsync(Guard, ct);
        await client.StartSessionAsync("session", ct);
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.StartSessionAsync("other", ct).AsTask());
        Assert.Equal(1, store.Loads);
        Assert.Equal("session", client.Snapshot.SessionId);
        Assert.Equal(11, client.Snapshot.LastReliableSequence);
        peer.Disconnect();
        await scheduler.Waiting.Task.WaitAsync(Guard, ct);
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.StartSessionAsync("session", ct).AsTask());
        scheduler.Step();
        await replacement.HandshakeEntered.Task.WaitAsync(Guard, ct);
        Assert.Equal("ticket", replacement.Hello!.ResumeTicket);
        Assert.Equal(11, replacement.Hello.LastReceivedSequence);
        await client.DisposeAsync().AsTask().WaitAsync(Guard, ct);
        await Assert.ThrowsAsync<ObjectDisposedException>(() => client.StartSessionAsync("other", ct).AsTask());
        Assert.Equal(1, store.Loads);
    }

    [Fact]
    public async Task A_manual_client_can_start_once_without_a_cursor_but_cannot_reopen_a_terminated_session()
    {
        var ct = TestContext.Current.CancellationToken;
        var peer = new GameClientTestTransport();
        await using var client = new LakonaGameClientLifecycle(new LakonaGameClientOptions(peer, new IntegerSerializer()));
        await client.ConnectAsync(ct);
        await client.StartSessionAsync("local", ct);
        Assert.Equal(0, client.Snapshot.LastReliableSequence);
        await client.StartSessionAsync("local", ct);
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.StartSessionAsync("other", ct).AsTask());
        peer.Push(GameSessionNotificationRpcIds.ServiceId, GameSessionNotificationRpcIds.TerminatedNotificationId,
            LakonaInternalCodec.EncodeSessionTerminationNotice(
                new SessionTerminationNotice(SessionTerminationReason.Application, "closed")));
        await client.Dispatcher.CallAsync(new RpcMethod<int, int>(42, 1), 7, ct).AsTask().WaitAsync(Guard, ct);
        Assert.Equal(ClientSessionPhase.Terminated, client.Snapshot.Phase);
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.StartSessionAsync("local", ct).AsTask());
        peer.EstablishSession();
        await peer.EstablishedAcknowledged.Task.WaitAsync(Guard, ct);
        Assert.Equal("session", client.Snapshot.SessionId);
        Assert.Equal(ClientSessionPhase.Active, client.Snapshot.Phase);
    }

    [Fact]
    public async Task A_manual_load_cannot_publish_after_disposal_begins()
    {
        var ct = TestContext.Current.CancellationToken;
        var store = new Store { Block = true };
        await using var client = new LakonaGameClientLifecycle(new LakonaGameClientOptions(
            new GameClientTestTransport(), new IntegerSerializer()) { ReliablePushCursorStore = store });
        await client.ConnectAsync(ct);
        var pending = client.StartSessionAsync("other", ct).AsTask();
        await store.Entered.Task.WaitAsync(Guard, ct);
        var disposal = client.DisposeAsync().AsTask();
        store.Release.TrySetResult();
        await Assert.ThrowsAsync<ObjectDisposedException>(() => pending.WaitAsync(Guard, ct));
        await disposal.WaitAsync(Guard, ct);
        Assert.Null(client.Snapshot.SessionId);
        Assert.Equal(0, client.Snapshot.LastReliableSequence);
    }

    [Fact]
    public async Task Termination_while_a_first_manual_load_is_pending_invalidates_the_load()
    {
        var ct = TestContext.Current.CancellationToken;
        var store = new Store { Block = true };
        var peer = new GameClientTestTransport();
        await using var client = new LakonaGameClientLifecycle(new LakonaGameClientOptions(
            peer, new IntegerSerializer()) { ReliablePushCursorStore = store });
        await client.ConnectAsync(ct);
        var pending = client.StartSessionAsync("other", ct).AsTask();
        try
        {
            await store.Entered.Task.WaitAsync(Guard, ct);
            await Assert.ThrowsAsync<InvalidOperationException>(() => client.StartSessionAsync("second", ct).AsTask());
            peer.Push(GameSessionNotificationRpcIds.ServiceId, GameSessionNotificationRpcIds.TerminatedNotificationId,
                LakonaInternalCodec.EncodeSessionTerminationNotice(
                    new SessionTerminationNotice(SessionTerminationReason.Policy, "revoked")));
            await client.Dispatcher.CallAsync(new RpcMethod<int, int>(42, 1), 7, ct).AsTask().WaitAsync(Guard, ct);
        }
        finally { store.Release.TrySetResult(); }
        await Assert.ThrowsAsync<InvalidOperationException>(() => pending.WaitAsync(Guard, ct));
        Assert.Equal(ClientSessionPhase.Terminated, client.Snapshot.Phase);
        Assert.Equal("revoked", client.Snapshot.Termination?.Message);
        Assert.Null(client.Snapshot.SessionId);
        Assert.Equal(1, store.Loads);
    }

    [Fact]
    public async Task Discarding_an_older_manual_read_leaves_the_new_establishment_intact()
    {
        var ct = TestContext.Current.CancellationToken;
        var store = new Store { Block = true };
        await using var core = new LakonaGameClientCore(store);
        var older = core.StartSessionAsync("other", ct).AsTask();
        await store.Entered.Task.WaitAsync(Guard, ct);
        var fresh = core.ApplyGameSessionEstablishedAsync(new GameSessionEstablished
            { SessionId = "session", ResumeTicket = "new" }, ct).AsTask();
        store.Release.TrySetResult();
        await Task.WhenAll(older, fresh).WaitAsync(Guard, ct);
        core.StartSession("session", 999);
        await core.StartSessionAsync("session", ct);
        Assert.Equal(2, store.Loads);
        Assert.Equal("session", core.Snapshot.SessionId);
        Assert.Equal(11, core.Snapshot.LastReliableSequence);
        Assert.Equal("new", core.ResumeTicket);
    }

    [Theory]
    [InlineData("end")]
    [InlineData("terminated")]
    [InlineData("replace")]
    [InlineData("replace-back")]
    [InlineData("dispose")]
    public async Task A_stale_custom_load_never_resets_the_newer_inbox_or_reactivates_a_session(string action)
    {
        var ct = TestContext.Current.CancellationToken;
        var store = new Store { Block = true };
        await using var core = new LakonaGameClientCore(store);
        core.StartSession("first", 3);
        var pending = core.StartSessionAsync("other", ct).AsTask();
        await store.Entered.Task.WaitAsync(Guard, ct);
        Task? disposal = null;
        switch (action)
        {
            case "end": core.EndSession(); break;
            case "terminated": core.ApplySessionTerminationNotice(
                new SessionTerminationNotice(SessionTerminationReason.Policy, "closed")); break;
            case "replace": core.StartSession("next", 77); break;
            case "replace-back": core.EndSession(); core.StartSession("first", 3); break;
            case "dispose": disposal = core.DisposeAsync().AsTask(); break;
        }
        var expected = core.Snapshot;
        store.Release.TrySetResult();
        await pending.WaitAsync(Guard, ct);
        if (disposal is not null) await disposal.WaitAsync(Guard, ct);
        Assert.Equal(expected, core.Snapshot);
        if (action == "dispose")
            Assert.Throws<ObjectDisposedException>(() => core.StartSession("again"));
    }

    [Fact]
    public async Task Framework_binding_uses_one_copy_of_the_establishment_payload_across_storage_io()
    {
        var ct = TestContext.Current.CancellationToken;
        var store = new Store { Block = true };
        await using var core = new LakonaGameClientCore(store);
        var message = new GameSessionEstablished { SessionId = "session", ResumeTicket = "first" };
        var pending = core.ApplyGameSessionEstablishedAsync(message, ct).AsTask();
        await store.Entered.Task.WaitAsync(Guard, ct);
        message.SessionId = "other";
        message.ResumeTicket = "second";
        store.Release.TrySetResult();
        await pending.WaitAsync(Guard, ct);
        Assert.Equal("session", core.Snapshot.SessionId);
        Assert.Equal("first", core.ResumeTicket);
        Assert.Equal(11, core.Snapshot.LastReliableSequence);
        await core.StartSessionAsync("other", ct);
        Assert.Equal("other", core.Snapshot.SessionId);
        Assert.Null(core.ResumeTicket);
        Assert.Equal(22, core.Snapshot.LastReliableSequence);
    }

    [Fact]
    public async Task Concurrent_snapshots_only_return_an_identity_and_cursor_that_were_bound_together()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var core = new LakonaGameClientCore(new Store());
        core.StartSession("session", 11);
        var firstSwitch = GameClientTestTransport.Signal();
        var read = GameClientTestTransport.Signal();
        var writer = Task.Run(async () =>
        {
            for (var i = 0; i < 20_000; i++)
            {
                await core.StartSessionAsync("other", ct);
                if (i == 0)
                {
                    firstSwitch.TrySetResult();
                    await read.Task.WaitAsync(Guard, ct);
                }
                core.StartSession("session", 11);
            }
        }, ct);
        try
        {
            await firstSwitch.Task.WaitAsync(Guard, ct);
            Assert.Equal("other", core.Snapshot.SessionId);
            read.TrySetResult();
            for (var i = 0; i < 80_000; i++)
            {
                var snapshot = core.Snapshot;
                Assert.True(snapshot is { SessionId: "session", LastReliableSequence: 11 }
                    or { SessionId: "other", LastReliableSequence: 22 });
            }
        }
        finally { read.TrySetResult(); await writer.WaitAsync(Guard, ct); }
    }

    private sealed class Store : IReliablePushCursorStore
    {
        public int Loads;
        public bool Block { get; init; }
        public TaskCompletionSource Entered { get; } = GameClientTestTransport.Signal();
        public TaskCompletionSource Release { get; } = GameClientTestTransport.Signal();
        public async ValueTask<long> LoadAsync(string sessionId, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref Loads);
            Entered.TrySetResult();
            if (Block) await Release.Task.WaitAsync(Guard, cancellationToken);
            return sessionId == "session" ? 11 : 22;
        }
        public ValueTask SaveAsync(string sessionId, long sequence, CancellationToken cancellationToken = default) => default;
        public ValueTask ClearAsync(string sessionId, CancellationToken cancellationToken = default) => default;
    }
}
