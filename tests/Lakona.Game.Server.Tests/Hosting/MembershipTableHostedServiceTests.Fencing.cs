using Lakona.Game.Cluster;
using Lakona.Game.Cluster.Actors;
using Lakona.Game.Cluster.Membership;
using Lakona.Game.Cluster.Rpc;
using Lakona.Game.Server.Actors;
using Lakona.Rpc.Core;
using Lakona.Game.Cluster.Rpc.Membership;
using Lakona.Game.Server.Configuration;
using Lakona.Game.Server.Health;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Lakona.Game.Server.Hosting;

public sealed partial class MembershipTableHostedServiceTests
{
    [Fact]
    public async Task Peer_refresh_rechecks_authority_after_a_read_overlapping_clean_withdrawal()
    {
        var token = TestContext.Current.CancellationToken;
        var table = new FailingMembershipTable(new InMemoryMembershipTable());
        var manager = NewManager(table, "server-1");
        await manager.JoinAsync(token);
        await manager.ActivateAsync(null, [], [], token);
        var fences = 0;
        manager.Fenced += _ => fences++;
        table.Fail = true;
        await Assert.ThrowsAsync<InvalidOperationException>(() => manager.TryRefreshForPeerAsync(token).AsTask());
        table.Fail = false;
        table.BeforeRead = async ct =>
        {
            table.BeforeRead = null;
            await manager.MarkStoppingAsync(ct);
            await manager.MarkDeadAsync(ct);
        };
        Assert.False(await manager.TryRefreshForPeerAsync(token));
        Assert.Null(table.BeforeRead);
        Assert.Equal(0, fences);
        await Assert.ThrowsAsync<ClusterMembershipFencedException>(() => manager.RefreshAsync(token).AsTask());
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public async Task A_replacement_between_write_and_confirmation_invalidates_activation(int replaceAt)
    {
        var token = TestContext.Current.CancellationToken;
        var storage = new InMemoryMembershipTable();
        var table = new FailingMembershipTable(storage);
        using var host = CreateMembershipHost(table);
        var services = host.Services;
        var previous = services.GetRequiredService<MembershipTableManager>();
        var replacement = NewManager(storage, "server-1");
        var activations = 0;
        table.AfterUpdate = async (entry, ct) =>
        {
            if (entry.Status == MembershipTableStatus.Active && ++activations == replaceAt)
                await replacement.JoinAsync(ct);
        };

        if (replaceAt < 3)
            await Assert.ThrowsAsync<ClusterMembershipFencedException>(() => host.StartAsync(token));
        else
        {
            await host.StartAsync(token);
            var refresher = services.GetRequiredService<IClusterNodeDescriptorRefresher>();
            await Assert.ThrowsAsync<ClusterMembershipFencedException>(() => refresher.RefreshAsync(token).AsTask());
        }

        Assert.Equal(replaceAt, activations);
        var rows = await storage.ReadOrCreateAsync(token);
        Assert.Equal(MembershipTableStatus.Dead, rows.Entries.Single(x => x.Reference == previous.Local).Status);
        Assert.Equal(MembershipTableStatus.Joining, rows.Entries.Single(x => x.Reference == replacement.Local).Status);
        Assert.True(services.GetRequiredService<IClusterMembership>().Current.View.Value < rows.Version.Value);
        Assert.NotEmpty(services.GetRequiredService<LakonaServerReadinessState>().Diagnostics);
        Assert.False(services.GetRequiredService<DistributedWorkAdmissionGate>().TryEnter(out _));
        await host.StopAsync(token);
    }

    [Fact]
    public async Task A_later_descriptor_and_an_unrelated_join_are_valid_confirmation()
    {
        var token = TestContext.Current.CancellationToken;
        var storage = new InMemoryMembershipTable();
        var table = new FailingMembershipTable(storage);
        var manager = NewManager(table, "server-1");
        await manager.JoinAsync(token);
        table.AfterUpdate = async (_, ct) =>
        {
            table.AfterUpdate = null;
            await NewManager(storage, "server-2").JoinAsync(ct);
            await manager.ActivateAsync(new Dictionary<string, string> { ["region"] = "west" }, [], [], ct);
        };
        await manager.ActivateAsync(null, [], [], token);
        var entries = (await storage.ReadOrCreateAsync(token)).Entries;
        Assert.Equal("west", entries.Single(x => x.Reference == manager.Local).Labels["region"]);
        await manager.MarkStoppingAsync(token);
        await manager.MarkDeadAsync(token);
        Assert.Equal(MembershipTableStatus.Dead,
            (await storage.ReadOrCreateAsync(token)).Entries.Single(x => x.Reference == manager.Local).Status);
    }

    [Fact]
    public async Task Descriptor_updates_cannot_reactivate_a_stopping_incarnation()
    {
        var token = TestContext.Current.CancellationToken;
        var storage = new InMemoryMembershipTable();
        var manager = NewManager(storage, "server-1");
        await manager.JoinAsync(token);
        await manager.ActivateAsync(null, [], [], token);
        await manager.MarkStoppingAsync(token);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(2));
        await Assert.ThrowsAsync<ClusterMembershipFencedException>(() => manager.ActivateAsync(null, [], [], timeout.Token).AsTask());
        Assert.Equal(MembershipTableStatus.Stopping, Assert.Single((await storage.ReadOrCreateAsync(token)).Entries).Status);
    }

