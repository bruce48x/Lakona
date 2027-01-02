using Lakona.Rpc.Client;
using Lakona.Rpc.Core;
using Lakona.Tests;
using Xunit;

namespace Lakona.Game.Client.Tests;

public sealed class SingleThreadClientTests
{
    [Fact]
    public async Task Late_registration_uses_the_original_player_loop_instant()
    {
        using var loop = new PlayerLoop();
        var options = new LakonaGameClientOptions(new GameClientTestTransport { Scheduler = loop.Scheduler }, new IntegerSerializer());
        var scheduler = Assert.IsAssignableFrom<IGameSessionDeadlineScheduler>(options.RecoveryScheduler);
        var ct = TestContext.Current.CancellationToken;
        var due = scheduler.GetUtcNow() + TimeSpan.FromSeconds(5);
        loop.Advance(4);
        var pending = scheduler.DelayUntilAsync(due, GameSessionRecoveryWaitKind.Deadline, ct);
        Assert.False(pending.IsCompleted);
        loop.Advance(1);
        Assert.True(pending.IsCompletedSuccessfully);
        await pending;
        var late = scheduler.DelayUntilAsync(due, GameSessionRecoveryWaitKind.Retry, ct);
        Assert.True(late.IsCompletedSuccessfully);
        await late;
    }

