using System.Reflection;
using System.Runtime.Loader;
using Lakona.Game.Server.Hotfix;
using Lakona.Game.Server.Hotfix.Loading;
using Lakona.Game.Server.Hotfix.Scanning;
using Lakona.Game.Testing;
using Lakona.Game.Testing.Fixtures.App;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Lakona.Game.Server.Tests.Hosting;

public sealed class HotfixApplicationContractTests : IDisposable
{
    private const string FixtureMarker = "Lakona.Game.Testing.Fixtures.App.Generated.HotfixApplicationMarker";
    private const string TestMarker = "Lakona.Game.Server.Tests.LakonaGameServerTests";
    private readonly DirectoryInfo directory = Directory.CreateTempSubdirectory("LakonaContracts");
    private AssemblyLoadContext? context = new("test-candidate", isCollectible: true);

    [Theory]
    [InlineData(TestMarker, "empty", "found 0")]
    [InlineData(TestMarker, "wrong-call", "must accept the ServerApp call type")]
    [InlineData(FixtureMarker, "unowned", "is not declared by ServerApp")]
    [InlineData(FixtureMarker, "private", "must resolve from a shared AssemblyLoadContext")]
    [InlineData(null, "empty", "missing [HotfixApplication]")]
    [InlineData(FixtureMarker, "bad-hook", "ValueTask(CancellationToken)")]
    [InlineData(FixtureMarker, "cycle", "Component dependency cycle")]
    public async Task Production_and_in_process_reject_the_same_artifact_before_startup(
        string? marker, string scenario, string diagnostic)
    {
        var app = marker == TestMarker ? typeof(LakonaGameServerTests).Assembly : typeof(BootstrapSnapshotActor).Assembly;
        var application = HotfixApplicationContract.FromApp(app);
        var candidate = Compile(marker, scenario);
        var services = new ServiceCollection();
        var failure = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
        {
            using var registration = await HotfixComponentRegistration.PrepareAsync(
                services, new ConfigurationBuilder().Build(), ["data"],
                new CurrentDirectoryHotfixAssemblySource(directory.FullName, "Server.Hotfix.dll"),
                application.HostAssemblyNames, application);
        });
        Assert.Contains(diagnostic, failure.Message);
        Assert.Empty(services);

        await using var provider = CreateProvider(application);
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
        var candidate = Compile(TestMarker, "empty");
        Assert.Empty(app.RequiredServices);
        Assert.Throws<InvalidOperationException>(() => HotfixApplicationContract.FromApp(candidate));
        await using var provider = CreateProvider(app);
        var manager = provider.GetRequiredService<IHotfixManager>();
        var result = await manager.ReloadAsync(TestContext.Current.CancellationToken);
        Assert.False(result.Succeeded);
        Assert.Contains("expected ServerApp", Assert.Single(result.Diagnostics));
    }

    private ServiceProvider CreateProvider(HotfixApplicationContract application)
    {
        var source = new CurrentDirectoryHotfixAssemblySource(directory.FullName, "Server.Hotfix.dll");
        return new ServiceCollection()
            .AddLakonaGameHotfix(source, application)
            .BuildServiceProvider();
    }

    private Assembly Compile(string? marker, string scenario)
    {
        var link = marker is null ? "" : $"[assembly: HotfixApplication(typeof({marker}))]";
        var manifest = scenario switch
        {
            "private" => """
                [assembly: HotfixManifest(1, 3, typeof(Startup), typeof(Resource), typeof(LocalLifecycle))]
                [assembly: HotfixLifecycleContracts(typeof(LocalLifecycle), typeof(ILocalLifecycle))]
                """,
            "wrong-call" or "unowned" => """
                [assembly: HotfixManifest(1, 3, typeof(Startup), typeof(Resource), typeof(Service))]
                [assembly: HotfixEntry(typeof(Service), HotfixEntryKind.Rpc, "Run", typeof(IHotfixServiceCall<int>), RpcMethodId = 1)]
                """,
            "empty" => "[assembly: HotfixManifest(1, 2, typeof(Startup), typeof(Resource))]",
            "bad-hook" => """
                [assembly: HotfixManifest(1, 3, typeof(Startup), typeof(Resource), typeof(BadHook))]
                [assembly: HotfixEntry(typeof(BadHook), HotfixEntryKind.ComponentStart, "Start")]
                """,
            "cycle" => "[assembly: HotfixManifest(1, 2, typeof(Startup), typeof(Resource), typeof(Cyclic))]",
            _ => throw new ArgumentOutOfRangeException(nameof(scenario))
        };
        var contract = scenario == "unowned" ? "IUnowned" : TestMarker + ".GeneratedRequiredServiceForTest";
        var source = $$"""
            using System;
            using System.Threading.Tasks;
            using Lakona.Game.Server.Hotfix;
            using Lakona.Game.Server.Hotfix.Abstractions;
            using Microsoft.Extensions.Configuration;
            using Microsoft.Extensions.DependencyInjection;
            using Lakona.Rpc.Core;
            {{link}}
            {{manifest}}
            [assembly: HotfixEntry(typeof(Startup), HotfixEntryKind.ConfigureServices, "Setup", typeof(IServiceCollection))]
            [assembly: HotfixEntry(typeof(Resource), HotfixEntryKind.ComponentConfigureServices, "Setup", typeof(IServiceCollection), typeof(IConfiguration))]
            [HotfixComponent]
            public sealed class Resource
            {
                [ComponentConfigureServices]
                public static void Setup(IServiceCollection services, IConfiguration configuration) =>
                    throw new Exception("unexpected component registration");
            }
            [HotfixComponent]
            public sealed class BadHook { [ComponentStart] public void Start() { } }
            [HotfixComponent]
            public sealed class Cyclic(Cyclic dependency) { }
            [HotfixStartup]
            public static class Startup
            {
                [HotfixConfigureServices]
                public static void Setup(IServiceCollection services) => throw new Exception("unexpected Startup");
            }
            [RpcService(11)]
            public interface IUnowned { [RpcMethod(1)] ValueTask Run(int request); }
            [HotfixService(typeof({{contract}}))]
            public sealed class Service
            {
                public ValueTask Run(IHotfixServiceCall<int> call) => default;
            }
            public interface ILocalLifecycle { ValueTask Run(HotfixLifecycleCall<int> call); }
            [HotfixLifecycle]
            public sealed class LocalLifecycle : ILocalLifecycle
            {
                public ValueTask Run(HotfixLifecycleCall<int> call) => default;
            }
            """;
        var references = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator)
            .Append(typeof(LakonaGameServerTests).Assembly.Location)
            .Append(typeof(BootstrapSnapshotActor).Assembly.Location)
            .Distinct(StringComparer.OrdinalIgnoreCase).Select(file => MetadataReference.CreateFromFile(file));
        var compilation = CSharpCompilation.Create("Candidate" + Guid.NewGuid().ToString("N"),
            [CSharpSyntaxTree.ParseText(source)], references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        var path = Path.Combine(directory.FullName, "Server.Hotfix.dll");
        var emit = compilation.Emit(path, cancellationToken: TestContext.Current.CancellationToken);
        Assert.True(emit.Success, string.Join(Environment.NewLine, emit.Diagnostics));
        return context!.LoadFromAssemblyPath(path);
    }

    public void Dispose()
    {
        context!.Unload();
        context = null;
        // On Windows the test copy stays mapped until its collectible loader is finalized.
        if (OperatingSystem.IsWindows())
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
        }
        directory.Delete(recursive: true);
    }
}
