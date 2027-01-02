using Lakona.Game.Abstractions;
using Lakona.Game.Abstractions.Sessions;
using Lakona.Game.Client.Sessions;
using Lakona.Rpc.Client;
using Lakona.Tests;
using Microsoft.Extensions.Logging;
using System.Threading.Channels;
using Xunit;

namespace Lakona.Game.Client.Tests;

public sealed class GameClientConnectionFailureTests
{
    private static readonly TimeSpan Guard = TimeSpan.FromSeconds(5);

    [Theory]
    [InlineData("transport")]
    [InlineData("rejected")]
    [InlineData("expired")]
    public async Task Disconnect_and_state_observers_are_independent_even_when_logging_throws(string mode)
    {
        var ct = TestContext.Current.CancellationToken;
        var first = new GameClientTestTransport();
        var second = new GameClientTestTransport { RecoveryStatus = GameSessionRecoveryStatus.Terminated };
        var peers = new Queue<GameClientTestTransport>([first, second]);
        var scheduler = new ControlledRecoveryScheduler();
        using var logs = new Evidence(true);
        var rpcError = new InvalidOperationException("RPC disconnect");
        var stateError = new InvalidOperationException("RPC state");
        var gameError = new InvalidOperationException("Game disconnect");
        var gameStateError = new InvalidOperationException("Game state");
        var rpcStates = Channel.CreateUnbounded<RpcClientConnectionState>();
        var gameStates = Channel.CreateUnbounded<LakonaGameConnectionState>();
        var rpcEnded = Channel.CreateUnbounded<Exception?>();
        var gameEnded = Channel.CreateUnbounded<Exception?>();
        await using var game = new LakonaGameClientLifecycle(new LakonaGameClientOptions(
            () => peers.Dequeue(), new IntegerSerializer()) { RecoveryScheduler = scheduler, LoggerFactory = logs }, rpc =>
        {
            var runtime = Assert.IsType<RpcClientRuntime>(rpc);
            runtime.ConnectionStateChanged += _ => throw stateError;
            runtime.ConnectionStateChanged += transition => rpcStates.Writer.TryWrite(transition.CurrentState);
            runtime.Disconnected += _ => throw rpcError;
            runtime.Disconnected += error => rpcEnded.Writer.TryWrite(error);
        });
        game.ConnectionStateChanged += _ => throw gameStateError;
        game.ConnectionStateChanged += transition => gameStates.Writer.TryWrite(transition.CurrentState);
        game.Disconnected += _ => throw gameError;
        game.Disconnected += error => gameEnded.Writer.TryWrite(error);
        await game.ConnectAsync(ct);
        if (mode != "transport")
        {
            first.EstablishSession();
            await first.EstablishedAcknowledged.Task.WaitAsync(Guard, ct);
        }
        first.Disconnect();
        if (mode != "transport")
        {
            await scheduler.Waiting.Task.WaitAsync(Guard, ct);
            if (mode == "rejected") scheduler.Step();
            else scheduler.Now += first.ResumeWindow;
        }
        var terminal = await gameEnded.Reader.ReadAsync(ct).AsTask().WaitAsync(Guard, ct);
        if (mode == "rejected") Assert.IsType<GameSessionRecoveryRejectedException>(terminal);
        if (mode == "expired") Assert.IsType<TimeoutException>(terminal);
        Assert.NotNull(await rpcEnded.Reader.ReadAsync(ct).AsTask().WaitAsync(Guard, ct));
        await game.DisposeAsync().AsTask().WaitAsync(Guard, ct);
        Assert.False(gameEnded.Reader.TryRead(out _));
        var states = new List<LakonaGameConnectionState>();
        do { states.Add(await gameStates.Reader.ReadAsync(ct).AsTask().WaitAsync(Guard, ct)); }
        while (states[^1] != LakonaGameConnectionState.Disposed);
        Assert.Contains(LakonaGameConnectionState.Connected, states);
        Assert.Contains(LakonaGameConnectionState.Disconnected, states);
        var connection = new List<RpcClientConnectionState>();
        do { connection.Add(await rpcStates.Reader.ReadAsync(ct).AsTask().WaitAsync(Guard, ct)); }
        while (connection[^1] != RpcClientConnectionState.Disposed);
        Assert.Contains(RpcClientConnectionState.Stopped, connection);
        Assert.Contains(RpcClientConnectionState.Connected, connection);
        foreach (var error in new[] { rpcError, gameError, stateError, gameStateError }) Assert.Contains(error, logs.Errors);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task Connect_reports_the_original_phase_and_error_even_if_disposal_and_logging_fail(
        bool handshake, bool throwOnLog)
    {
        var ct = TestContext.Current.CancellationToken;
        var peer = new GameClientTestTransport
        {
            ConnectError = handshake ? null : new IOException("socket failed"),
            ProtocolVersion = handshake ? 99 : GameClientHello.CurrentProtocolVersion,
            DisposeError = new IOException("cleanup failed"),
            DisposeRelease = GameClientTestTransport.Signal()
        };
        using var logs = new Evidence(throwOnLog);
        await using var client = new LakonaGameClientLifecycle(new LakonaGameClientOptions(peer, new IntegerSerializer())
        {
            LoggerFactory = logs
        });
        var connecting = client.ConnectAsync(ct).AsTask();
        try
        {
            await peer.Disposed.Task.WaitAsync(Guard, ct);
            Assert.False(connecting.IsCompleted);
            Assert.Equal(ClientSessionPhase.ConnectionFailed, client.Snapshot.Phase);
            Assert.Equal(handshake ? ClientConnectionFailureKind.HandshakeFailed : ClientConnectionFailureKind.ConnectFailed,
                client.Snapshot.Failure!.Kind);
        }
        finally { peer.DisposeRelease.TrySetResult(); }
        var error = await Record.ExceptionAsync(() => connecting.WaitAsync(Guard, ct));
        if (handshake) Assert.Contains("protocol version", Assert.IsType<InvalidOperationException>(error).Message);
        else Assert.Same(peer.ConnectError, error);
        Assert.Equal(error!.Message, client.Snapshot.Failure!.Message);
        Assert.Contains(peer.DisposeError, logs.Errors);
        Assert.Equal(1, peer.DisposeCount);
        Assert.Equal(LakonaGameConnectionState.Disposed, client.ConnectionState);
    }

    [Theory]
    [InlineData(GameSessionRecoveryStatus.Terminated, ClientSessionPhase.Terminated)]
    [InlineData(GameSessionRecoveryStatus.StateLost, ClientSessionPhase.StateLost)]
    [InlineData(GameSessionRecoveryStatus.StateRefreshRequired, ClientSessionPhase.RefreshRequired)]
    public async Task Handshake_rejection_is_final_before_a_slow_failing_cleanup(
        GameSessionRecoveryStatus status, ClientSessionPhase phase)
    {
        var ct = TestContext.Current.CancellationToken;
        var first = new GameClientTestTransport();
        var second = new GameClientTestTransport
        {
            RecoveryStatus = status,
            RecoveryReason = "server decision",
            DisposeRelease = GameClientTestTransport.Signal(),
            DisposeError = new IOException("cleanup failed")
        };
        var attempts = 0;
        using var logs = new Evidence(throwOnLog: true);
        var scheduler = new ControlledRecoveryScheduler();
        await using var client = new LakonaGameClientLifecycle(new LakonaGameClientOptions(
            () => ++attempts == 1 ? first : second, new IntegerSerializer())
        {
            LoggerFactory = logs,
            RecoveryScheduler = scheduler
        });
        var ended = Channel.CreateUnbounded<Exception?>();
        client.Disconnected += error => ended.Writer.TryWrite(error);
        await client.ConnectAsync(ct);
        first.EstablishSession();
        await first.EstablishedAcknowledged.Task.WaitAsync(Guard, ct);
        try
        {
            first.Disconnect();
            await scheduler.Waiting.Task.WaitAsync(Guard, ct);
            scheduler.Step();
            await second.Disposed.Task.WaitAsync(Guard, ct);
            Assert.False(second.HeartbeatEntered.Task.IsCompleted);
            scheduler.Now += first.ResumeWindow;
            var failure = Assert.IsType<GameSessionRecoveryRejectedException>(
                await ended.Reader.ReadAsync(ct).AsTask().WaitAsync(Guard, ct));
            Assert.Equal(status, failure.Status);
            Assert.Equal("server decision", failure.Message);
            Assert.Equal(phase, client.Snapshot.Phase);
            Assert.False(client.DisposeAsync().IsCompleted);
        }
        finally { second.DisposeRelease.TrySetResult(); }
        await client.DisposeAsync().AsTask().WaitAsync(Guard, ct);
        Assert.Equal(2, attempts);
        Assert.Equal(1, first.DisposeCount);
        Assert.Equal(1, second.DisposeCount);
        Assert.Contains(second.DisposeError, logs.Errors);
        Assert.False(ended.Reader.TryRead(out _));
    }

    [Fact]
    public async Task Rejection_at_the_deadline_cannot_win_while_the_deadline_watcher_is_asleep()
    {
        var ct = TestContext.Current.CancellationToken;
        var first = new GameClientTestTransport();
        var second = new GameClientTestTransport
        {
            HeartbeatReplyStatus = GameHeartbeatStatus.Terminated,
            HeartbeatRelease = GameClientTestTransport.Signal()
        };
        var peers = new Queue<GameClientTestTransport>([first, second]);
        var scheduler = new ControlledRecoveryScheduler();
        await using var client = new LakonaGameClientLifecycle(new LakonaGameClientOptions(
            () => peers.Dequeue(), new IntegerSerializer()) { RecoveryScheduler = scheduler });
        var ended = Channel.CreateUnbounded<Exception?>();
        client.Disconnected += error => ended.Writer.TryWrite(error);
        await client.ConnectAsync(ct);
        first.EstablishSession();
        await first.EstablishedAcknowledged.Task.WaitAsync(Guard, ct);
        first.Disconnect();
        await scheduler.Waiting.Task.WaitAsync(Guard, ct);
        scheduler.Step();
        await second.HeartbeatEntered.Task.WaitAsync(Guard, ct);
        await scheduler.DeadlineEntries.Reader.ReadAsync(ct).AsTask().WaitAsync(Guard, ct);
        scheduler.ElapseWithoutWaking(first.ResumeWindow);
        second.HeartbeatRelease.TrySetResult();
        Assert.IsType<TimeoutException>(await ended.Reader.ReadAsync(ct).AsTask().WaitAsync(Guard, ct));
        Assert.Equal(ClientSessionPhase.StateLost, client.Snapshot.Phase);
        await client.DisposeAsync().AsTask().WaitAsync(Guard, ct);
        Assert.False(ended.Reader.TryRead(out _));
        Assert.Equal(1, scheduler.DelayCount);
    }

    private sealed class Evidence(bool throwOnLog) : ILoggerFactory, ILogger
    {
        public System.Collections.Concurrent.ConcurrentQueue<Exception> Errors { get; } = new();
        public ILogger CreateLogger(string categoryName) => this;
        public void AddProvider(ILoggerProvider provider) { }
        public void Dispose() { }
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => logLevel == LogLevel.Error;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? error,
            Func<TState, Exception?, string> formatter)
        {
            if (error is not null) Errors.Enqueue(error);
            if (throwOnLog) throw new InvalidOperationException("logger failed");
        }
    }
}
