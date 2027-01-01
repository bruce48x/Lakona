using System.Threading.Channels;
using Lakona.Game.Abstractions;
using Lakona.Game.Abstractions.Sessions;
using Lakona.Game.Client.ReliablePush;
using Lakona.Game.Client.Sessions;
using Lakona.Rpc.Client;
using Lakona.Rpc.Core;
using Lakona.Tests;
using Xunit;

namespace Lakona.Game.Client.Tests;

public sealed class ReliablePushCursorRecoveryTests
{
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(5);
    private static readonly RpcNotificationMethod<int> Notification = new(42, 2);

    [Fact]
    public async Task DispatcherRegistrationsPrecedeReplayAndFailedDuplicatesDoNotPoisonRecovery()
    {
        var ct = TestContext.Current.CancellationToken;
        var first = new GameClientTestTransport();
        var release = GameClientTestTransport.Signal();
        var second = new GameClientTestTransport { HeartbeatRelease = release };
        var peers = new Queue<GameClientTestTransport>([first, second]);
        var scheduler = new ControlledRecoveryScheduler();
        await using var client = new LakonaGameClientLifecycle(new LakonaGameClientOptions(
            () => peers.Dequeue(), new IntegerSerializer()) { RecoveryScheduler = scheduler });
        var recovered = GameClientTestTransport.Signal();
        client.ConnectionStateChanged += change =>
        {
            if (change.PreviousState == LakonaGameConnectionState.Reconnecting && change.CurrentState == LakonaGameConnectionState.Connected)
                recovered.TrySetResult();
        };
        var deliveries = Channel.CreateUnbounded<int>();
        ValueTask Receive(int value) { deliveries.Writer.TryWrite(value); return default; }
        client.Dispatcher.RegisterNotificationHandler(Notification, Receive);
        await EstablishAsync(client, first, ct);
        Assert.Throws<InvalidOperationException>(() => client.Dispatcher.RegisterNotificationHandler(Notification, Receive));
        first.Disconnect();
        await scheduler.Waiting.Task.WaitAsync(Deadline, ct);
        scheduler.Step();
        try
        {
            await second.HeartbeatEntered.Task.WaitAsync(Deadline, ct);
            var during = new RpcNotificationMethod<int>(42, 3);
            client.Dispatcher.RegisterNotificationHandler(during, Receive);
            PushReliable(second, 1);
            second.Push(42, 3, BitConverter.GetBytes(3));
            Assert.Equal(1, await ReadAsync(deliveries, ct));
            Assert.Equal(3, await ReadAsync(deliveries, ct));
            Assert.Throws<InvalidOperationException>(() => { _ = client.Dispatcher.CallAsync(new RpcMethod<int, int>(42, 7), 1); });
        }
        finally { release.TrySetResult(); }
        await recovered.Task.WaitAsync(Deadline, ct);
        client.Dispatcher.RegisterNotificationHandler(new RpcNotificationMethod<int>(42, 4), Receive);
        PushReliable(second, 1);
        PushReliable(second, 2);
        second.Push(42, 4, BitConverter.GetBytes(4));
        Assert.Equal([2, 4], await DrainDeliveriesAsync(second, deliveries, ct));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(4)]
    public async Task A_transient_save_failure_retries_the_highest_admitted_sequence_without_another_push(int lastSequence)
    {
        var ct = TestContext.Current.CancellationToken;
        var failFirst = GameClientTestTransport.Signal();
        var retryEntered = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowRetry = GameClientTestTransport.Signal();
        var store = new CursorStore(async (attempt, sequence) =>
        {
            if (attempt == 1)
            {
                await failFirst.Task;
                throw new IOException("Temporary cursor write failure.");
            }
            retryEntered.TrySetResult(sequence);
            await allowRetry.Task;
        });
        var peer = new GameClientTestTransport();
        var deliveries = Channel.CreateUnbounded<int>();
        await using var client = CreateClient(new LakonaGameClientOptions(peer, new IntegerSerializer())
            { ReliablePushCursorStore = store }, deliveries);
        await EstablishAsync(client, peer, ct);
        try
        {
            PushReliable(peer, 1);
            await store.FirstSaveEntered.Task.WaitAsync(Deadline, ct);
            for (var i = 2; i <= lastSequence; i++) PushReliable(peer, i);
            Assert.Equal(Enumerable.Range(1, lastSequence), await DrainDeliveriesAsync(peer, deliveries, ct));
            failFirst.SetResult();

            Assert.Equal(lastSequence, await retryEntered.Task.WaitAsync(Deadline, ct));
            Assert.Equal(0, peer.LegacyPushAcks);
            allowRetry.SetResult();
            Assert.Equal(lastSequence, await ReadAsync(store.Saves, ct));
            Assert.Equal(lastSequence, store.SavedSequence);
            Assert.Empty(await DrainDeliveriesAsync(peer, deliveries, ct));
            Assert.Equal(ClientSessionPhase.Active, client.Snapshot.Phase);
            Assert.Equal(LakonaGameConnectionState.Connected, client.ConnectionState);
        }
        finally
        {
            failFirst.TrySetResult();
            allowRetry.TrySetResult();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Persistent_save_failure_ends_the_connection_with_the_storage_error_and_no_ack(bool duringRecovery)
    {
        var ct = TestContext.Current.CancellationToken;
        var error = new IOException("Cursor storage unavailable.");
        var store = new CursorStore((_, _) => throw error);
        var first = new GameClientTestTransport();
        var releaseHeartbeat = GameClientTestTransport.Signal();
        var second = new GameClientTestTransport { HeartbeatRelease = releaseHeartbeat };
        var peers = new Queue<GameClientTestTransport>([first, second]);
        var scheduler = new ControlledRecoveryScheduler();
        var disconnected = new TaskCompletionSource<Exception?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var terminalEvents = 0;
        await using var client = new LakonaGameClientLifecycle(new LakonaGameClientOptions(() => peers.Dequeue(), new IntegerSerializer())
            { ReliablePushCursorStore = store, RecoveryScheduler = scheduler });
        client.Disconnected += cause =>
        {
            Interlocked.Increment(ref terminalEvents);
            disconnected.TrySetResult(cause);
        };
        await EstablishAsync(client, first, ct);
        var failingPeer = duringRecovery ? second : first;
        try
        {
            if (duringRecovery)
            {
                first.Disconnect();
                await scheduler.Waiting.Task.WaitAsync(Deadline, ct);
                scheduler.Step();
                await second.HeartbeatEntered.Task.WaitAsync(Deadline, ct);
                Assert.Equal(LakonaGameConnectionState.Reconnecting, client.ConnectionState);
            }
            PushReliable(failingPeer, 1);

            Assert.Same(error, await disconnected.Task.WaitAsync(Deadline, ct));
            releaseHeartbeat.TrySetResult();
            await failingPeer.Disposed.Task.WaitAsync(Deadline, ct);
            Assert.Equal(1, terminalEvents);
            Assert.Equal(LakonaGameConnectionState.Disconnected, client.ConnectionState);
            Assert.Equal(ClientSessionPhase.ConnectionFailed, client.Snapshot.Phase);
            Assert.Equal(ClientConnectionFailureKind.ReliablePushCursorSaveFailed, client.Snapshot.Failure!.Kind);
            Assert.Contains(error.Message, client.Snapshot.Failure.Message);
            Assert.Throws<InvalidOperationException>(client.EnsureApiReady);
            Assert.Equal(3, store.Attempts);
            Assert.Equal(0, store.SavedSequence);
            Assert.Equal(0, failingPeer.LegacyPushAcks);
        }
        finally { releaseHeartbeat.TrySetResult(); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Replay_after_reconnect_skips_admitted_callbacks_and_reports_the_in_memory_cursor(bool retireDuringLastAttempt)
    {
        var ct = TestContext.Current.CancellationToken;
        var oldSaveEntered = GameClientTestTransport.Signal();
        var releaseOldSave = GameClientTestTransport.Signal();
        var newSaveEntered = GameClientTestTransport.Signal();
        var releaseNewSave = GameClientTestTransport.Signal();
        var store = new CursorStore(async (attempt, _) =>
        {
            var lastOldAttempt = retireDuringLastAttempt ? 3 : 1;
            if (attempt < lastOldAttempt) throw new IOException("Temporary old connection save failure.");
            if (attempt == lastOldAttempt)
            {
                oldSaveEntered.TrySetResult();
                // The store ignores cancellation and finishes after its connection is gone.
                await releaseOldSave.Task;
                if (retireDuringLastAttempt) throw new IOException("Retired connection's final write failed.");
                return;
            }
            newSaveEntered.TrySetResult();
            await releaseNewSave.Task;
        });
        var first = new GameClientTestTransport();
        var second = new GameClientTestTransport();
        var peers = new Queue<GameClientTestTransport>([first, second]);
        var scheduler = new ControlledRecoveryScheduler();
        var deliveries = Channel.CreateUnbounded<int>();
        await using var client = CreateClient(new LakonaGameClientOptions(() => peers.Dequeue(), new IntegerSerializer())
            { ReliablePushCursorStore = store, RecoveryScheduler = scheduler }, deliveries);
        var recovered = GameClientTestTransport.Signal();
        var terminalEvents = 0;
        client.Disconnected += _ => Interlocked.Increment(ref terminalEvents);
        client.ConnectionStateChanged += change =>
        {
            if (change.PreviousState == LakonaGameConnectionState.Reconnecting && change.CurrentState == LakonaGameConnectionState.Connected)
                recovered.TrySetResult();
        };
        await EstablishAsync(client, first, ct);
        try
        {
            PushReliable(first, 1);
            await oldSaveEntered.Task.WaitAsync(Deadline, ct);
            Assert.Equal(new[] { 1 }, await DrainDeliveriesAsync(first, deliveries, ct));
            first.Disconnect();
            await scheduler.Waiting.Task.WaitAsync(Deadline, ct);
            scheduler.Step();
            await recovered.Task.WaitAsync(Deadline, ct);
            Assert.Equal("ticket", second.Hello!.ResumeTicket);
            Assert.Equal(1, second.Hello.LastReceivedSequence);
            PushReliable(second, 1);
            PushReliable(second, 2);
            Assert.Equal(new[] { 2 }, await DrainDeliveriesAsync(second, deliveries, ct));
            releaseOldSave.SetResult();

            await newSaveEntered.Task.WaitAsync(Deadline, ct);
            Assert.Equal(0, first.LegacyPushAcks);
            Assert.Equal(0, second.LegacyPushAcks);
            releaseNewSave.SetResult();
            var saved = await ReadAsync(store.Saves, ct);
            if (saved == 1) saved = await ReadAsync(store.Saves, ct);
            Assert.Equal(2, saved);
            Assert.Equal(2, store.SavedSequence);
            Assert.Equal(0, first.LegacyPushAcks);
            Assert.Empty(await DrainDeliveriesAsync(second, deliveries, ct));
            Assert.Equal(0, terminalEvents);
            Assert.Equal(ClientSessionPhase.Active, client.Snapshot.Phase);
            Assert.Equal(LakonaGameConnectionState.Connected, client.ConnectionState);
        }
        finally
        {
            releaseOldSave.TrySetResult();
            releaseNewSave.TrySetResult();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_live_sequence_gap_or_unavailable_replay_ends_the_connection_and_requires_refresh(bool onRecovery)
    {
        var ct = TestContext.Current.CancellationToken;
        var first = new GameClientTestTransport();
        var second = new GameClientTestTransport { HeartbeatReplyStatus = GameHeartbeatStatus.StateRefreshRequired };
        var peers = new Queue<GameClientTestTransport>([first, second]);
        var scheduler = new ControlledRecoveryScheduler();
        var deliveries = Channel.CreateUnbounded<int>();
        await using var client = CreateClient(new LakonaGameClientOptions(() => peers.Dequeue(), new IntegerSerializer())
            { RecoveryScheduler = scheduler }, deliveries);
        var terminal = new TaskCompletionSource<Exception?>(TaskCreationOptions.RunContinuationsAsynchronously);
        client.Disconnected += error => terminal.TrySetResult(error);
        await EstablishAsync(client, first, ct);
        PushReliable(first, 1);
        Assert.Equal(1, await ReadAsync(deliveries, ct));
        if (onRecovery)
        {
            first.Disconnect();
            await scheduler.Waiting.Task.WaitAsync(Deadline, ct);
            scheduler.Step();
        }
        else PushReliable(first, 3);

        var rejection = Assert.IsType<GameSessionRecoveryRejectedException>(await terminal.Task.WaitAsync(Deadline, ct));
        Assert.Equal(GameSessionRecoveryStatus.StateRefreshRequired, rejection.Status);
        Assert.Equal(ClientSessionPhase.RefreshRequired, client.Snapshot.Phase);
        Assert.Equal(LakonaGameConnectionState.Disconnected, client.ConnectionState);
        Assert.Equal(1, client.Snapshot.LastReliableSequence);
        Assert.False(deliveries.Reader.TryPeek(out _));
        Assert.Equal(onRecovery, second.HeartbeatEntered.Task.IsCompleted);
        Assert.Throws<InvalidOperationException>(client.EnsureApiReady);
    }

    [Fact]
    public async Task Manual_receipt_reports_cursor_failure_while_the_business_callback_is_still_running()
    {
        var ct = TestContext.Current.CancellationToken;
        var error = new IOException("Manual cursor unavailable.");
        var store = new CursorStore((_, _) => throw error);
        await using var core = new LakonaGameClientCore(store);
        core.StartSession("session");
        var callbackEntered = GameClientTestTransport.Signal();
        var releaseCallback = GameClientTestTransport.Signal();
        var processing = core.ProcessReliablePushAsync(ReliablePushSequence.From(1), 1,
            (_, _) =>
            {
                callbackEntered.TrySetResult();
                return new ValueTask(releaseCallback.Task);
            }, ct).AsTask();
        try
        {
            await callbackEntered.Task.WaitAsync(Deadline, ct);
            await WaitForCursorFailureAsync(core, ct);
            Assert.False(processing.IsCompleted);
        }
        finally { releaseCallback.TrySetResult(); }
        var thrown = await Assert.ThrowsAsync<IOException>(() => processing.WaitAsync(Deadline, ct));
        Assert.Same(error, thrown);
        Assert.Equal(3, store.Attempts);
    }

    [Fact]
    public async Task A_terminal_bound_core_drops_reliable_frames_without_blocking_ordinary_rpc_responses()
    {
        var ct = TestContext.Current.CancellationToken;
        var store = new CursorStore((_, _) => throw new IOException("Bound cursor unavailable."));
        await using var core = new LakonaGameClientCore(store);
        core.StartSession("session");
        var peer = new GameClientTestTransport();
        await using var rpc = new RpcClientRuntime(peer, new IntegerSerializer());
        core.BindReliablePush(rpc);
        var deliveries = Channel.CreateUnbounded<int>();
        rpc.RegisterNotificationHandler<int>(Notification, value =>
        {
            deliveries.Writer.TryWrite(value);
            return default;
        });
        await rpc.StartAsync(ct);
        PushReliable(peer, 1);
        await WaitForCursorFailureAsync(core, ct);

        PushReliable(peer, 2);
        var echo = await rpc.CallAsync(new RpcMethod<int, int>(42, 1), 17, ct).AsTask().WaitAsync(Deadline, ct);
        Assert.Equal(17, echo);
        Assert.Equal(new[] { 1 }, await DrainDeliveriesAsync(peer, deliveries, ct));
        Assert.Equal(3, store.Attempts);
        Assert.Equal(0, peer.LegacyPushAcks);
    }

    private static async Task WaitForCursorFailureAsync(LakonaGameClientCore core, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(Deadline);
        while (core.Snapshot.Phase != ClientSessionPhase.ConnectionFailed)
            await Task.Delay(TimeSpan.FromMilliseconds(10), timeout.Token);
        Assert.Equal(ClientConnectionFailureKind.ReliablePushCursorSaveFailed, core.Snapshot.Failure!.Kind);
    }

    private static LakonaGameClientLifecycle CreateClient(LakonaGameClientOptions options, Channel<int> deliveries) =>
        new(options, rpc => rpc.RegisterNotificationHandler<int>(Notification, value =>
        {
            deliveries.Writer.TryWrite(value);
            return default;
        }));

    private static async Task EstablishAsync(LakonaGameClientLifecycle client, GameClientTestTransport peer, CancellationToken ct)
    {
        await client.ConnectAsync(ct);
        peer.EstablishSession();
        await peer.EstablishedAcknowledged.Task.WaitAsync(Deadline, ct);
    }

    private static void PushReliable(GameClientTestTransport peer, int sequence) =>
        peer.Push(Notification.ServiceId, Notification.MethodId, BitConverter.GetBytes(sequence), new RpcPushMetadata
        {
            Type = LakonaInternalCodec.ReliablePushMetadataType,
            Payload = LakonaInternalCodec.EncodeReliablePushMetadata(
                new ReliablePushMetadata("session", ReliablePushSequence.From(sequence), "test"))
        });

    private static async Task<List<int>> DrainDeliveriesAsync(GameClientTestTransport peer, Channel<int> deliveries, CancellationToken ct)
    {
        // An ordinary notification sent after the reliable frames is an ordered dispatch barrier.
        peer.Push(Notification.ServiceId, Notification.MethodId, BitConverter.GetBytes(0));
        var values = new List<int>();
        while (true)
        {
            var value = await ReadAsync(deliveries, ct);
            if (value == 0) return values;
            values.Add(value);
        }
    }

    private static Task<T> ReadAsync<T>(Channel<T> channel, CancellationToken ct) =>
        channel.Reader.ReadAsync(ct).AsTask().WaitAsync(Deadline, ct);

    private sealed class CursorStore(Func<int, long, ValueTask> save) : IReliablePushCursorStore
    {
        private int _attempts;
        private long _savedSequence;
        public Channel<long> Saves { get; } = Channel.CreateUnbounded<long>();
        public TaskCompletionSource FirstSaveEntered { get; } = GameClientTestTransport.Signal();
        public int Attempts => Volatile.Read(ref _attempts);
        public long SavedSequence => Volatile.Read(ref _savedSequence);

        public ValueTask<long> LoadAsync(string sessionId, CancellationToken cancellationToken = default) => new(SavedSequence);

        public async ValueTask SaveAsync(string sessionId, long sequence, CancellationToken cancellationToken = default)
        {
            var attempt = Interlocked.Increment(ref _attempts);
            FirstSaveEntered.TrySetResult();
            await save(attempt, sequence);
            Volatile.Write(ref _savedSequence, sequence);
            Saves.Writer.TryWrite(sequence);
        }

        public ValueTask ClearAsync(string sessionId, CancellationToken cancellationToken = default) => default;
    }
}