    [Theory]
    [InlineData("gossip")]
    [InlineData("unknown-member")]
    [InlineData("directory")]
    [InlineData("refresh")]
    [InlineData("concurrent")]
    [InlineData("periodic")]
    public async Task Loss_observed_on_any_refresh_fences_before_return_and_stops_outside_the_request(string path)
    {
        var token = TestContext.Current.CancellationToken;
        var storage = new InMemoryMembershipTable();
        var time = new MembershipTestTimeProvider();
        using var host = CreateMembershipHost(storage, time);
        await host.StartAsync(token);
        var services = host.Services;
        var previous = services.GetRequiredService<MembershipTableManager>();
        var gate = services.GetRequiredService<DistributedWorkAdmissionGate>();
        var readiness = services.GetRequiredService<LakonaServerReadinessState>();
        var lifetime = services.GetRequiredService<IHostApplicationLifetime>();
        var probes = services.GetRequiredService<MembershipProbeHandler>();
        var refresher = services.GetRequiredService<IClusterMembershipRefresher>();
        using var directory = new DistributedActorDirectory(services.GetRequiredService<IClusterMembership>(),
            new NoRemoteClients(), services.GetRequiredService<LocalActorNodeIdentity>(), membershipRefresher: refresher);
        await time.WaitForDelayAsync(TimeSpan.FromSeconds(120));
        var other = await NewManager(storage, "server-1").JoinAsync(token);
        var rows = await storage.ReadOrCreateAsync(token);
        Assert.Empty(readiness.Diagnostics);
        Assert.True(gate.TryEnter(out var work));

        var stopping = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        using var registration = lifetime.ApplicationStopping.Register(() =>
        {
            stopping.TrySetResult();
            release.Wait(TimeSpan.FromSeconds(10), token);
        });
        async Task RefreshAsync()
        {
            switch (path)
            {
                case "gossip":
                    await probes.HandleGossipAsync(new MembershipGossipRequest
                    {
                        Cluster = rows.Cluster.Value, MembershipVersion = rows.Version.Value,
                        SourceNodeId = other.Node.Value, SourceIncarnation = other.Incarnation.Value
                    }, token);
                    break;
                case "unknown-member":
                    var reply = await probes.HandleAsync(new MembershipProbeRequest
                    {
                        Cluster = rows.Cluster.Value, TargetNodeId = previous.Local.Node.Value,
                        TargetIncarnation = previous.Local.Incarnation.Value,
                        SourceNodeId = other.Node.Value, SourceIncarnation = other.Incarnation.Value
                    }, token);
                    Assert.Equal(MembershipProbeStatus.Unknown, reply.Status);
                    break;
                case "directory":
                    await directory.EnsureViewAsync(rows.Version, token);
                    break;
                default:
                    await refresher.RefreshAsync(token);
                    break;
            }
        }

        try
        {
            if (path == "periodic")
            {
                time.Advance(TimeSpan.FromSeconds(120));
                await stopping.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
            }
            else
            {
                var requests = Enumerable.Range(0, path == "concurrent" ? 8 : 1).Select(_ => Task.Run(async () =>
                {
                    if (path is "gossip" or "unknown-member")
                        await RefreshAsync();
                    else
                        await Assert.ThrowsAsync<ClusterMembershipFencedException>(RefreshAsync);
                    Assert.False(gate.IsOpen);
                    Assert.NotEmpty(readiness.Diagnostics);
                    var repeated = await Assert.ThrowsAsync<ClusterMembershipFencedException>(
                        () => refresher.RefreshAsync(token).AsTask());
                    Assert.Equal(previous.Local, repeated.SupersededReference);
                }, token));
                await Task.WhenAll(requests).WaitAsync(TimeSpan.FromSeconds(5), token);
            }
            Assert.False(gate.TryEnter(out _));
            Assert.Equal(previous.Local, services.GetRequiredService<LocalActorNodeIdentity>().SupersededReference);
            await Assert.ThrowsAsync<ClusterMembershipFencedException>(() =>
                directory.ResolveAsync(ActorId.From("superseded/old"), token).AsTask());
            Assert.NotEmpty(readiness.Diagnostics);
            Assert.Throws<InvalidOperationException>(gate.Open);
            await stopping.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
        }
        finally
        {
            gate.Exit(work);
            release.Set();
        }

        await host.StopAsync(token);
        Assert.Equal(MembershipTableStatus.Joining,
            (await storage.ReadOrCreateAsync(token)).Entries.Single(x => x.Reference == other).Status);
    }

