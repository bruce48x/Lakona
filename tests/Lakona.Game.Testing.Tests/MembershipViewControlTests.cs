using Lakona.Game.Cluster;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Lakona.Game.Testing.Tests;

public sealed class MembershipViewControlTests
{
    [Fact]
    public async Task Arrival_threshold_includes_canceled_waits_and_resume_preserves_the_count()
    {
        await using var fixture = new MembershipFixture();
        var visible = fixture.Membership.Current.View;
        fixture.Control.Pause("node");
        fixture.Advance();
        var threshold = fixture.Control.WaitForBlockedWaiterCountAsync("node", 2, fixture.Token);
        using var canceled = new CancellationTokenSource();
        var first = fixture.WaitAsync(visible, canceled.Token);
        await fixture.Control.WaitForBlockedWaiterCountAsync("node", 1, fixture.Token);

        Assert.False(first.IsCompleted);
        Assert.False(threshold.IsCompleted);
        canceled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
        Assert.Equal(1, fixture.Control.GetBlockedWaiterCount("node"));
        Assert.False(threshold.IsCompleted);

        var second = fixture.WaitAsync(visible, fixture.Token);
        await threshold;
        Assert.False(second.IsCompleted);
        Assert.Equal(2, fixture.Control.GetBlockedWaiterCount("node"));
        fixture.Control.Resume("node");
        Assert.Equal(new MembershipViewId(2), (await second).View);
        Assert.Equal(2, fixture.Control.GetBlockedWaiterCount("node"));
    }

    [Fact]
    public async Task Next_pause_starts_a_new_arrival_count_and_threshold()
    {
        await using var fixture = new MembershipFixture();
        for (var cycle = 0; cycle < 2; cycle++)
        {
            var visible = fixture.Membership.Current.View;
            fixture.Control.Pause("node");
            Assert.Equal(0, fixture.Control.GetBlockedWaiterCount("node"));
            var threshold = fixture.Control.WaitForBlockedWaiterCountAsync("node", 1, fixture.Token);
            Assert.False(threshold.IsCompleted);
            fixture.Advance();
            var waiter = fixture.WaitAsync(visible, fixture.Token);
            await threshold;
            Assert.False(waiter.IsCompleted);
            Assert.Equal(1, fixture.Control.GetBlockedWaiterCount("node"));
            fixture.Control.Resume("node");
            Assert.Equal(new MembershipViewId(cycle + 2), (await waiter).View);
            Assert.Equal(1, fixture.Control.GetBlockedWaiterCount("node"));
        }
    }

    [Fact]
    public async Task A_wait_started_before_pause_sees_the_same_view_as_a_later_wait()
    {
        await using var fixture = new MembershipFixture();
        var visible = fixture.Membership.Current;
        var early = fixture.WaitAsync(visible.View, fixture.Token);
        fixture.Control.Pause("node");
        fixture.Advance();
        var late = fixture.WaitAsync(visible.View, fixture.Token);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(fixture.Token);
        deadline.CancelAfter(TimeSpan.FromSeconds(5));
        await fixture.Control.WaitForBlockedWaiterCountAsync("node", 2, deadline.Token);

        Assert.Same(visible, fixture.Membership.Current);
        Assert.False(early.IsCompleted);
        Assert.False(late.IsCompleted);
        fixture.Control.Resume("node");
        Assert.Equal(new MembershipViewId(2), (await early).View);
        Assert.Same(await early, await late);
        Assert.Same(await early, fixture.Membership.Current);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Ending_a_pause_finishes_unmet_controls_without_waiting_for_a_future_pause(bool close)
    {
        await using var fixture = new MembershipFixture();
        _ = fixture.Membership.Current;
        fixture.Control.Pause("node");
        var behind = fixture.Control.WaitUntilBehindAsync("node", fixture.Token);
        var arrivals = fixture.Control.WaitForBlockedWaiterCountAsync("node", 1, fixture.Token);
        if (close) await fixture.CloseProviderAsync();
        else
        {
            fixture.Control.Resume("node");
            fixture.Control.Pause("node");
        }

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => behind.WaitAsync(TimeSpan.FromSeconds(3), fixture.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => arrivals.WaitAsync(TimeSpan.FromSeconds(3), fixture.Token));
        Assert.False(fixture.Token.IsCancellationRequested);
    }

    private sealed class MembershipFixture : IAsyncDisposable
    {
        private readonly CancellationTokenSource lifetime =
            CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        private readonly List<Task> waits = [];
        private readonly MutableMembership inner = new();
        private readonly ServiceProvider services;

        public MembershipFixture()
        {
            var registrations = new ServiceCollection();
            registrations.AddSingleton<IClusterMembership>(inner);
            Control.ConfigureNode(registrations, "node");
            services = registrations.BuildServiceProvider();
            Membership = services.GetRequiredService<IClusterMembership>();
        }

        public LakonaTestMembershipViewControl Control { get; } = new();
        public IClusterMembership Membership { get; }
        public CancellationToken Token => lifetime.Token;

        public void Advance() => inner.Advance();
        public ValueTask CloseProviderAsync() => services.DisposeAsync();

        public Task<ClusterMembershipSnapshot> WaitAsync(MembershipViewId after, CancellationToken cancellationToken)
        {
            var wait = WaitCoreAsync(after, cancellationToken);
            waits.Add(wait);
            return wait;
        }

        private async Task<ClusterMembershipSnapshot> WaitCoreAsync(MembershipViewId after, CancellationToken cancellationToken)
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(Token, cancellationToken);
            return await Membership.WaitForChangeAsync(after, linked.Token);
        }

        public async ValueTask DisposeAsync()
        {
            lifetime.Cancel();
            try
            {
                await Task.WhenAll(waits);
            }
            catch (OperationCanceledException) { }
            finally
            {
                await services.DisposeAsync();
                lifetime.Dispose();
            }
        }
    }

    private sealed class MutableMembership : IClusterMembership
    {
        public ClusterMembershipSnapshot Current { get; private set; } =
            new(new ClusterIncarnationId(Guid.NewGuid()), new MembershipViewId(1), []);

        private TaskCompletionSource changed = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Advance()
        {
            var previous = changed;
            Current = new(Current.Cluster, new MembershipViewId(Current.View.Value + 1), []);
            changed = new(TaskCreationOptions.RunContinuationsAsynchronously);
            previous.SetResult();
        }

        public async ValueTask<ClusterMembershipSnapshot> WaitForChangeAsync(MembershipViewId after, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (Current.View.CompareTo(after) <= 0) await changed.Task.WaitAsync(cancellationToken);
            return Current;
        }
    }
}
