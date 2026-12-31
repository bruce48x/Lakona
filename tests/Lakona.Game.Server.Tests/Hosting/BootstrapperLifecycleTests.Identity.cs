using Lakona.Game.Cluster;
using Lakona.Game.Cluster.Membership;
using Lakona.Game.Server.Actors;
using Lakona.Game.Server.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Lakona.Game.Server.Tests.Hosting;

public sealed partial class BootstrapperLifecycleTests
{
    [Fact]
    public async Task Same_name_restart_never_publishes_the_replacement_in_the_old_hosts_local_view()
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        budget.CancelAfter(TimeSpan.FromSeconds(25));
        var token = budget.Token;
        var table = new InMemoryMembershipTable();
        void Configure(IServiceCollection services)
        {
            services.AddSingleton<IMembershipTable>(table);
            // Drive refresh explicitly so neither host can win a periodic refresh race.
            services.AddSingleton<TimeProvider>(new MembershipTestTimeProvider());
        }

        await using var first = new Fixture();
        await using var second = new Fixture();
        var original = await first.BuildAsync(FreePort(), Configure);
        try
        {
            var services = original.Services;
            var identity = services.GetRequiredService<LocalActorNodeIdentity>();
            var membership = services.GetRequiredService<IClusterMembership>();
            Assert.Null(identity.Reference);
            await original.StartAsync(token).WaitAsync(token);
            var old = Assert.IsType<NodeReference>(identity.Reference);
            Assert.Equal(old, Assert.Single(membership.Current.Members).Reference);
            var actor = ActorId.From("identity/restart");
            var oldDirectory = services.GetRequiredService<IActorDirectory>();
            Assert.True((await oldDirectory.AcquireAsync(actor, old, ActorActivationId.New(), token)).Acquired);

            var replacement = await second.BuildAsync(FreePort(), Configure);
            try
            {
                await replacement.StartAsync(token).WaitAsync(token);
                var current = Assert.IsType<NodeReference>(
                    replacement.Services.GetRequiredService<LocalActorNodeIdentity>().Reference);
                Assert.Equal(old.Node, current.Node);
                Assert.NotEqual(old, current);
                var rows = await table.ReadOrCreateAsync(token);
                Assert.Equal(MembershipTableStatus.Dead, rows.Entries.Single(e => e.Reference == old).Status);
                Assert.Equal(MembershipTableStatus.Active, rows.Entries.Single(e => e.Reference == current).Status);
                Assert.Equal(current, Assert.Single(replacement.Services
                    .GetRequiredService<IClusterMembership>().Current.Members).Reference);
                var newDirectory = replacement.Services.GetRequiredService<IActorDirectory>();
                Assert.True((await newDirectory.AcquireAsync(actor, current, ActorActivationId.New(), token)).Acquired);

                await Assert.ThrowsAsync<ClusterMembershipFencedException>(() =>
                    services.GetRequiredService<IClusterMembershipRefresher>().RefreshAsync(token).AsTask());
                Assert.Equal(old, identity.Reference);
                Assert.Equal(old, Assert.Single(membership.Current.Members).Reference);
                Assert.False(services.GetRequiredService<DistributedWorkAdmissionGate>().TryEnter(out _));
                Assert.True(replacement.Services.GetRequiredService<DistributedWorkAdmissionGate>().IsOpen);
                Assert.Equal(current, (await newDirectory.ResolveAsync(actor, token))?.OwnerReference);
            }
            finally { await StopAndDisposeAsync(replacement).WaitAsync(token); }
        }
        finally { await StopAndDisposeAsync(original).WaitAsync(token); }
    }
}