    [Fact]
    public async Task Safety_expiry_is_visible_to_shutdown_callbacks_without_claiming_replacement()
    {
        var token = TestContext.Current.CancellationToken;
        var time = new MembershipTestTimeProvider();
        var table = new FailingMembershipTable(new InMemoryMembershipTable());
        using var host = CreateMembershipHost(table, time);
        await host.StartAsync(token);
        var identity = host.Services.GetRequiredService<LocalActorNodeIdentity>();
        var lifetime = host.Services.GetRequiredService<IHostApplicationLifetime>();
        NodeReference? observed = null;
        using var registration = lifetime.ApplicationStopping.Register(() =>
            observed = identity.SafetyWindowExpiredReference);
        await time.WaitForDelayAsync(TimeSpan.FromSeconds(120));
        table.Fail = true;
        time.Advance(TimeSpan.FromSeconds(181));
        await host.Services.GetRequiredService<MembershipTableHostedService>().ExecuteTask!
            .WaitAsync(TimeSpan.FromSeconds(5), token);
        Assert.NotNull(observed);
        Assert.Equal(identity.Reference, observed);
        Assert.Null(identity.SupersededReference);
        table.Fail = false;
        await host.StopAsync(token);
        Assert.Equal(identity.Reference, identity.SafetyWindowExpiredReference);
    }

    [Fact]
    public async Task An_unavailable_read_is_not_proof_of_replacement()
    {
        var token = TestContext.Current.CancellationToken;
        var table = new FailingMembershipTable(new InMemoryMembershipTable());
        using var host = CreateMembershipHost(table);
        await host.StartAsync(token);
        var manager = host.Services.GetRequiredService<MembershipTableManager>();
        table.Fail = true;
        await Assert.ThrowsAsync<InvalidOperationException>(() => manager.RefreshAsync(token).AsTask());
        table.Fail = false;
        await manager.RefreshAsync(token);
        Assert.True(host.Services.GetRequiredService<DistributedWorkAdmissionGate>().IsOpen);
        Assert.Empty(host.Services.GetRequiredService<LakonaServerReadinessState>().Diagnostics);
        await host.StopAsync(token);
    }

