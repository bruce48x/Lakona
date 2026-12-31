using System.Reflection;
using System.Runtime.Loader;
using Lakona.Game.Server.Hotfix;
using Lakona.Game.Server.Hotfix.Loading;
using Lakona.Game.Server.Hotfix.Scanning;
using Lakona.Game.Testing;
using Lakona.Game.Testing.Fixtures.App;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Lakona.Game.Server.Tests.Hosting;

public sealed class HotfixApplicationContractTests : IDisposable
{
    private readonly AssemblyLoadContext context = new("test-candidate", isCollectible: true);

    [Theory]
    [InlineData(typeof(LakonaGameServerTests), "Empty", "found 0")]
    [InlineData(typeof(LakonaGameServerTests), "WrongCall", "must accept the ServerApp call type")]
    [InlineData(typeof(BootstrapSnapshotActor), "Unowned", "is not declared by ServerApp")]
    [InlineData(typeof(BootstrapSnapshotActor), "PrivateLifecycle", "must resolve from a shared AssemblyLoadContext")]
    [InlineData(typeof(BootstrapSnapshotActor), "MissingTag", "LakonaBuildTag")]
    [InlineData(typeof(BootstrapSnapshotActor), "WrongTag", "LakonaBuildTag")]
    [InlineData(typeof(BootstrapSnapshotActor), "MissingMarker", "missing [HotfixApplication]")]
    [InlineData(typeof(BootstrapSnapshotActor), "BadHook", "ValueTask(CancellationToken)")]
    [InlineData(typeof(BootstrapSnapshotActor), "Cycle", "Component dependency cycle")]
    public async Task Production_and_in_process_reject_the_same_artifact_before_startup(
        Type appType, string scenario, string diagnostic)
    {
        var application = HotfixApplicationContract.FromApp(appType.Assembly);
        var candidate = LoadCandidate(scenario);
        var source = CreateSource(candidate);
        var services = new ServiceCollection();
        var failure = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
        {
            using var registration = await HotfixComponentRegistration.PrepareAsync(
                services, new ConfigurationBuilder().Build(), ["data"],
                source,
                application.HostAssemblyNames, application);
        });
        Assert.Contains(diagnostic, failure.Message);
        Assert.Empty(services);

        await using var provider = CreateProvider(application, source);
        var token = TestContext.Current.CancellationToken;
        var validation = await provider.GetRequiredService<IHotfixManager>().ValidateAsync(token);
        Assert.False(validation.Succeeded);
        var reason = Assert.Single(validation.Diagnostics);
        Assert.Equal(failure.Message, reason);

        await using var cluster = new LakonaTestClusterBuilder()
            .AddNode("data-1", "data")
            .ConfigureNodes(node => node.UseHotfixAssembly(candidate))
            .Build();
        var error = await Assert.ThrowsAnyAsync<Exception>(() => cluster.StartAsync(token));
        Assert.Contains(reason, error.ToString());
        Assert.DoesNotContain("unexpected Startup", error.ToString());
    }

    [Fact]
    public async Task A_different_app_is_rejected_even_if_the_expected_app_requires_no_services()
    {
        var app = HotfixApplicationContract.FromApp(typeof(BootstrapSnapshotActor).Assembly);
        var candidate = LoadCandidate("Empty");
        Assert.Empty(app.RequiredServices);
        Assert.Throws<InvalidOperationException>(() => HotfixApplicationContract.FromApp(candidate));
        await using var provider = CreateProvider(app, CreateSource(candidate));
        var manager = provider.GetRequiredService<IHotfixManager>();
        var result = await manager.ReloadAsync(TestContext.Current.CancellationToken);
        Assert.False(result.Succeeded);
        Assert.Contains("expected ServerApp", Assert.Single(result.Diagnostics));
    }

    private Assembly LoadCandidate(string scenario) =>
        context.LoadFromAssemblyPath(Path.Combine(AppContext.BaseDirectory, "HotfixContracts", scenario + ".dll"));

    private static CurrentDirectoryHotfixAssemblySource CreateSource(Assembly candidate) =>
        new(Path.GetDirectoryName(candidate.Location)!, Path.GetFileName(candidate.Location));

    private static ServiceProvider CreateProvider(HotfixApplicationContract application, IHotfixAssemblySource source) =>
        new ServiceCollection()
            .AddLakonaGameHotfix(source, application)
            .BuildServiceProvider();

    public void Dispose() => context.Unload();
}
