using System.Diagnostics;
using System.Diagnostics.Metrics;
using Lakona.Game.Server.Actors;
using Lakona.Game.Server.Actors.Internal;
using Xunit;

namespace Lakona.Game.Server.Tests.Actors;

public sealed partial class HotfixActorMailboxDispatchTests
{
    private static readonly TimeSpan DiagnosticTimeout = TimeSpan.FromSeconds(5);

    [Theory]
    [InlineData("call.started")]
    [InlineData("message.accepted")]
    [InlineData("message.processed")]
    [InlineData("sample")]
    [InlineData("start")]
    [InlineData("stop")]
    public async Task Listener_faults_cannot_reject_or_strand_an_accepted_call_or_post(string fault)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var fixture = new CallFixture(tell: true, DiagnosticTimeout, capacity: 4);
        await fixture.Catalog.CreateAsync<TestActor>(Id, ct);
        using var listener = new FailingListener(fault);
        var gate = new RecordingGate();
        var running = new CallControl();
        var posted = new CallControl();
        var failed = new CallControl { Fail = true };
        posted.Release.TrySetResult();
        failed.Release.TrySetResult();
        var first = fixture.Call(running, gate, ct);
        Task last;
        Task<bool> drain;
        try
        {
            await running.Entered.Task.WaitAsync(DiagnosticTimeout, ct);
            Assert.Equal(ActorTellResult.Accepted, fixture.Post(posted, gate, ct));
            last = fixture.Call(failed, gate, ct);
            drain = gate.Inner.CloseAndDrainAsync(DiagnosticTimeout, ct).AsTask();
            Assert.False(drain.IsCompleted);
            Assert.Equal(0, gate.Exits);
        }
        finally { running.Release.TrySetResult(); }

