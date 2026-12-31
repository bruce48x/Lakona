using Lakona.Game.Cluster;
using Lakona.Game.Cluster.Membership;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Lakona.Game.Server.Hosting;

public sealed partial class MembershipTableHostedServiceTests
{
    [Fact]
    public async Task Joining_renews_through_slow_recovery_and_stops_renewing_before_activation()
    {
        await using var startup = new PendingStartup();
        await startup.Recovery.Entered.Task.WaitAsync(startup.Token);
        var first = await startup.LocalRowAsync();
        Assert.True(startup.Time.DelayScheduled.Task.IsCompleted);
        await startup.Time.WaitForDelayAsync(TimeSpan.FromSeconds(2));
        for (var i = 1; i <= 3; i++)
        {
            startup.Time.Advance(TimeSpan.FromSeconds(2));
            await startup.Time.WaitForDelayAsync(TimeSpan.FromSeconds(2));
            var current = await startup.LocalRowAsync();
            Assert.Equal(MembershipTableStatus.Joining, current.Status);
            Assert.Equal(first.Version, current.Version);
            Assert.Equal(first.IAmAliveTime.AddSeconds(2 * i), current.IAmAliveTime);
            Assert.False(startup.Gate.IsOpen);
        }

        startup.Recovery.Release.TrySetResult();
        await startup.Start.WaitAsync(startup.Token);
        Assert.Equal(MembershipTableStatus.Active, (await startup.LocalRowAsync()).Status);
        await startup.Hosted.StopAsync(startup.Token);
        Assert.Equal(0, startup.Time.ActiveTimers);
    }

    [Fact]
    public async Task Joining_replacement_cancels_the_recovery_participant_before_publishing_any_capabilities()
    {
        await using var startup = new PendingStartup();
        var participant = await startup.Recovery.Entered.Task.WaitAsync(startup.Token);
        Assert.True(startup.Time.DelayScheduled.Task.IsCompleted);
        var replacement = startup.Manager(new ClusterMembershipState());
        await replacement.JoinAsync(startup.Token);
        startup.Time.Advance(TimeSpan.FromSeconds(2));

        await Assert.ThrowsAsync<ClusterMembershipFencedException>(() => startup.Start.WaitAsync(startup.Token));
        Assert.True(participant.IsCancellationRequested);
        Assert.False(startup.Gate.IsOpen);
        Assert.Equal(MembershipTableStatus.Dead, (await startup.LocalRowAsync()).Status);
        Assert.Equal(MembershipTableStatus.Joining,
            (await replacement.ReadTableAsync(startup.Token)).Entries.Single(e => e.Reference == replacement.Local).Status);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Joining_waits_for_an_inflight_renewal_on_success_and_cancellation(bool cancel)
    {
        await using var startup = new PendingStartup();
        await startup.Recovery.Entered.Task.WaitAsync(startup.Token);
        Assert.True(startup.Time.DelayScheduled.Task.IsCompleted);
        var entered = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var canceled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        startup.Table.BeforeHeartbeat = async token =>
        {
            entered.TrySetResult(token);
            using var registration = token.Register(() => canceled.TrySetResult());
            await release.Task;
        };
        try
        {
            startup.Time.Advance(TimeSpan.FromSeconds(2));
            await entered.Task.WaitAsync(startup.Token);
            if (cancel) await startup.StopStartup.CancelAsync();
            else startup.Recovery.Release.TrySetResult();
            await canceled.Task.WaitAsync(startup.Token);
            Assert.False(startup.Start.IsCompleted);
            Assert.Equal(MembershipTableStatus.Joining, (await startup.LocalRowAsync()).Status);
        }
        finally
        {
            startup.Table.BeforeHeartbeat = null;
            release.TrySetResult();
        }

        if (cancel)
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => startup.Start.WaitAsync(startup.Token));
        else
            await startup.Start.WaitAsync(startup.Token);
        await startup.Hosted.StopAsync(startup.Token);
        Assert.Equal(MembershipTableStatus.Dead, (await startup.LocalRowAsync()).Status);
        Assert.Equal(0, startup.Time.ActiveTimers);
    }

    [Fact]
    public async Task Failed_recovery_releases_the_joining_slot_without_claiming_a_graceful_stop()
    {
        await using var startup = new PendingStartup();
        await startup.Recovery.Entered.Task.WaitAsync(startup.Token);
        startup.Recovery.Release.TrySetException(new IOException("Cannot recover."));
        await Assert.ThrowsAsync<ClusterRecoveryException>(() => startup.Start.WaitAsync(startup.Token));
        await startup.Hosted.StopAsync(startup.Token);
        Assert.Equal(MembershipTableStatus.Dead, (await startup.LocalRowAsync()).Status);
        Assert.Equal(MembershipPublication.NotAttempted, startup.Hosted.Shutdown.Current.Stopping);
        Assert.Equal(MembershipPublication.Confirmed, startup.Hosted.Shutdown.Current.Dead);
        Assert.Equal(0, startup.Time.ActiveTimers);
    }

