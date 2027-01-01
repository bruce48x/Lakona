using Lakona.Game.Cluster.Membership;
using Lakona.Game.Server.Actors;
using Lakona.Game.Server.Configuration;
using Lakona.Game.Server.Guardrails;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Lakona.Game.Server.Tests.Configuration;

public sealed class NodeIdentityConfigurationTests
{
    [Theory]
    [InlineData(null, null, "dev-1")]
    [InlineData("slot", null, "slot")]
    [InlineData(null, "compat", "compat")]
    [InlineData("slot", "slot", "slot")]
    public async Task Validation_routing_and_membership_use_one_node(string? node, string? alias, string expected)
    {
        var config = Configuration(node, alias);
        await using var provider = new ServiceCollection().AddLakonaGameServer(config).BuildServiceProvider();
        var runtime = provider.GetRequiredService<LakonaGameRuntimeOptions>();
        var lowLevel = provider.GetRequiredService<ClusterOptions>();
        Assert.Equal(expected, runtime.Node.Id);
        Assert.Equal(expected, lowLevel.NodeId);
        Assert.Equal(expected, provider.GetRequiredService<LocalActorNodeIdentity>().NodeId.Value);
        Assert.True(provider.GetRequiredService<LakonaGameRuntimeValidator>()
            .Validate(runtime, lowLevel, typeof(NodeIdentityConfigurationTests).Assembly.Location).Succeeded);
        var manager = provider.GetRequiredService<MembershipTableManager>();
        Assert.Equal(expected, (await manager.JoinAsync(TestContext.Current.CancellationToken)).Node.Value);
    }

    [Theory]
    [InlineData("a", "b", "Lakona:Cluster:NodeId")]
    [InlineData("a", "A", "Lakona:Node:Id")]
    [InlineData("", null, "Lakona:Node:Id")]
    [InlineData("   ", "slot", "Lakona:Node:Id")]
    [InlineData(null, "", "Lakona:Cluster:NodeId")]
    [InlineData("slot", " ", "Lakona:Cluster:NodeId")]
    public void Invalid_identity_fails_during_binding(string? node, string? alias, string path)
    {
        var error = Assert.Throws<InvalidOperationException>(() =>
            LakonaGameRuntimeOptions.FromConfiguration(Configuration(node, alias)));
        Assert.Contains(path, error.Message);
    }

    [Fact]
    public void Separate_low_level_options_cannot_replace_the_runtime_identity()
    {
        var runtime = LakonaGameRuntimeOptions.FromConfiguration(Configuration("slot", null));
        Assert.Throws<InvalidOperationException>(() => runtime.ToClusterOptions(Configuration(null, "other")));
        var result = new LakonaGameRuntimeValidator().Validate(runtime, new ClusterOptions { NodeId = "other" },
            typeof(NodeIdentityConfigurationTests).Assembly.Location);
        Assert.Contains(result.Diagnostics, error => error.Message.Contains("Lakona:Node:Id")
            && error.Message.Contains("Lakona:Cluster:NodeId"));
    }

    private static IConfiguration Configuration(string? node, string? alias)
    {
        var values = new Dictionary<string, string?>();
        if (node is not null) values["Lakona:Node:Id"] = node;
        if (alias is not null) values["Lakona:Cluster:NodeId"] = alias;
        return new ConfigurationBuilder().AddInMemoryCollection(values).Build();
    }
}
