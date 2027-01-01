using Lakona.Game.Abstractions;
using Lakona.Game.Server.Configuration;
using Lakona.Game.Server.ReliablePush;
using Lakona.Game.Server.Sessions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Lakona.Game.Server.Tests.Configuration;

public sealed class ReliablePushOptionsTests
{
    [Theory]
    [InlineData("MaxPendingPerSession", "bad")]
    [InlineData("MaxPendingBytesPerSession", "1.5")]
    [InlineData("MaxPendingBytesPerProcess", "2147483648")]
    [InlineData("MaxPendingPerSession", "0")]
    [InlineData("MaxPendingBytesPerSession", "-1")]
    [InlineData("MaxPendingBytesPerProcess", "0")]
    public void Invalid_limits_have_the_same_configuration_path_at_all_entry_points(string name, string value)
    {
        var path = "Lakona:ReliablePush:" + name;
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            [path] = value
        }).Build();

        Assert.Contains(path, Assert.Throws<InvalidOperationException>(() =>
            LakonaGameRuntimeOptions.FromConfiguration(config)).Message);
        Assert.Contains(path, Assert.Throws<InvalidOperationException>(() =>
            new ServiceCollection().AddLakonaGameServerReliablePush(config)).Message);
        Assert.Contains(path, Assert.Throws<InvalidOperationException>(() =>
            new ServiceCollection().AddLakonaGameServer(config)).Message);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Registration_and_active_replay_buffer_use_the_same_configured_limits(bool full)
    {
        var config = Limits();
        var services = new ServiceCollection();
        if (full) services.AddLakonaGameServer(config);
        else services.AddLakonaGameServerReliablePush(config);
        await using var provider = services.BuildServiceProvider();
        var options = provider.GetRequiredService<ReliablePushOptions>();
        if (full) Assert.Same(options, provider.GetRequiredService<LakonaGameRuntimeOptions>().ReliablePush);
        Assert.Equal((7, 512, 768),
            (options.MaxPendingPerSession, options.MaxPendingBytesPerSession, options.MaxPendingBytesPerProcess));

        var buffer = provider.GetRequiredService<IReliablePushReplayBuffer>();
        var first = new GameSessionKey("owner", "first");
        var second = new GameSessionKey("owner", "second");
        async Task Append(GameSessionKey key) =>
            Assert.NotNull(await buffer.TryPublishAsync(key, "sample", new object(), static () => new(true),
                static _ => default, TestContext.Current.CancellationToken, retainedBytes: 128));

        await Append(first);
        await Append(first);
        Assert.True(buffer.CanReplayFrom(first, 0));
        await Append(first);
        Assert.False(buffer.CanReplayFrom(first, 0));
        Assert.True(buffer.CanReplayFrom(first, 1));

        await Append(second);
        await Append(second);
        Assert.False(buffer.CanReplayFrom(first, 1));
        Assert.True(buffer.CanReplayFrom(second, 0));
    }

    [Fact]
    public void Explicit_registration_keeps_its_override_when_the_host_is_added()
    {
        var config = Limits();
        var services = new ServiceCollection();
        services.AddLakonaGameServerReliablePush(config, options => options.MaxPendingPerSession = 2);
        services.AddLakonaGameServer(config);
        using var provider = services.BuildServiceProvider();
        var effective = provider.GetRequiredService<ReliablePushOptions>();
        Assert.Equal((2, 512, 768),
            (effective.MaxPendingPerSession, effective.MaxPendingBytesPerSession, effective.MaxPendingBytesPerProcess));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new ServiceCollection().AddLakonaGameServerReliablePush(config, options => options.MaxPendingPerSession = 0));
    }

    private static IConfiguration Limits() => new ConfigurationBuilder().AddInMemoryCollection(
        new Dictionary<string, string?>
        {
            ["Lakona:ReliablePush:MaxPendingPerSession"] = "7",
            ["Lakona:ReliablePush:MaxPendingBytesPerSession"] = "512",
            ["Lakona:ReliablePush:MaxPendingBytesPerProcess"] = "768"
        }).Build();
}
