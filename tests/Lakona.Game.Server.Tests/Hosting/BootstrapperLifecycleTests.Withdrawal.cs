using System.Diagnostics;
using Lakona.Game.Cluster;
using Lakona.Game.Cluster.Membership;
using Lakona.Game.Server.Actors;
using Lakona.Game.Server.Hosting;
using Lakona.Game.Server.Tests.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Lakona.Game.Server.Tests.Hosting;

public sealed partial class BootstrapperLifecycleTests
{
    [Theory]
    [InlineData("count")]
    [InlineData("duration")]
    [InlineData("sample")]
    [InlineData("start")]
    [InlineData("stop")]
    [InlineData("log")]
    public async Task Withdrawal_keeps_its_table_confirmation_and_exact_release_when_a_listener_throws(string fault)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        budget.CancelAfter(TimeSpan.FromSeconds(20));
        var token = budget.Token;
        var logger = new ThrowingLogger<MembershipTableHostedService>(LogLevel.Information);
        await using var fixture = new Fixture();
        var host = await fixture.BuildAsync(FreePort(), services =>
        {
            if (fault == "log") services.AddSingleton<ILogger<MembershipTableHostedService>>(logger);
        });
        try
        {
            await host.StartAsync(token).WaitAsync(token);
            var table = host.Services.GetRequiredService<IMembershipTable>();
            var directory = host.Services.GetRequiredService<IActorDirectory>();
            var identity = host.Services.GetRequiredService<LocalActorNodeIdentity>();
            var service = host.Services.GetRequiredService<MembershipTableHostedService>();
            var node = Assert.IsType<NodeReference>(identity.Reference);
            var actor = ActorId.From("withdrawal/last");
            var activation = ActorActivationId.New();
            Assert.True((await directory.AcquireAsync(actor, node, activation, token)).Acquired);

            const string prefix = "lakona.game.cluster.";
            using var count = new MembershipMetricFault(prefix + "membership.table.operation",
                prefix + "operation", "stopping", fault == "count");
            using var duration = new MembershipMetricFault(prefix + "membership.table.operation.duration",
                prefix + "operation", "stopping", fault == "duration");
            var injected = 0;
            var evidenceAtStop = new List<(MembershipPublication State, NodeReference? Owner)>();
            void Observe(string name, string phase)
            {
                if (name != "cluster.membership.table" || fault != phase) return;
                Interlocked.Increment(ref injected);
                throw new InvalidOperationException("Injected activity failure.");
            }
            using var listener = new ActivityListener
            {
                ShouldListenTo = source => source == ClusterDiagnostics.ActivitySource,
                Sample = (ref ActivityCreationOptions<ActivityContext> options) =>
                {
                    Observe(options.Name, "sample");
                    return ActivitySamplingResult.AllData;
                },
                ActivityStarted = activity => Observe(activity.OperationName, "start"),
                ActivityStopped = activity =>
                {
                    if (activity.OperationName == "cluster.membership.table" &&
                        activity.GetTagItem(prefix + "operation") is "stopping")
                        evidenceAtStop.Add((service.Shutdown.Current.Stopping, identity.StoppingReference));
                    Observe(activity.OperationName, "stop");
                }
            };
            ActivitySource.AddActivityListener(listener);
            using var parent = new Activity("withdrawal-test").Start();
            var first = service.BeginStoppingAsync(token);
            Assert.Same(first, service.BeginStoppingAsync(token));
            Assert.Equal(MembershipPublication.Confirmed, await first.WaitAsync(token));
            Assert.Same(parent, Activity.Current);
            Assert.Equal(MembershipTableStatus.Stopping, Assert.Single((await table.ReadOrCreateAsync(token)).Entries).Status);
            Assert.Equal(node, identity.StoppingReference);
            Assert.True(await directory.ReleaseAsync(actor, activation, token));
            await host.StopAsync(token).WaitAsync(token);
            Assert.Equal(MembershipPublication.Confirmed, service.Shutdown.Current.Stopping);
            Assert.Equal(MembershipPublication.Confirmed, service.Shutdown.Current.Dead);
            Assert.Equal(MembershipTableStatus.Dead, Assert.Single((await table.ReadOrCreateAsync(token)).Entries).Status);
            Assert.Equal(1, count.Attempts);
            Assert.Equal(1, duration.Attempts);
            if (fault is not ("sample" or "start"))
                Assert.Equal((MembershipPublication.Confirmed, node), Assert.Single(evidenceAtStop));
            if (fault is "sample" or "start" or "stop") Assert.True(injected >= 2);
            if (fault == "log") Assert.True(logger.Attempts >= 2);
        }
        finally
        {
            await ((IAsyncDisposable)host).DisposeAsync().AsTask()
                .WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        }
    }
}
