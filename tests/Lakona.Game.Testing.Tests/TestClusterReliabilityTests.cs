using Lakona.Game.Cluster;
using Lakona.Game.Cluster.Membership;
using Lakona.Game.Server.Hotfix;
using Lakona.Game.Testing.Fixtures.App;
using Lakona.Game.Testing.Fixtures.Hotfix;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Xunit;

namespace Lakona.Game.Testing.Tests;

public sealed class TestClusterReliabilityTests
{
    [Fact]
    public async Task ClustersWithTheSameNodeIdsKeepActorStateIsolated()
    {
        var results = await Task.WhenAll(
            RunIsolatedClusterAsync("first", 2),
            RunIsolatedClusterAsync("second", 7));

        Assert.Equal([2, 7], results.OrderBy(static value => value));
    }

    [Fact]
    public async Task DisposeDrainsAnActiveActorBeforeTheLastDirectoryOwnerStops()
    {
        var cluster = ActorCluster();
        await cluster.StartAsync(TestContext.Current.CancellationToken);
        var actors = cluster.Node("data-1").Services.GetRequiredService<IHotfixRuntimeAccessor>()
            .Current.Services.GetRequiredService<ActorAccess>();
        await actors.Place<CounterActor>(new CounterId("dispose-active"))
            .EnsureAsync(TestContext.Current.CancellationToken);

        await cluster.DisposeAsync();

        Assert.DoesNotContain(cluster.Nodes, static node => node.IsActive);
    }

    [Fact]
    public async Task DisposeCleansOtherResourcesWhenOneHostedServiceFailsToStop()
    {
        var cluster = new LakonaTestClusterBuilder()
            .AddNode("data-1", "data")
            .ConfigureNodes(node => node.ConfigureServices((services, _) =>
            {
                services.AddSingleton<CleanupProbe>();
                services.AddSingleton<IHostedService, FailingStopHostedService>();
            }))
            .Build();
        await cluster.StartAsync(TestContext.Current.CancellationToken);
        var probe = cluster.Node("data-1").Services.GetRequiredService<CleanupProbe>();

        var failure = await Assert.ThrowsAsync<AggregateException>(async () =>
            await cluster.DisposeAsync());

        Assert.Contains("Expected stop failure", failure.ToString(), StringComparison.Ordinal);
        Assert.True(probe.Disposed);
        Assert.DoesNotContain(cluster.Nodes, static node => node.IsActive);
    }

    [Fact]
    public async Task StartupFailureKeepsBothOriginalAndCleanupErrors()
    {
        var cluster = new LakonaTestClusterBuilder()
            .AddNode("data-1", "data")
            .ConfigureNodes(node => node.ConfigureServices((services, _) =>
                services.AddSingleton<IHostedService, StartAndDisposeFailingService>()))
            .Build();

        var failure = await Assert.ThrowsAsync<AggregateException>(() =>
            cluster.StartAsync(TestContext.Current.CancellationToken));

        Assert.Contains("Expected startup failure", failure.ToString(), StringComparison.Ordinal);
        Assert.Contains("Expected cleanup failure", failure.ToString(), StringComparison.Ordinal);
        await cluster.DisposeAsync();
    }

