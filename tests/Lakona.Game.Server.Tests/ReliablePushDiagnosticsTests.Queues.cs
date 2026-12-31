using System.Diagnostics.Metrics;
using Lakona.Game.Server.Sessions;
using Lakona.Rpc.Server;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Lakona.Game.Server.Tests;

public sealed partial class ReliablePushDiagnosticsTests
{
    [Theory]
    [InlineData("warning")]
    [InlineData("level")]
    [InlineData("debug")]
    public async Task Diagnostic_failure_does_not_strand_the_next_same_session_publication(string fault)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(Token);
        deadline.CancelAfter(TimeSpan.FromSeconds(8));
        var entered = new[] { Signal(), Signal() };
        var release = new[] { Signal(), Signal() };
        var attempts = 0;
        var runtime = new ControlledRuntime
        {
            Publish = async ct =>
            {
                var attempt = Interlocked.Increment(ref attempts);
                if (attempt % 2 == 0) return ClientNotificationStatus.Accepted;
                entered[attempt / 2].TrySetResult();
                await release[attempt / 2].Task.WaitAsync(ct);
                if (attempt > 1) return ClientNotificationStatus.Accepted;
                if (fault == "debug") return ClientNotificationStatus.RouteNotFound;
                throw new IOException("delivery failed");
            }
        };
        var key = new GameSessionKey("owner", "session");
        var bytes = checked((int)ClientNotificationSize.RetainedBytes(Command(key)));
        var logger = new FailingQueueLogger(fault);
        await using var router = new ClientNotificationCommandRouter(runtime, TestNotificationProfiles.JsonCommands(),
            logger: logger, capacityPerSession: 2, totalCapacity: 2,
            maximumPendingBytesPerSession: 2 * bytes, maximumPendingBytesPerProcess: 2 * bytes);
        for (var round = 0; round < 2; round++)
        {
            // The second round needs the full item and byte budgets from the first.
            using var first = new RpcResponsePublicationScope("origin");
            Assert.Equal(ClientNotificationStatus.Accepted, router.Enqueue(Command(key)));
            await entered[round].Task.WaitAsync(deadline.Token);
            using var second = new RpcResponsePublicationScope("origin");
            Assert.Equal(ClientNotificationStatus.Accepted, router.Enqueue(Command(key)));
            release[round].TrySetResult();
            if (round == 0)
            {
                var error = await Assert.ThrowsAsync<InvalidOperationException>(() => first.WaitAsync(deadline.Token).AsTask());
                Assert.Contains(fault == "debug" ? "RouteNotFound" : "Failed", error.Message);
            }
            else await first.WaitAsync(deadline.Token);
            await second.WaitAsync(deadline.Token);
            await router.WaitForIdleAsync(key, deadline.Token);
            Assert.Equal(0, router.QueueCount);
        }
        Assert.True(logger.Faulted);
        Assert.Equal(4, attempts);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Failed_capacity_observers_preserve_rejection_and_release_reservations(bool perSession)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(Token);
        deadline.CancelAfter(TimeSpan.FromSeconds(8));
        var entered = Signal();
        var release = Signal();
        var runtime = new ControlledRuntime
        {
            Publish = async ct =>
            {
                entered.TrySetResult();
                await release.Task.WaitAsync(ct);
                return ClientNotificationStatus.Accepted;
            }
        };
        var key = new GameSessionKey("owner", "session");
        var rejected = perSession ? key : new GameSessionKey("other", "session");
        var logger = new FailingQueueLogger("warning");
        using var metrics = new MeterListener();
        var failures = 0;
        metrics.InstrumentPublished = (instrument, listener) =>
        {
            if (instrument.Name == "lakona.game.notification.backpressure") listener.EnableMeasurementEvents(instrument);
        };
        metrics.SetMeasurementEventCallback<long>((_, _, _, _) =>
        {
            Interlocked.Increment(ref failures);
            throw new IOException("metric listener failed");
        });
        metrics.Start();
        await using var router = new ClientNotificationCommandRouter(runtime, TestNotificationProfiles.JsonCommands(),
            logger: logger, capacityPerSession: 1, totalCapacity: 1);
        Assert.Equal(ClientNotificationStatus.Accepted, router.Enqueue(Command(key)));
        await entered.Task.WaitAsync(deadline.Token);
        Assert.Equal(ClientNotificationStatus.Backpressure, router.Enqueue(Command(rejected)));
        Assert.True(logger.Faulted);
        Assert.Equal(1, failures);
        Assert.Equal(1, router.QueueCount);
        release.TrySetResult();
        await router.WaitForIdleAsync(key, deadline.Token);
        Assert.Equal(ClientNotificationStatus.Accepted, router.Enqueue(Command(rejected)));
        await router.WaitForIdleAsync(rejected, deadline.Token);
        Assert.Equal(0, router.QueueCount);
    }

    [Fact]
    public async Task Concurrent_shutdown_joins_the_inflight_delivery_and_settles_pending_publications_even_when_cancel_throws()
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(Token);
        deadline.CancelAfter(TimeSpan.FromSeconds(8));
        var entered = Signal();
        var canceled = Signal();
        var release = Signal();
        var failure = new IOException("delivery cancellation failed");
        var attempts = 0;
        var runtime = new ControlledRuntime
        {
            Publish = async ct =>
            {
                Interlocked.Increment(ref attempts);
                using var registration = ct.Register(() =>
                {
                    canceled.TrySetResult();
                    throw failure;
                });
                entered.TrySetResult();
                await release.Task.WaitAsync(deadline.Token);
                return ClientNotificationStatus.Accepted;
            }
        };
        var key = new GameSessionKey("owner", "session");
        var router = new ClientNotificationCommandRouter(runtime, TestNotificationProfiles.JsonCommands());
        using var first = new RpcResponsePublicationScope("origin");
        Assert.Equal(ClientNotificationStatus.Accepted, router.Enqueue(Command(key)));
        await entered.Task.WaitAsync(deadline.Token);
        using var pending = new RpcResponsePublicationScope("origin");
        Assert.Equal(ClientNotificationStatus.Accepted, router.Enqueue(Command(key)));
        var stop = router.DisposeAsync().AsTask();
        try
        {
            await canceled.Task.WaitAsync(deadline.Token);
            var join = router.DisposeAsync().AsTask();
            Assert.False(stop.IsCompleted);
            Assert.False(join.IsCompleted);
            Assert.Equal(ClientNotificationStatus.Failed, router.Enqueue(Command(key)));
            release.TrySetResult();
            var error = await Assert.ThrowsAsync<AggregateException>(() => stop.WaitAsync(deadline.Token));
            Assert.Same(failure, Assert.Single(error.InnerExceptions));
            Assert.Same(error, await Assert.ThrowsAsync<AggregateException>(() => join.WaitAsync(deadline.Token)));
            await first.WaitAsync(deadline.Token);
            var discarded = await Assert.ThrowsAsync<InvalidOperationException>(() => pending.WaitAsync(deadline.Token).AsTask());
            Assert.Contains("Failed", discarded.Message);
            Assert.Equal(1, attempts);
            Assert.Equal(0, router.QueueCount);
        }
        finally { release.TrySetResult(); }
    }

    [Fact]
    public async Task Send_failure_keeps_its_original_result_if_both_observers_throw()
    {
        using var evidence = new Evidence { FailOnWrite = true };
        var sessions = new InMemoryGameSessionRegistry();
        var key = await StartAsync(sessions, "first");
        var failure = new InvalidOperationException("private data");
        var callback = new Callback { Failure = failure };
        await using var connection = new TestCallbackConnection(sessions, "first", callback);
        var dispatcher = new LocalClientNotificationCommandDispatcher(connection.Resolver, sessions, evidence);

        Assert.Same(failure, await Assert.ThrowsAsync<InvalidOperationException>(() =>
            dispatcher.DispatchGeneratedAsync<Callback, string>(key, 1, 2, "secret", Token).AsTask()));
        Assert.Equal(ClientNotificationStatus.Failed, await dispatcher.DispatchAsync(Command(key), Token));
        Assert.Single(evidence.Logs);
        Assert.Equal(2, evidence.Measurements.Count);
        AssertSafeWarnings(evidence, 1);
    }

    private static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private sealed class FailingQueueLogger(string fault) : ILogger<ClientNotificationCommandRouter>
    {
        public bool Faulted { get; private set; }
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel level)
        {
            if (fault == "level") Fail();
            return true;
        }

        public void Log<TState>(LogLevel level, EventId id, TState state, Exception? error, Func<TState, Exception?, string> formatter)
        {
            if (fault == "debug" && level == LogLevel.Debug || fault == "warning" && level == LogLevel.Warning) Fail();
        }

        private void Fail()
        {
            Faulted = true;
            throw new IOException("log sink failed");
        }
    }
}
