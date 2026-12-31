using Lakona.Game.Server.Actors;
using Lakona.Game.Server.Hotfix.Timers;
using Xunit;

namespace Lakona.Game.Server.Tests;

public sealed partial class ActorTimerTests
{
    [Theory]
    [InlineData(1, "success")]
    [InlineData(4, "success")]
    [InlineData(1, "failure")]
    [InlineData(4, "failure")]
    [InlineData(1, "cancel")]
    [InlineData(4, "cancel")]
    public async Task Ticks_during_startup_wait_outside_the_mailbox_for_the_exact_activation(
        int capacity, string outcome)
    {
        var observer = new ContractObserver();
        var lifecycle = new TimerStartup();
        await using var fixture = new Fixture(mailboxCapacity: capacity, observer: observer, lifecycle: lifecycle);
        var registered = new TaskCompletionSource<TimerActor>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = Signal();
        var key = $"startup/{capacity}/{outcome}";
        var id = ActorId.From(key);
        TimerId timer = default;
        var states = new List<ActorActivationState>();
        fixture.Probe.OnTick = (_, _) =>
        {
            states.Add(fixture.Catalog.GetActivationState(id));
            return default;
        };
        lifecycle.Start = async (actor, token) =>
        {
            using (var lease = fixture.AcquireCurrent())
            using (LakonaTimerRuntime.Enter(fixture.Backend, lease))
                timer = actor.CreateOnceTimer(static (TimerBehavior behavior) => behavior.TickWithoutArgsAsync, TimeSpan.Zero);
            registered.TrySetResult(actor);
            await release.Task.WaitAsync(token);
            if (outcome == "failure") throw new IOException("startup failed");
        };

        await fixture.StartAsync();
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(TestCancellation);
        var creation = fixture.Catalog.CreateAsync<TimerActor>(id, caller.Token).AsTask();
        TimerActor original;
        try
        {
            original = await registered.Task.WaitAsync(TimeSpan.FromSeconds(5), TestCancellation);
            await observer.NextStartAsync();
            Assert.Equal(ActorActivationState.Activating, fixture.Catalog.GetActivationState(id));
            Assert.Empty(fixture.Probe.Calls);

            // The observer runs just before the dispatch. Issue a second tick synchronously
            // through the same owner to prove it cannot take the last mailbox slot.
            using var probe = CancellationTokenSource.CreateLinkedTokenSource(TestCancellation);
            var waiting = original.Context.TimerOwner!.InvokeAsync(
                static (_, _) => throw new InvalidOperationException("The probe must not run."), probe.Token).AsTask();
            Assert.False(waiting.IsCompleted);
            Assert.True(fixture.Catalog.TryGetMailboxMetrics(id, out var metrics));
            Assert.Equal(0, metrics.QueuedCount);
            await probe.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Wait(waiting));
            fixture.Reload(2);
            if (outcome == "cancel") await caller.CancelAsync();
        }
        finally { release.TrySetResult(); }

        if (outcome == "cancel")
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Wait(creation));
        else if (outcome == "failure")
            await Assert.ThrowsAsync<IOException>(() => Wait(creation));
        else await Wait(creation);
        await observer.NextCompletionAsync();

        if (outcome != "success")
        {
            Assert.Empty(fixture.Probe.Calls);
            Assert.False(fixture.Scheduler.Contains(timer));
            lifecycle.Start = null;
            var replacement = await fixture.CreateActorAsync(key);
            Assert.NotSame(original, replacement);
            await fixture.CreateTimerAsync(replacement, TimeSpan.Zero);
            await observer.NextCompletionAsync();
            Assert.Same(replacement, Assert.Single(fixture.Probe.Calls).Actor);
        }
        else Assert.Same(original, Assert.Single(fixture.Probe.Calls).Actor);

        Assert.Equal(ActorActivationState.Valid, Assert.Single(states));
        Assert.Equal(2, Assert.Single(fixture.Probe.Calls).Generation);
        Assert.Empty(observer.Failures);
    }

    private sealed class TimerStartup : IActorLifecycleDispatcher
    {
        public Func<TimerActor, CancellationToken, ValueTask>? Start { get; set; }
        public bool HasStartHook(Type actorType) => Start is not null;
        public bool HasStopHook(Type actorType) => false;
        public ValueTask StartAsync(Type actorType, ActorId actorId, object actor, CancellationToken cancellationToken) =>
            Start!((TimerActor)actor, cancellationToken);
        public ValueTask StopAsync(Type actorType, ActorId actorId, object actor, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("No stop hook was registered.");
    }
}