    [Fact]
    public async Task ConvergenceTimeoutListsBlockedDirectedLinks()
    {
        await using var cluster = new LakonaTestClusterBuilder()
            .AddNode("data-1", "data")
            .Build();
        cluster.Network.BlockOneWay("data-1", "battle-1");

        var failure = await Assert.ThrowsAsync<TimeoutException>(() =>
            cluster.WaitForMembershipAsync(
                TimeSpan.FromMilliseconds(100),
                TestContext.Current.CancellationToken));

        Assert.Contains("data-1->battle-1", failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task FiveNodeClusterConvergesAcrossSeededKillAndRestartChurn()
    {
        await using var cluster = new LakonaTestClusterBuilder()
            .AddNode("node-1", "data")
            .AddNode("node-2", "data")
            .AddNode("node-3", "data")
            .AddNode("node-4", "data")
            .AddNode("node-5", "data")
            .Build();
        await cluster.StartAsync(TestContext.Current.CancellationToken);

        foreach (var nodeId in new[] { "node-3", "node-1", "node-5" })
        {
            var previous = cluster.Node(nodeId).Reference;
            await cluster.KillNodeAsync(nodeId, TestContext.Current.CancellationToken);
            var replacement = await cluster.StartNodeAsync(
                nodeId,
                TestContext.Current.CancellationToken);
            var snapshot = await cluster.WaitForMembershipAsync(
                TestContext.Current.CancellationToken);

            Assert.Equal(5, snapshot.Members.Count);
            Assert.NotEqual(previous, replacement.Reference);
            Assert.DoesNotContain(snapshot.Members, member => member.Reference == previous);
            Assert.Contains(snapshot.Members, member => member.Reference == replacement.Reference);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Rejected_full_start_does_not_take_ownership_of_a_running_node(bool singleStart)
    {
        var token = TestContext.Current.CancellationToken;
        await using var cluster = new LakonaTestClusterBuilder().AddNode("first", "data").Build();
        if (singleStart) await cluster.StartNodeAsync("first", token);
        else await cluster.StartAsync(token);
        var original = cluster.Node("first");

        await Assert.ThrowsAsync<InvalidOperationException>(() => cluster.StartAsync(token));

        Assert.True(original.IsActive);
        Assert.Same(original, cluster.Node("first"));
        await cluster.WaitForMembershipAsync(token);
    }

    [Fact]
    public async Task Cancellation_at_convergence_rolls_back_the_whole_start()
    {
        using var startup = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        await using var cluster = new LakonaTestClusterBuilder()
            .AddNode("first", "data")
            .AddNode("last", "data")
            .ConfigureNodes(node =>
            {
                if (node.NodeId == "last") node.ConfigureServices((services, _) =>
                    services.AddSingleton<IHostedService>(new LifecycleProbe(started: startup.Cancel)));
            }).Build();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cluster.StartAsync(startup.Token));
        Assert.True(startup.IsCancellationRequested);
        Assert.DoesNotContain(cluster.Nodes, node => node.IsActive);
    }

    [Theory]
    [InlineData("configure")]
    [InlineData("started")]
    [InlineData("started-and-stop")]
    public async Task Failed_addition_withdraws_membership_and_allows_the_same_API_to_retry(string phase)
    {
        var token = TestContext.Current.CancellationToken;
        var firstAttempt = true;
        await using var cluster = new LakonaTestClusterBuilder()
            .AddNode("first", "data")
            .ConfigureNodes(node =>
            {
                if (node.NodeId != "added" || !firstAttempt) return;
                node.ConfigureServices((services, _) =>
                {
                    if (phase == "configure") throw new InvalidOperationException("configure failure");
                    services.AddSingleton<IHostedService>(_ => new LifecycleProbe(
                        started: () => throw new InvalidOperationException("started failure"),
                        stop: () =>
                        {
                            if (phase == "started-and-stop") throw new IOException("withdraw failure");
                        }));
                });
            }).Build();
        await cluster.StartAsync(token);
        var table = cluster.Node("first").Services.GetRequiredService<IMembershipTable>();

        var error = await Record.ExceptionAsync(() => cluster.StartAdditionalNodeAsync("added", ["data"], token));
        Assert.NotNull(error);
        Assert.Contains(phase == "configure" ? "configure failure" : "started failure", error.ToString());
        if (phase == "started-and-stop") Assert.Contains("withdraw failure", error.ToString());
        var active = Assert.Single((await table.ReadOrCreateAsync(token)).Entries, row => row.Status == MembershipTableStatus.Active);
        Assert.Equal("first", active.Reference.Node.Value);
        Assert.True(Assert.Single(cluster.Nodes).IsActive);

        firstAttempt = false;
        await cluster.StartAdditionalNodeAsync("added", ["data"], token);
        var snapshot = await cluster.WaitForMembershipAsync(token);
        Assert.Equal(2, snapshot.Members.Count(member => member.State == ClusterMemberState.Active));
    }

    [Fact]
    public async Task Stop_and_dispose_errors_are_preserved_while_other_nodes_finish_once()
    {
        var calls = new List<string>();
        var cluster = new LakonaTestClusterBuilder()
            .AddNode("healthy", "data").AddNode("both", "data").AddNode("stop", "data")
            .ConfigureNodes(node => node.ConfigureServices((services, _) =>
                services.AddSingleton<IHostedService>(_ => new LifecycleProbe(
                    stop: () =>
                    {
                        calls.Add(node.NodeId + ":stop");
                        if (node.NodeId != "healthy") throw new IOException("stop failure " + node.NodeId);
                    },
                    dispose: () =>
                    {
                        calls.Add(node.NodeId + ":dispose");
                        if (node.NodeId == "both") throw new IOException("dispose failure both");
                    }))))
            .Build();
        await cluster.StartAsync(TestContext.Current.CancellationToken);
        var error = await Assert.ThrowsAsync<AggregateException>(async () => await cluster.DisposeAsync());
        await cluster.DisposeAsync();

        var reasons = error.Flatten().InnerExceptions.Select(ex => ex.Message).ToArray();
        Assert.Contains("stop failure both", reasons);
        Assert.Contains("dispose failure both", reasons);
        Assert.Contains("stop failure stop", reasons);
        foreach (var id in new[] { "healthy", "both", "stop" })
            Assert.Equal([id + ":stop", id + ":dispose"], calls.Where(call => call.StartsWith(id + ":", StringComparison.Ordinal)));
    }

    private sealed class LifecycleProbe(Action? started = null, Action? stop = null, Action? dispose = null)
        : IHostedLifecycleService, IAsyncDisposable
    {
        public Task StartingAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public Task StartedAsync(CancellationToken cancellationToken)
        {
            started?.Invoke();
            return Task.CompletedTask;
        }
        public Task StoppingAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public Task StopAsync(CancellationToken cancellationToken)
        {
            stop?.Invoke();
            return Task.CompletedTask;
        }
        public Task StoppedAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public ValueTask DisposeAsync()
        {
            dispose?.Invoke();
            return ValueTask.CompletedTask;
        }
    }

    private static async Task<int> RunIsolatedClusterAsync(string key, int delta)
    {
        await using var cluster = ActorCluster();
        await cluster.StartAsync(TestContext.Current.CancellationToken);
        var actors = cluster.Node("data-1").Services.GetRequiredService<IHotfixRuntimeAccessor>()
            .Current.Services.GetRequiredService<ActorAccess>();
        var id = new CounterId(key);
        await actors.Place<CounterActor>(id)
            .EnsureAsync(TestContext.Current.CancellationToken);
        var value = (await CounterCalls.AddAsync(
            actors,
            id,
            delta,
            TestContext.Current.CancellationToken)).Value;
        await actors.Place<CounterActor>(id)
            .DestroyAsync(TestContext.Current.CancellationToken);
        return value;
    }

    private static LakonaTestCluster ActorCluster() =>
        new LakonaTestClusterBuilder()
            .AddNode("data-1", "data")
            .AddNode("gateway-1", "gateway")
            .AddNode("battle-1", "battle")
            .ConfigureNodes(node =>
            {
                node.UseHotfixAssembly(typeof(CounterBehavior).Assembly);
                if (node.Roles.Contains("battle", StringComparer.Ordinal))
                {
                    node.ConfigureServices(static (services, _) =>
                        services.AddSingleton<CounterControl>());
                }
            })
            .Build();

    private sealed class CleanupProbe : IAsyncDisposable
    {
        public bool Disposed { get; private set; }

        public ValueTask DisposeAsync()
        {
            Disposed = true;
            return ValueTask.CompletedTask;
        }
    }

    private sealed class FailingStopHostedService(CleanupProbe probe) : IHostedService
    {
        public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task StopAsync(CancellationToken cancellationToken)
        {
            GC.KeepAlive(probe);
            return Task.FromException(new InvalidOperationException("Expected stop failure."));
        }
    }

    private sealed class StartAndDisposeFailingService : IHostedService, IAsyncDisposable
    {
        public Task StartAsync(CancellationToken cancellationToken) =>
            Task.FromException(new InvalidOperationException("Expected startup failure."));

        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public ValueTask DisposeAsync() =>
            ValueTask.FromException(new InvalidOperationException("Expected cleanup failure."));
    }
}
