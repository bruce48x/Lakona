using Lakona.Game.Cluster.Membership;
using Lakona.Game.Server.Actors;
using Lakona.Game.Server.Health;
using Lakona.Game.Server.Tests.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Lakona.Game.Server.Hosting;

public sealed partial class MembershipTableHostedServiceTests
{
    [Theory]
    [InlineData("timeout")]
    [InlineData("cancel")]
    [InlineData("withdraw")]
    [InlineData("timer-failure")]
    public async Task A_failed_drain_cannot_be_overridden_by_later_cleanup(string path)
    {
        var token = TestContext.Current.CancellationToken;
        var time = new MembershipTestTimeProvider();
        var table = new InMemoryMembershipTable();
        using var host = CreateMembershipHost(table, time);
        var gate = host.Services.GetRequiredService<DistributedWorkAdmissionGate>();
        var membership = host.Services.GetRequiredService<MembershipTableHostedService>();
        var identity = host.Services.GetRequiredService<LocalActorNodeIdentity>();
        var status = host.Services.GetRequiredService<ClusterShutdownStatus>();
        await host.StartAsync(token);
        Assert.True(gate.TryEnter(out var accepted));
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(token);
        var timeout = DistributedWorkAdmissionGate.ShutdownDrainTimeout;
        if (path == "timer-failure")
            time.DelayFailure = delay => delay == timeout ? new IOException("timer failed") : null;

        var withdrawal = path == "withdraw" ? membership.MarkUnavailableAsync().AsTask() : null;
        var drain = gate.DrainForShutdownAsync(budget.Token);
        try
        {
            Assert.False(gate.TryEnter(out _));
            if (path == "timer-failure")
            {
                await Assert.ThrowsAsync<IOException>(() => drain);
            }
            else
            {
                await time.WaitForDelayAsync(timeout);
                Assert.Equal(ClusterDrainOutcome.Waiting, status.Current.Drain);
                if (path == "cancel") await budget.CancelAsync();
                else time.Advance(timeout);
                Assert.Equal(path == "cancel" ? ClusterDrainOutcome.Canceled : ClusterDrainOutcome.TimedOut,
                    await drain.WaitAsync(TimeSpan.FromSeconds(5), token));
            }
            if (withdrawal is not null)
                Assert.Equal(MembershipPublication.NotAttempted, await withdrawal);
            Assert.Equal(MembershipTableStatus.Active, Assert.Single((await table.ReadOrCreateAsync(token)).Entries).Status);
        }
        finally { gate.Exit(accepted); }

        // Count is now zero. This cannot retrospectively turn a failed
        // handoff into a graceful one, even with a new stop deadline.
        Assert.Same(drain, gate.DrainForShutdownAsync(token));
        Assert.Equal(MembershipPublication.NotAttempted, await membership.BeginStoppingAsync(token));
        Assert.NotNull(await Record.ExceptionAsync(() => host.StopAsync(token)));
        Assert.True(status.Current.AdmissionClosed);
        Assert.NotEqual(ClusterDrainOutcome.Completed, status.Current.Drain);
        Assert.Equal(MembershipPublication.NotAttempted, status.Current.Stopping);
        Assert.Equal(MembershipPublication.NotAttempted, status.Current.Dead);
        Assert.Null(identity.StoppingReference);
        Assert.Equal(MembershipTableStatus.Active, Assert.Single((await table.ReadOrCreateAsync(token)).Entries).Status);
        Assert.True(membership.ExecuteTask!.IsCompleted);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task Unconfirmed_withdrawal_closes_locally_without_retrying_or_claiming_a_handoff(
        bool wroteRow, bool failLogger)
    {
        var token = TestContext.Current.CancellationToken;
        var storage = new InMemoryMembershipTable();
        var table = new FailingMembershipTable(storage);
        var logger = new ThrowingLogger<MembershipTableHostedService>(LogLevel.Warning);
        using var host = CreateMembershipHost(table, logger: failLogger ? logger : null);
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
        Assert.Equal(failLogger ? 1 : 0, logger.Attempts);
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
