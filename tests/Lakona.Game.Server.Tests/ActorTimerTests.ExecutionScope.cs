using Lakona.Game.Server.Hotfix.Dispatch;
using Lakona.Game.Server.Hotfix.Timers;
using Xunit;

namespace Lakona.Game.Server.Tests;

public sealed partial class ActorTimerTests
{
    [Theory]
    [InlineData("inline", false)]
    [InlineData("flow", false)]
    [InlineData("suppressed", false)]
    [InlineData("inline", true)]
    [InlineData("flow", true)]
    [InlineData("suppressed", true)]
    public async Task Timer_and_dispatch_scopes_follow_the_same_live_generation(string mode, bool middleFirst)
    {
        var ct = TestCancellation;
        var observer = new ContractObserver();
        await using var fixture = new Fixture(observer: observer);
        var owner = await fixture.CreateActorAsync("timer-scope-chain");
        var completed = false;
        fixture.Probe.OnTick = async (self, _) =>
        {
            var parent = LakonaTimerExecutionScope.GetActiveContext();
            fixture.Reload(2);
            using var middle = fixture.Current.AcquireLease();
            using var middleTimer = LakonaTimerRuntime.Enter(fixture.Backend, middle);
            fixture.Reload(3);
            using var child = fixture.Current.AcquireLease();
            using var childTimer = LakonaTimerRuntime.Enter(fixture.Backend, child);

            await Task.Yield();
            AssertGeneration(3);
            if (middleFirst)
            {
                await Release(middleTimer, middle);
                AssertGeneration(3);
            }
            // Releasing the lease first makes its timer scope stale immediately.
            await Release(child);
            AssertGeneration(middleFirst ? 1 : 2);
            await Release(childTimer, child);
            if (!middleFirst) await Release(middleTimer, middle);
            Assert.Same(parent, LakonaTimerExecutionScope.GetActiveContext());
            AssertGeneration(1);
            completed = true;

            void AssertGeneration(int expected)
            {
                var context = LakonaTimerExecutionScope.GetActiveContext();
                Assert.Same(context.RuntimeContext, HotfixDispatchRuntimeScope.Current!.Lease);
                var timer = self.CreateOnceTimer(static (TimerBehavior b) => b.TickWithoutArgsAsync, TimeSpan.FromDays(1));
                Assert.True(fixture.Backend.TryGetDescriptor(timer, out var descriptor));
                Assert.Equal(expected, descriptor.Generation);
                self.DestroyTimer(timer);
            }

            Task Release(params IDisposable[] scopes)
            {
                void DisposeScopes()
                {
                    foreach (var scope in scopes) scope.Dispose();
                }
                if (mode == "inline")
                {
                    DisposeScopes();
                    return Task.CompletedTask;
                }
                if (mode == "flow") return Task.Run(DisposeScopes, ct);
                using (ExecutionContext.SuppressFlow()) return Task.Run(DisposeScopes, ct);
            }
        };
        await fixture.CreateTimerAsync(owner, TimeSpan.Zero);
        await fixture.StartAsync();
        await observer.NextCompletionAsync();
        Assert.Empty(observer.Failures);
        Assert.True(completed);
    }

    [Fact]
    public async Task A_copied_inner_scope_cannot_outlive_the_callback_even_while_its_outer_turn_is_live()
    {
        var ct = TestCancellation;
        await using var fixture = new Fixture();
        var owner = await fixture.CreateActorAsync("expired-callback");
        await fixture.Catalog.TellAsync<TimerActor>(owner.Context.Id, async (self, _) =>
        {
            using var lease = fixture.AcquireCurrent();
            using var outer = LakonaTimerRuntime.Enter(fixture.Backend, lease);
            var entered = Signal();
            var release = Signal();
            Task escaped;
            try
            {
                using var callback = HotfixDispatchRuntimeScope.EnterTimerScope();
                Assert.NotNull(callback);
                escaped = Task.Run(async () =>
                {
                    using var nested = LakonaTimerRuntime.Enter(fixture.Backend, lease);
                    entered.TrySetResult();
                    await release.Task;
                    Assert.Throws<InvalidOperationException>(() => self.CreateOnceTimer(
                        static (TimerBehavior b) => b.TickWithoutArgsAsync, TimeSpan.Zero));
                }, ct);
                await Wait(entered.Task);
            }
            finally { release.TrySetResult(); }
            await Wait(escaped);
            Assert.Same(lease, LakonaTimerExecutionScope.GetActiveContext().RuntimeContext);
        }, ct);
    }

    [Fact]
    public async Task An_escaped_child_cannot_borrow_its_still_running_parents_timer_scope()
    {
        var ct = TestCancellation;
        await using var fixture = new Fixture();
        var owner = await fixture.CreateActorAsync("expired-inline-child");
        var release = Signal();
        Task? escaped = null;
        await fixture.Catalog.TellAsync<TimerActor>(owner.Context.Id, async (self, _) =>
        {
            using var lease = fixture.AcquireCurrent();
            using var timerScope = LakonaTimerRuntime.Enter(fixture.Backend, lease);
            var timer = self.CreateOnceTimer(static (TimerBehavior b) => b.TickWithoutArgsAsync, TimeSpan.FromDays(1));
            await fixture.Catalog.TellAsync<TimerActor>(owner.Context.Id, (child, _) =>
            {
                Assert.Same(lease, LakonaTimerExecutionScope.GetActiveContext().RuntimeContext);
                escaped = Task.Run(async () =>
                {
                    await release.Task;
                    Assert.Throws<InvalidOperationException>(() => LakonaTimerExecutionScope.GetActiveContext());
                    Assert.Throws<InvalidOperationException>(() => child.DestroyTimer(timer));
                    Assert.Throws<InvalidOperationException>(() => child.CreateOnceTimer(
                        static (TimerBehavior b) => b.TickWithoutArgsAsync, TimeSpan.Zero));
                }, ct);
                return default;
            }, ct);
            release.TrySetResult();
            await Wait(escaped!);
            Assert.True(fixture.Scheduler.Contains(timer));
            self.DestroyTimer(timer);
        }, ct);
    }
}