    [Fact]
    public async Task Utc_deadlines_complete_when_past_and_cancel_even_beyond_the_native_timer_limit()
    {
        var scheduler = new GameSessionRecoveryScheduler();
        var ct = TestContext.Current.CancellationToken;
        var past = scheduler.DelayUntilAsync(DateTimeOffset.UnixEpoch, GameSessionRecoveryWaitKind.Deadline, ct);
        Assert.True(past.IsCompletedSuccessfully);
        await past;
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var longWait = scheduler.DelayUntilAsync(DateTimeOffset.MaxValue, GameSessionRecoveryWaitKind.Deadline, stop.Token).AsTask();
        Assert.False(longWait.IsCompleted);
        await stop.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => longWait.WaitAsync(TimeSpan.FromSeconds(5), ct));
    }

    [Fact]
    public async Task Faulting_deadline_still_cancels_the_second_connection_on_the_same_tick()
    {
        using var loop = new PlayerLoop();
        var first = new GameClientTestTransport
        {
            Scheduler = loop.Scheduler, ConnectRelease = new TaskCompletionSource(),
            IgnoreConnectCancellation = true, ConnectCancellationError = new IOException("callback")
        };
        var second = new GameClientTestTransport
        {
            Scheduler = loop.Scheduler, ConnectRelease = new TaskCompletionSource(), IgnoreConnectCancellation = true
        };
        var a = new LakonaGameClientLifecycle(new LakonaGameClientOptions(first, new IntegerSerializer()));
        var b = new LakonaGameClientLifecycle(new LakonaGameClientOptions(second, new IntegerSerializer()));
        var connectingA = a.ConnectAsync(TestContext.Current.CancellationToken).AsTask();
        var connectingB = b.ConnectAsync(TestContext.Current.CancellationToken).AsTask();
        loop.Drain();
        var error = Assert.Throws<AggregateException>(() => loop.Advance(9));
        Assert.Contains(first.ConnectCancellationError, error.Flatten().InnerExceptions);
        Assert.True(second.ConnectCanceled.Task.IsCompleted);
        first.ConnectRelease.TrySetResult();
        second.ConnectRelease.TrySetResult();
        loop.Drain();
        Assert.True(connectingA.IsCompleted && connectingB.IsCompleted);
        await Assert.ThrowsAsync<TimeoutException>(() => connectingA);
        await Assert.ThrowsAsync<TimeoutException>(() => connectingB);
        Assert.Equal(1, first.DisposeCount);
        Assert.Equal(1, second.DisposeCount);
        loop.Advance(9);
    }

    [Fact]
    public void Deadline_failures_preserve_reentrant_removal_and_registration()
    {
        using var loop = new PlayerLoop();
        using var a = new CancellationTokenSource();
        using var b = new CancellationTokenSource();
        using var c = new CancellationTokenSource();
        using var d = new CancellationTokenSource();
        using var first = loop.Scheduler.CancelAfter(a, TimeSpan.FromSeconds(1));
        using var removed = loop.Scheduler.CancelAfter(b, TimeSpan.FromSeconds(1));
        using var third = loop.Scheduler.CancelAfter(c, TimeSpan.FromSeconds(1));
        var order = new List<int>();
        using var one = a.Token.Register(() =>
        {
            order.Add(1);
            removed!.Dispose();
            loop.Scheduler.CancelAfter(d, TimeSpan.Zero);
            throw new IOException("first");
        });
        using var three = c.Token.Register(() => { order.Add(3); throw new IOException("third"); });
        using var four = d.Token.Register(() => order.Add(4));
        var error = Assert.Throws<AggregateException>(() => loop.Advance(5));
        Assert.Equal(new[] { 1, 3, 4 }, order);
        Assert.False(b.IsCancellationRequested);
        Assert.Equal(new[] { "first", "third" }, error.Flatten().InnerExceptions.Select(e => e.Message));
        loop.Advance(1);
        Assert.Equal(3, order.Count);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Connect_and_hello_share_one_deadline(bool blockHello)
    {
        using var loop = new PlayerLoop();
        var peer = new GameClientTestTransport
        {
            Scheduler = loop.Scheduler,
            ConnectRelease = new TaskCompletionSource(),
            HandshakeRelease = new TaskCompletionSource()
        };
        var options = new LakonaGameClientOptions(peer, new IntegerSerializer());
        var game = new LakonaGameClientLifecycle(options);
        Assert.Equal(TimeSpan.FromSeconds(8), options.ConnectTimeout);
        var connecting = game.ConnectAsync(TestContext.Current.CancellationToken).AsTask();
        loop.Advance(6);
        if (blockHello)
        {
            peer.ConnectRelease.TrySetResult();
            loop.Drain();
            Assert.True(peer.HandshakeEntered.Task.IsCompleted);
        }
        Assert.False(connecting.IsCompleted);
        loop.Advance(2);
        Assert.True(connecting.IsCompleted);
        await Assert.ThrowsAsync<TimeoutException>(() => connecting);
        Assert.Equal(1, peer.DisposeCount);
        Assert.Equal(LakonaGameConnectionState.Disposed, game.ConnectionState);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Peer_loss_or_missing_heartbeat_resumes_the_held_dispatcher(bool dropHeartbeat)
    {
        using var loop = new PlayerLoop();
        var peer = new GameClientTestTransport
        {
            Scheduler = loop.Scheduler,
            HeartbeatInterval = TimeSpan.FromSeconds(1),
            HeartbeatTimeout = TimeSpan.FromSeconds(2),
            SuppressHeartbeatReplies = dropHeartbeat
        };
        var replacement = new GameClientTestTransport { Scheduler = loop.Scheduler };
        var attempts = 0;
        var options = new LakonaGameClientOptions(() => ++attempts == 1 ? peer : replacement, new IntegerSerializer());
        // The scripted peer speaks plain frames. Check wrapper propagation separately.
        var wrapped = new TransformingTransport(peer, new TransportSecurityConfig { EnableCompression = true });
        Assert.Same(loop.Scheduler, RpcClientScheduler.For(wrapped));
        var game = new LakonaGameClientLifecycle(options);
        var states = new List<LakonaGameConnectionState>();
        game.ConnectionStateChanged += c => states.Add(c.CurrentState);
        var connecting = game.ConnectAsync(TestContext.Current.CancellationToken);
        Assert.False(connecting.IsCompleted);
        loop.Drain();
        Assert.True(connecting.IsCompleted);
        await connecting;
        var held = game.Dispatcher;
        peer.EstablishSession();
        loop.Drain();
        Assert.True(peer.EstablishedAcknowledged.Task.IsCompleted);
        loop.Advance(1);
        Assert.True(peer.HeartbeatEntered.Task.IsCompleted);
        if (dropHeartbeat) loop.Advance(2);
        else { peer.Disconnect(); loop.Drain(); }
        Assert.Equal(LakonaGameConnectionState.Reconnecting, game.ConnectionState);
        Assert.Equal(1, attempts);
        loop.Advance(1);
        Assert.Equal(2, attempts);
        Assert.Equal("ticket", replacement.Hello?.ResumeTicket);
        Assert.True(replacement.HeartbeatEntered.Task.IsCompleted);
        Assert.Equal(LakonaGameConnectionState.Connected, game.ConnectionState);
        var reply = held.CallAsync(new RpcMethod<int, int>(42, 1), 72, TestContext.Current.CancellationToken);
        loop.Drain();
        Assert.True(reply.IsCompleted);
        Assert.Equal(72, await reply);
        var disposal = game.DisposeAsync();
        loop.Drain();
        Assert.True(disposal.IsCompleted);
        await disposal;
        loop.Advance(120);
        Assert.Equal(1, peer.DisposeCount);
        Assert.Equal(1, replacement.DisposeCount);
        Assert.Equal(2, attempts);
        Assert.Equal(new[] { LakonaGameConnectionState.Connecting, LakonaGameConnectionState.Connected,
            LakonaGameConnectionState.Reconnecting, LakonaGameConnectionState.Connected, LakonaGameConnectionState.Disposed }, states);
    }

    [Fact]
    public async Task Recovery_deadline_cancels_stalled_replacement_and_never_resurrects_it()
    {
        using var loop = new PlayerLoop();
        var peer = new GameClientTestTransport { Scheduler = loop.Scheduler, ResumeWindow = TimeSpan.FromSeconds(3) };
        var stalled = new GameClientTestTransport { Scheduler = loop.Scheduler, ConnectRelease = new TaskCompletionSource() };
        int attempts = 0;
        var game = new LakonaGameClientLifecycle(new LakonaGameClientOptions(
            () => ++attempts == 1 ? peer : stalled, new IntegerSerializer()));
        Exception? terminal = null;
        game.Disconnected += error => terminal = error;
        var connecting = game.ConnectAsync(TestContext.Current.CancellationToken);
        loop.Drain();
        Assert.True(connecting.IsCompleted);
        await connecting;
        peer.EstablishSession();
        loop.Drain();
        Assert.True(peer.EstablishedAcknowledged.Task.IsCompleted);
        peer.Disconnect();
        loop.Drain();
        loop.Advance(1);
        Assert.True(stalled.ConnectEntered.Task.IsCompleted);
        loop.Advance(2);
        Assert.IsType<TimeoutException>(terminal);
        Assert.Equal(LakonaGameConnectionState.Disconnected, game.ConnectionState);
        Assert.Equal(1, stalled.DisposeCount);
        Assert.False(stalled.ConnectRelease.Task.IsCompleted);
        stalled.ConnectRelease.TrySetResult();
        loop.Advance(60);
        Assert.Equal(2, attempts);
        Assert.Equal(1, stalled.DisposeCount);
        var disposal = game.DisposeAsync();
        loop.Drain();
        Assert.True(disposal.IsCompleted);
        await disposal;
    }

    [Fact]
    public async Task Awaited_response_enters_between_coalesced_pushes()
    {
        using var loop = new PlayerLoop();
        var peer = new GameClientTestTransport { Scheduler = loop.Scheduler };
        var rpc = new RpcClientRuntime(peer, new IntegerSerializer());
        var order = new List<int>();
        rpc.RegisterRawNotificationHandler(42, 2, payload =>
        {
            order.Add(payload.Span[0]);
            return default;
        });
        await rpc.StartAsync(TestContext.Current.CancellationToken);
        loop.Drain();
        async Task SendAsync() => order.Add(await rpc.CallAsync(
            new RpcMethod<int, int>(42, 1), 2, TestContext.Current.CancellationToken));
        peer.Push(42, 2, [1]);
        var call = SendAsync();
        peer.Push(42, 2, [3]);
        loop.Drain();
        Assert.True(call.IsCompleted);
        await call;
        Assert.Equal(new[] { 1, 2, 3 }, order);
        var disposal = rpc.DisposeAsync();
        loop.Drain();
        Assert.True(disposal.IsCompleted);
        await disposal;
    }

    [Fact]
    public async Task Standalone_keepalive_sends_one_probe_and_stops_on_its_deadline()
    {
        using var loop = new PlayerLoop();
        var peer = new GameClientTestTransport { Scheduler = loop.Scheduler };
        var rpc = new RpcClientRuntime(peer, new IntegerSerializer(), new RpcKeepAliveOptions
        {
            Enabled = true, Interval = TimeSpan.FromSeconds(2), Timeout = TimeSpan.FromSeconds(4)
        });
        Exception? terminal = null;
        rpc.Disconnected += error => terminal = error;
        await rpc.StartAsync(TestContext.Current.CancellationToken);
        loop.Drain();
        loop.Advance(1);
        Assert.Equal(0, peer.PingCount);
        loop.Advance(1);
        Assert.Equal(1, peer.PingCount);
        loop.Advance(2);
        Assert.Equal(1, peer.PingCount);
        Assert.Null(terminal);
        loop.Advance(2);
        Assert.IsType<TimeoutException>(terminal);
        Assert.Equal(RpcClientConnectionState.Stopped, rpc.ConnectionState);
        var disposal = rpc.DisposeAsync();
        loop.Drain();
        Assert.True(disposal.IsCompleted);
        await disposal;
    }

    [Fact]
    public async Task A_long_player_pause_preserves_the_full_heartbeat_interval()
    {
        using var loop = new PlayerLoop();
        var duration = TimeSpan.FromDays(60);
        var peer = new GameClientTestTransport
        {
            Scheduler = loop.Scheduler, HeartbeatInterval = duration, HeartbeatTimeout = duration, ResumeWindow = duration
        };
        var game = new LakonaGameClientLifecycle(new LakonaGameClientOptions(peer, new IntegerSerializer()));
        var connecting = game.ConnectAsync(TestContext.Current.CancellationToken);
        loop.Drain();
        Assert.True(connecting.IsCompleted);
        await connecting;
        Assert.Equal(duration, game.SessionResumeWindow);
        loop.Advance((int)duration.TotalSeconds - 1);
        Assert.False(peer.HeartbeatEntered.Task.IsCompleted);
        loop.Advance(1);
        Assert.True(peer.HeartbeatEntered.Task.IsCompleted);
        var cleanup = game.DisposeAsync();
        loop.Drain();
        Assert.True(cleanup.IsCompleted);
        await cleanup;
    }

    [Fact]
    public async Task Disposal_during_hello_joins_the_attempt_and_disarms_its_deadline()
    {
        using var loop = new PlayerLoop();
        var peer = new GameClientTestTransport { Scheduler = loop.Scheduler, HandshakeRelease = new TaskCompletionSource() };
        var game = new LakonaGameClientLifecycle(new LakonaGameClientOptions(peer, new IntegerSerializer()));
        var starting = game.ConnectAsync(TestContext.Current.CancellationToken).AsTask();
        loop.Drain();
        Assert.True(peer.HandshakeEntered.Task.IsCompleted);
        var disposing = game.DisposeAsync();
        loop.Drain();
        Assert.True(disposing.IsCompleted);
        await disposing;
        Assert.True(starting.IsCompleted);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => starting);
        loop.Advance(20);
        Assert.Equal(1, peer.DisposeCount);
    }

    [Fact]
    public void Native_transport_ignores_the_presence_of_a_main_thread_context()
    {
        using var loop = new PlayerLoop();
        var native = new GameClientTestTransport();
        Assert.False(RpcClientScheduler.For(native).IsSingleThreaded);
        Assert.Equal(Timeout.InfiniteTimeSpan, new RpcClientOptions(native, new IntegerSerializer()).ConnectTimeout);
        Assert.Equal(Timeout.InfiniteTimeSpan, new LakonaGameClientOptions(native, new IntegerSerializer()).ConnectTimeout);
    }

    // No waits, sleeps or worker polling. Each operation must progress using only the
    // callbacks queued on this context and an explicitly advanced monotonic clock.
    private sealed class PlayerLoop : SynchronizationContext, IDisposable
    {
        private readonly SynchronizationContext? _previous = Current;
        private readonly System.Collections.Concurrent.ConcurrentQueue<(SendOrPostCallback Callback, object? State)> _queue = new();
        private volatile bool _postedByWorker;
        private readonly int _owner = Environment.CurrentManagedThreadId;
        private TimeSpan _elapsed;
        internal RpcClientScheduler Scheduler { get; }

        public PlayerLoop()
        {
            Scheduler = new RpcClientScheduler(this, () => _elapsed);
            SetSynchronizationContext(this);
        }

        public override void Post(SendOrPostCallback d, object? state)
        {
            if (_owner != Environment.CurrentManagedThreadId) _postedByWorker = true;
            _queue.Enqueue((d, state));
        }

        public void Advance(int seconds)
        {
            _elapsed += TimeSpan.FromSeconds(seconds);
            Scheduler.Tick();
            Drain();
        }

        public void Drain()
        {
            int budget = 1024;
            while (_queue.TryDequeue(out var item))
            {
                Assert.True(--budget > 0);
                item.Callback(item.State);
            }
        }

        public void Dispose()
        {
            SetSynchronizationContext(_previous);
            Assert.False(_postedByWorker, "The client posted work from a background thread.");
        }
    }
}
