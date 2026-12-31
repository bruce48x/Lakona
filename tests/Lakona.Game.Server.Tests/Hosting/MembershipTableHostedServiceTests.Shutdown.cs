using Lakona.Game.Cluster.Membership;
using Lakona.Game.Server.Actors;
using Lakona.Game.Server.Health;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Lakona.Game.Server.Hosting;

public sealed partial class MembershipTableHostedServiceTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Unconfirmed_withdrawal_closes_locally_without_retrying_or_claiming_a_handoff(bool wroteRow)
    {
        var token = TestContext.Current.CancellationToken;
        var storage = new InMemoryMembershipTable();
        var table = new FailingMembershipTable(storage);
        using var host = CreateMembershipHost(table);
        var services = host.Services;
        var status = services.GetRequiredService<ClusterShutdownStatus>();
        var identity = services.GetRequiredService<LocalActorNodeIdentity>();
        var membership = services.GetRequiredService<MembershipTableHostedService>();
        var gate = services.GetRequiredService<DistributedWorkAdmissionGate>();
        await host.StartAsync(token);
        Assert.False(status.Current.AdmissionClosed);
        Assert.True(gate.IsOpen);

        table.Fail = !wroteRow;
        table.AfterUpdate = (entry, _) => entry.Status == MembershipTableStatus.Stopping
            ? ValueTask.FromException(new IOException("The response was lost."))
            : ValueTask.CompletedTask;

        await services.GetRequiredService<IClusterNodeDescriptorRefresher>().MarkUnavailableAsync();
        Assert.False(gate.IsOpen);
        Assert.Throws<InvalidOperationException>(gate.Open);
        Assert.NotEmpty(services.GetRequiredService<LakonaServerReadinessState>().Diagnostics);
        var closed = status.Current;
        Assert.True(closed.AdmissionClosed);
        Assert.Equal(ClusterShutdownReason.DescriptorRecoveryFailed, closed.Reason);
        Assert.Equal(MembershipPublication.Unknown, closed.Stopping);
        Assert.Null(identity.StoppingReference);

        table.Fail = false;
        table.AfterUpdate = null;
        Assert.Equal(MembershipPublication.Unknown, await membership.BeginStoppingAsync(token));
        await host.StopAsync(token);
        Assert.Equal(closed, status.Current);
        Assert.Equal(MembershipPublication.NotAttempted, status.Current.Dead);
        Assert.Null(identity.StoppingReference);
        var row = Assert.Single((await storage.ReadOrCreateAsync(token)).Entries);
        Assert.Equal(wroteRow ? MembershipTableStatus.Stopping : MembershipTableStatus.Active, row.Status);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Final_publication_has_its_own_evidence_and_does_not_erase_confirmed_stopping(bool loseFinalReply)
    {
        var token = TestContext.Current.CancellationToken;
        var storage = new InMemoryMembershipTable();
        var table = new FailingMembershipTable(storage);
        ClusterShutdownStatus status;
        using (var host = CreateMembershipHost(table))
        {
            var services = host.Services;
            status = services.GetRequiredService<ClusterShutdownStatus>();
            var identity = services.GetRequiredService<LocalActorNodeIdentity>();
            var service = services.GetRequiredService<MembershipTableHostedService>();
            await host.StartAsync(token);
            var attempts = 0;
            table.AfterUpdate = (entry, _) =>
            {
                if (entry.Status == MembershipTableStatus.Stopping) Interlocked.Increment(ref attempts);
                if (loseFinalReply && entry.Status == MembershipTableStatus.Dead)
                    throw new IOException("The final response was lost.");
                return ValueTask.CompletedTask;
            };

            var first = service.BeginStoppingAsync(token);
            Assert.Same(first, service.BeginStoppingAsync(token));
            Assert.Equal(MembershipPublication.Confirmed, await first);
            Assert.NotNull(identity.Reference);
            Assert.Equal(identity.Reference, identity.StoppingReference);
            Assert.Equal(MembershipPublication.NotAttempted, status.Current.Dead);
            await host.StopAsync(token);
            Assert.Equal(1, attempts);
        }
        Assert.Equal(ClusterShutdownReason.Requested, status.Current.Reason);
        Assert.True(status.Current.AdmissionClosed);
        Assert.Equal(MembershipPublication.Confirmed, status.Current.Stopping);
        Assert.Equal(loseFinalReply ? MembershipPublication.Unknown : MembershipPublication.Confirmed, status.Current.Dead);
        Assert.Equal(MembershipTableStatus.Dead, Assert.Single((await storage.ReadOrCreateAsync(token)).Entries).Status);
    }
}