        await first.WaitAsync(DiagnosticTimeout, ct);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => last.WaitAsync(DiagnosticTimeout, ct));
        Assert.Equal("Business failure", error.Message);
        Assert.True(await drain);
        Assert.Equal(3, gate.Exits);
        Assert.All(new[] { running, posted, failed }, control =>
        {
            Assert.Equal(1, control.Calls);
            Assert.True(control.Completed);
        });
        Assert.Equal(42, await fixture.Catalog.AskAsync<TestActor, int>(Id, static (_, _) => new(42), ct));
        Assert.True(listener.Attempts >= 2);
    }

    [Theory]
    [InlineData("message.rejected")]
    [InlineData("deadletter.published")]
    public async Task A_listener_cannot_change_mailbox_backpressure_or_delay_gate_release(string fault)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var fixture = new CallFixture(tell: true, DiagnosticTimeout, capacity: 1);
        await fixture.Catalog.CreateAsync<TestActor>(Id, ct);
        using var listener = new FailingListener(fault);
        var gate = new RecordingGate();
        var blocked = new CallControl();
        var call = fixture.Call(blocked, gate, ct);
        try
        {
            await blocked.Entered.Task.WaitAsync(DiagnosticTimeout, ct);
            Assert.Equal(ActorTellResult.MailboxFull, fixture.Post(new CallControl(), gate, ct));
            Assert.Equal(1, listener.Attempts);
            Assert.Equal(1, gate.Exits);
        }
        finally { blocked.Release.TrySetResult(); }
        await call.WaitAsync(DiagnosticTimeout, ct);
        Assert.True(await gate.Inner.CloseAndDrainAsync(DiagnosticTimeout, ct));
        Assert.Equal(2, gate.Exits);
    }

    [Theory]
    [InlineData("sample")]
    [InlineData("start")]
    [InlineData("stop")]
    public void Interrupted_dispatch_tracing_restores_the_previous_activity(string fault)
    {
        using var parent = new Activity("parent").Start();
        using var listener = new FailingListener(fault);
        var work = new ActorWorkItem(static (_, _, _) => default, "probe", CancellationToken.None);
        var entry = new ActorMailboxEntry(work, null, [], parent.Context);
        using (ActorDispatchTrace.Start(entry, typeof(TestActor)))
        {
            if (fault == "stop") Assert.NotSame(parent, Activity.Current);
            else Assert.Same(parent, Activity.Current);
        }
        Assert.Same(parent, Activity.Current);
        Assert.Equal(1, listener.Attempts);
    }

    [Fact]
    public async Task Failing_timeout_and_slow_handlers_preserve_the_wait_outcome_and_execution_lifetime()
    {
        var ct = TestContext.Current.CancellationToken;
        var slow = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var timeouts = 0;
        await using var fixture = new CallFixture(tell: false, TimeSpan.FromMilliseconds(250), configure: options =>
        {
            options.CallTimeoutHandler = _ =>
            {
                Interlocked.Increment(ref timeouts);
                throw new InvalidOperationException("Timeout diagnostic failed.");
            };
            options.SlowMessageThreshold = TimeSpan.FromMilliseconds(1);
            options.SlowMessageHandler = _ =>
            {
                slow.TrySetResult();
                throw new InvalidOperationException("Slow message diagnostic failed.");
            };
        });
        await fixture.Catalog.CreateAsync<TestActor>(Id, ct);
        using var listener = new FailingListener("call.timeout");
        var gate = new RecordingGate();
        var blocked = new CallControl();
        var call = fixture.Call(blocked, gate, ct);
        Task<bool> drain;
        try
        {
            await blocked.Entered.Task.WaitAsync(DiagnosticTimeout, ct);
            await Assert.ThrowsAsync<TimeoutException>(() => call.WaitAsync(DiagnosticTimeout, ct));
            Assert.Equal(1, listener.Attempts);
            Assert.Equal(1, timeouts);
            drain = gate.Inner.CloseAndDrainAsync(DiagnosticTimeout, ct).AsTask();
            Assert.False(drain.IsCompleted);
            Assert.Equal(0, gate.Exits);
        }
        finally { blocked.Release.TrySetResult(); }

        Assert.True(await drain);
        await slow.Task.WaitAsync(DiagnosticTimeout, ct);
        Assert.True(blocked.Completed);
        Assert.Equal(1, gate.Exits);
        Assert.Equal(42, await fixture.Catalog.AskAsync<TestActor, int>(Id, static (_, _) => new(42), ct));
    }

    [Fact]
    public async Task A_terminal_reader_failure_settles_each_accepted_item_and_releases_every_permit()
    {
        var ct = TestContext.Current.CancellationToken;
        var gate = new RecordingGate();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var failure = new IOException("reader failed before dispatch");
        var invocations = 0;
        var broken = false;
        var deadLetters = 0;
        var options = new ActorRuntimeOptions
        {
            DeadLetterHandler = _ => Interlocked.Increment(ref deadLetters)
        };
        var mailbox = new ActorMailbox(Id, typeof(TestActor), 4, null, async _ =>
        {
            Interlocked.Increment(ref invocations);
            entered.TrySetResult();
            await release.Task;
            Volatile.Write(ref broken, true);
            return 42;
        }, () => Volatile.Read(ref broken) ? throw failure : null, static _ => { },
            new ActorRuntimeDiagnosticsPublisher(options), ct);
        mailbox.OpenAdmission();
        var first = Call();
        Task<object?> current;
        Task<object?> queued;
        try
        {
            await entered.Task.WaitAsync(DiagnosticTimeout, ct);
            current = Call();
            queued = Call();
            Assert.Equal(ActorTellResult.Accepted, mailbox.TryPost(Work(), ct));
            Assert.Equal(3, mailbox.GetMetrics().QueuedCount);
        }
        finally { release.TrySetResult(); }

        Assert.Equal(42, await first.WaitAsync(DiagnosticTimeout, ct));
        foreach (var task in new Task[] { current, queued, mailbox.Completion })
            Assert.Same(failure, await Assert.ThrowsAsync<IOException>(() => task.WaitAsync(DiagnosticTimeout, ct)));
        Assert.True(await gate.Inner.CloseAndDrainAsync(DiagnosticTimeout, ct));
        Assert.Equal(4, gate.Exits);
        Assert.Equal(1, invocations);
        Assert.Equal(1, deadLetters);
        Assert.Equal(0, mailbox.GetMetrics().QueuedCount);
        Assert.True(mailbox.IsStopping);

        ActorWorkItem Work()
        {
            Assert.True(gate.TryEnter(out var token));
            return new ActorWorkItem(static (_, _, _) => default, "probe", CancellationToken.None,
                new ActorWorkAdmission(gate, token));
        }

        Task<object?> Call() =>
            mailbox.CallAsync(Work(), DiagnosticTimeout, DiagnosticTimeout, ct).AsTask();
    }

    private sealed class FailingListener : IDisposable
    {
        private readonly MeterListener meter = new();
        private readonly ActivityListener trace;
        private int attempts;
        public int Attempts => Volatile.Read(ref attempts);

        public FailingListener(string target)
        {
            meter.InstrumentPublished = (instrument, listener) =>
            {
                if (instrument.Meter == LakonaActorDiagnostics.Meter
                    && instrument.Name == "lakona.game.actor." + target)
                    listener.EnableMeasurementEvents(instrument);
            };
            meter.SetMeasurementEventCallback<long>((_, _, _, _) => Fail());
            meter.Start();
            trace = new ActivityListener
            {
                ShouldListenTo = static source => source == LakonaActorDiagnostics.ActivitySource,
                Sample = (ref ActivityCreationOptions<ActivityContext> _) =>
                {
                    if (target == "sample") Fail();
                    return ActivitySamplingResult.AllData;
                },
                ActivityStarted = _ => { if (target == "start") Fail(); },
                ActivityStopped = _ => { if (target == "stop") Fail(); }
            };
            ActivitySource.AddActivityListener(trace);
        }

        private void Fail()
        {
            Interlocked.Increment(ref attempts);
            throw new InvalidOperationException("Injected diagnostic failure.");
        }

        public void Dispose()
        {
            trace.Dispose();
            meter.Dispose();
        }
    }
}