    [Fact]
    public async Task Periodic_refresh_reclaims_an_abandoned_join_only_after_the_last_heartbeat_expires()
    {
        var token = TestContext.Current.CancellationToken;
        var table = new InMemoryMembershipTable();
        var time = new MembershipTestTimeProvider();
        MembershipTableManager Create(string name, ClusterMembershipState state) =>
            new(new NodeId(name), NodeIncarnationId.New(), new NodeEndpoint("tcp://127.0.0.1:21001"),
                new ClusterBuildTag("TestBuild1"), table, state, time);
        var orphan = Create("abandoned", new ClusterMembershipState());
        await orphan.JoinAsync(token);
        time.Advance(TimeSpan.FromSeconds(2));

        var membership = new ClusterMembershipState();
        var manager = Create("server-1", membership);
        using var services = new ServiceCollection().BuildServiceProvider();
        using var hosted = new MembershipTableHostedService(CreateRuntime(), manager, membership,
            new SingleNodeProbeTransport(), new DistributedWorkAdmissionGate(time), [], services,
            NullLogger<MembershipTableHostedService>.Instance, timeProvider: time);
        await hosted.StartAsync(token);
        try
        {
            var interval = TimeSpan.FromSeconds(1);
            await time.WaitForDelayAsync(interval);
            time.Advance(interval);
            await time.WaitForDelayAsync(interval);
            Assert.True(membership.Current.TryGetMember(orphan.Local, out _)); // Exactly at the allowed interval.
            time.Advance(interval);
            await time.WaitForDelayAsync(interval);
            Assert.False(membership.Current.TryGetMember(orphan.Local, out _));
            var rows = (await table.ReadOrCreateAsync(token)).Entries;
            Assert.Equal(MembershipTableStatus.Dead, rows.Single(e => e.Reference == orphan.Local).Status);
            await Assert.ThrowsAsync<ClusterMembershipFencedException>(() =>
                orphan.ActivateAsync(null, [], [], token).AsTask());
        }
        finally
        {
            await hosted.StopAsync(token);
        }
    }

    private sealed class PendingStartup : IAsyncDisposable
    {
        private readonly ServiceProvider services = new ServiceCollection().BuildServiceProvider();
        private readonly CancellationTokenSource deadline =
            CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        private readonly MembershipTableManager manager;
        public MembershipTestTimeProvider Time { get; } = new();
        public FailingMembershipTable Table { get; } = new(new InMemoryMembershipTable());
        public PendingRecovery Recovery { get; } = new();
        public DistributedWorkAdmissionGate Gate { get; }
        public MembershipTableHostedService Hosted { get; }
        public CancellationTokenSource StopStartup { get; } = new();
        public CancellationToken Token => deadline.Token;
        public Task Start { get; }

        public PendingStartup()
        {
            deadline.CancelAfter(TimeSpan.FromSeconds(10));
            Gate = new DistributedWorkAdmissionGate(Time);
            var state = new ClusterMembershipState();
            manager = Manager(state);
            Hosted = new MembershipTableHostedService(CreateRuntime(), manager, state,
                new SingleNodeProbeTransport(), Gate, [Recovery], services,
                NullLogger<MembershipTableHostedService>.Instance, timeProvider: Time);
            Start = Hosted.StartAsync(StopStartup.Token);
        }

        public MembershipTableManager Manager(ClusterMembershipState state) =>
            new(new NodeId("server-1"), NodeIncarnationId.New(), new NodeEndpoint("tcp://127.0.0.1:21001"),
                new ClusterBuildTag("TestBuild1"), Table, state, Time);

        public async Task<MembershipTableEntry> LocalRowAsync() =>
            (await Table.ReadOrCreateAsync(Token)).Entries.Single(e => e.Reference == manager.Local);

        public async ValueTask DisposeAsync()
        {
            await StopStartup.CancelAsync();
            Recovery.Release.TrySetResult();
            await Start.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            Hosted.Dispose();
            if (Hosted.ExecuteTask is { } worker) await worker.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            StopStartup.Dispose();
            deadline.Dispose();
            await services.DisposeAsync();
        }
    }

    private sealed class PendingRecovery : IClusterRecoveryParticipant
    {
        public string Name => "pending";
        public int Order => 1;
        public TaskCompletionSource<CancellationToken> Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public async ValueTask RecoverAsync(ClusterRecoveryContext context, CancellationToken cancellationToken)
        {
            Entered.TrySetResult(cancellationToken);
            await Release.Task.WaitAsync(cancellationToken);
        }
    }
}
