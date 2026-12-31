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
using Xunit;

namespace Lakona.Game.Server.Hosting;

public sealed partial class MembershipTableHostedServiceTests
{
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

    private static MembershipTableManager NewManager(IMembershipTable table, string name, ClusterMembershipState? state = null) =>
        new(new NodeId(name), NodeIncarnationId.New(), new NodeEndpoint("tcp://127.0.0.1:21001"),
            new ClusterBuildTag("TestBuild1"), table, state ?? new ClusterMembershipState());

    private static IHost CreateMembershipHost(IMembershipTable table, TimeProvider? time = null)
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
        builder.Services.AddSingleton<IClusterMembership>(membership);
        builder.Services.AddSingleton(NewManager(table, "server-1", membership));
        builder.Services.AddSingleton<IClusterMembershipRefresher>(sp => sp.GetRequiredService<MembershipTableManager>());
        builder.Services.AddSingleton<IMembershipProbeTransport>(new SingleNodeProbeTransport());
        builder.Services.AddSingleton<MembershipProbeHandler>();
        builder.Services.AddSingleton<DistributedWorkAdmissionGate>();
        builder.Services.AddSingleton<LakonaServerReadinessState>();
        builder.Services.AddSingleton<MembershipTableHostedService>();
        builder.Services.AddHostedService(sp => sp.GetRequiredService<MembershipTableHostedService>());
        builder.Services.AddSingleton<IClusterNodeDescriptorRefresher, ClusterMembershipDescriptorRefresher>();
        builder.Services.AddHostedService<LakonaServerStartupHostedService>();
        return builder.Build();
    }
}