    [Fact]
    public async Task Startup_publishes_nonempty_capabilities_while_local_admission_is_closed()
    {
        var token = TestContext.Current.CancellationToken;
        var storage = new InMemoryMembershipTable();
        var table = new FailingMembershipTable(storage);
        using var host = CreateMembershipHost(table);
        var gate = host.Services.GetRequiredService<DistributedWorkAdmissionGate>();
        host.Services.GetRequiredService<StartupActorDescriptorCatalog>().Replace(
            [new StartupActorDescriptor("test", "policy", "build-1")]);
        var observed = new List<(int Count, bool IsOpen)>();
        table.AfterUpdate = (row, _) =>
        {
            if (row.Status == MembershipTableStatus.Active)
                observed.Add((row.StartupActors.Count, gate.IsOpen));
            return default;
        };

        await host.StartAsync(token);
        try
        {
            Assert.Equal([(0, false), (1, false)], observed);
            Assert.True(gate.IsOpen);
            var row = Assert.Single((await storage.ReadOrCreateAsync(token)).Entries);
            Assert.Equal("test", Assert.Single(row.StartupActors).Actor);
        }
        finally { await host.StopAsync(CancellationToken.None); }
    }

    private sealed class NoRemoteClients : IClusterClientFactory
    {
        public ValueTask<IRpcClient> GetClientAsync(RouteLocation target, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("No outbound requests are expected while catching up.");
    }

    private static MembershipTableManager NewManager(IMembershipTable table, string name, ClusterMembershipState? state = null) =>
        new(new NodeId(name), NodeIncarnationId.New(), new NodeEndpoint("tcp://127.0.0.1:21001"),
            new ClusterBuildTag("TestBuild1"), table, state ?? new ClusterMembershipState());

    private static IHost CreateMembershipHost(
        IMembershipTable table, TimeProvider? time = null, ILogger<MembershipTableHostedService>? logger = null)
    {
        var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { DisableDefaults = true });
        var membership = new ClusterMembershipState();
        builder.Services.AddSingleton(new LakonaGameRuntimeOptions
        {
            Node = new LakonaGameNodeOptions { Id = "server-1" },
            Cluster = new LakonaGameClusterOptions
            {
                Endpoint = "tcp://127.0.0.1:21001",
                Membership = new LakonaGameMembershipOptions { TableRefreshSeconds = 120, IAmAliveSeconds = 180 }
            }
        });
        if (time is not null) builder.Services.AddSingleton(time);
        if (logger is not null) builder.Services.AddSingleton(logger);
        builder.Services.AddSingleton<IClusterMembership>(membership);
        builder.Services.AddSingleton(NewManager(table, "server-1", membership));
        builder.Services.AddSingleton<IClusterMembershipRefresher>(sp => sp.GetRequiredService<MembershipTableManager>());
        builder.Services.AddSingleton<IMembershipProbeTransport>(new SingleNodeProbeTransport());
        builder.Services.AddSingleton<MembershipProbeHandler>();
        builder.Services.AddSingleton<DistributedWorkAdmissionGate>();
        builder.Services.AddSingleton<LakonaServerReadinessState>();
        builder.Services.AddSingleton<StartupActorDescriptorCatalog>();
        builder.Services.AddSingleton(new ClusterShutdownStatus());
        builder.Services.AddSingleton(new LocalActorNodeIdentity(new NodeId("server-1")));
        builder.Services.AddSingleton<MembershipTableHostedService>();
        builder.Services.AddHostedService(sp => sp.GetRequiredService<MembershipTableHostedService>());
        builder.Services.AddSingleton<IClusterNodeDescriptorRefresher, ClusterMembershipDescriptorRefresher>();
        builder.Services.AddHostedService<LakonaServerStartupHostedService>();
        return builder.Build();
    }
}
