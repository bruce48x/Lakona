using System.Reflection;
using Lakona.Game.Server.Hotfix.Abstractions;
using Lakona.Game.Server.Hotfix.Loading;
using Lakona.Game.Server.Hotfix.Scanning;
using Lakona.Rpc.Core;
using Xunit;

namespace Lakona.Game.Server.Hotfix.Generators.Tests;

public interface IManifestProbe
{
    [RpcMethod(37)] ValueTask<int> ReadAsync(int request);
}

public sealed class HotfixManifestTests
{
    private static readonly Dictionary<string, string> Hotfix = new() { ["build_property.LakonaProjectRole"] = "Hotfix" };
    private const string Source = """
        using System.Threading.Tasks;
        using Lakona.Game.Server.Actors;
        using Lakona.Game.Server.Hotfix;
        using Lakona.Game.Server.Hotfix.Abstractions;
        using Lakona.Game.Server.Hotfix.Generators.Tests;
        using Lakona.Game.Server.Hotfix.Timers;
        using Microsoft.Extensions.DependencyInjection;

        [HotfixBehaviorOf(typeof(TypeIdentityActor))]
        public sealed partial class Behavior
        {
            public string Label => "room";
            [ActorIgnore] public int Helper() => 42;
            [ActorStart] public ValueTask Start(TypeIdentityActor actor, ActorStartCall call) => default;
            [ActorStop] public ValueTask Stop(TypeIdentityActor actor, ActorStopCall call) => default;
            [ActorTimer] private ValueTask Tick(TypeIdentityActor actor, TimerTick<int> tick) => default;
            [ActorMethod("echo")] public ValueTask<int> Echo(TypeIdentityActor actor, int[] input) => default;
        }

        [HotfixService(typeof(IManifestProbe))]
        public sealed class Service
        {
            public string Label => "rpc";
            public ValueTask<int> ReadAsync(HotfixServiceCall<int> call) => new ValueTask<int>(42);
        }
        [HotfixStartup]
        public static class Startup
        {
            [HotfixConfigureServices]
            public static void Configure(IServiceCollection services) { }
        }
        """;

    [Fact]
    public async Task Manifest_drives_real_candidate_validation_reload_and_numeric_dispatch()
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(directory.FullName, "Hotfix.dll");
            var compiled = GeneratorTestHost.RunAndEmit(Source, Hotfix, path);
            Assert.Empty(compiled.Result.ErrorDiagnostics);
            Assert.NotNull(compiled.Assembly.GetCustomAttribute<HotfixManifestAttribute>());
            var scan = HotfixBehaviorScanner.Scan(compiled.Assembly);
            Assert.True(scan.Succeeded, string.Join(Environment.NewLine, scan.Diagnostics));
            Assert.Equal("Echo", Assert.Single(scan.Methods).Method.Name);
            var actor = Assert.Single(scan.ActorMethods);
            Assert.Equal("echo", actor.MethodName);
            Assert.Equal(HotfixActorApiMetadata.CreateMethodId(actor.MethodKey), actor.MethodId);
            Assert.Equal("Start", Assert.Single(scan.ActorLifecycles).StartMethodName);
            Assert.Equal("Tick", Assert.Single(scan.TimerMethods).MethodName);
            Assert.Equal(37, Assert.Single(scan.Services).MethodId);

            var token = TestContext.Current.CancellationToken;
            await using var manager = new HotfixManager(new SourceFile(path),
                [typeof(IManifestProbe).Assembly.GetName().Name!], [typeof(IManifestProbe)]);
            var validation = await manager.ValidateAsync(token);
            Assert.True(validation.Succeeded, string.Join(Environment.NewLine, validation.Diagnostics));
            for (var i = 0; i < 2; i++)
            {
                var reload = await manager.ReloadAsync(token);
                Assert.True(reload.Succeeded, string.Join(Environment.NewLine, reload.Diagnostics));
                using var lease = ((IHotfixRuntimeAccessor)manager).AcquireCurrent();
                Assert.Equal(42, await lease.Invoker.InvokeAsync<IManifestProbe, HotfixServiceCall<int>, int>(37, default, token));
            }
            var version = manager.Current.DispatchTableVersion;
            GeneratorTestHost.RunAndEmit("""
                using Lakona.Game.Server.Hotfix.Abstractions;
                [assembly: HotfixManifest(99, 0)]
                """, outputPath: path);
            var rejected = await manager.ReloadAsync(token);
            Assert.False(rejected.Succeeded);
            Assert.Contains(rejected.Diagnostics, d => d.Contains("manifest version 99"));
            Assert.Equal(version, manager.Current.DispatchTableVersion);
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public void Manifest_and_legacy_DLLs_bind_the_same_overloads_without_exposing_helpers_or_hooks()
    {
        var source = Source.Replace("public int Helper() => 42;", """
            public int Helper() => 42;
            public ValueTask Echo(TypeIdentityActor actor, IdentityOuter<int>.Inner<string[]> input) => default;
            """);
        var current = GeneratorTestHost.RunAndEmit(source, Hotfix);
        var legacy = GeneratorTestHost.RunAndEmit(source);
        Assert.Empty(current.Result.ErrorDiagnostics);
        Assert.Empty(legacy.Result.ErrorDiagnostics);
        Assert.Null(legacy.Assembly.GetCustomAttribute<HotfixManifestAttribute>());
        var oldScan = HotfixBehaviorScanner.Scan(legacy.Assembly);
        var newScan = HotfixBehaviorScanner.Scan(current.Assembly);
        Assert.True(oldScan.Succeeded, string.Join(Environment.NewLine, oldScan.Diagnostics));
        Assert.True(newScan.Succeeded, string.Join(Environment.NewLine, newScan.Diagnostics));
        Assert.Equal(2, newScan.ActorMethods.Count);
        Assert.Equal(oldScan.ActorMethods.Select(m => (m.MethodId, m.MethodKey, m.RequestType)).OrderBy(m => m.MethodId),
            newScan.ActorMethods.Select(m => (m.MethodId, m.MethodKey, m.RequestType)).OrderBy(m => m.MethodId));
        Assert.Single(newScan.TimerMethods);
        Assert.Single(newScan.ActorLifecycles);
    }

    [Fact]
    public async Task Lifecycle_only_behavior_cannot_hide_collectible_actor_state()
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(directory.FullName, "Hotfix.dll");
            var compiled = GeneratorTestHost.RunAndEmit("""
                using System.Threading.Tasks;
                using Lakona.Game.Server.Actors;
                using Lakona.Game.Server.Hotfix.Abstractions;
                public sealed class LocalActor : Actor<string> { }
                [HotfixBehaviorOf(typeof(LocalActor))]
                public sealed partial class Hooks
                {
                    [ActorStart] public ValueTask Start(LocalActor self, ActorStartCall call) => default;
                }
                """, Hotfix, path);
            Assert.Empty(compiled.Result.ErrorDiagnostics);
            await using var manager = new HotfixManager(new SourceFile(path));
            var validation = await manager.ValidateAsync(TestContext.Current.CancellationToken);
            Assert.False(validation.Succeeded);
            Assert.Contains(validation.Diagnostics, d => d.Contains("LocalActor") && d.Contains("AssemblyLoadContext"));
        }
        finally { directory.Delete(recursive: true); }
    }

    [Theory]
    [InlineData("ReadAsync", "RenamedAsync")]
    [InlineData("HotfixServiceCall<int>", "HotfixServiceCall<string>")]
    [InlineData("ValueTask<int>", "ValueTask<long>")]
    [InlineData("public ValueTask<int> ReadAsync", "private ValueTask<int> ReadAsync")]
    public void Service_mismatch_is_a_compiler_error(string before, string after)
    {
        var result = GeneratorTestHost.Run(Source.Replace(before, after), Hotfix);
        Assert.DoesNotContain(result.CompilationDiagnostics, d => d.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Error);
        Assert.Contains(result.GeneratorDiagnostics, d => d.Id == "LAKONA20065" && d.Location.IsInSource);
    }

    [Fact]
    public void App_requirements_are_checked_even_when_the_whole_implementation_is_missing()
    {
        var result = GeneratorTestHost.RunWithGeneratedAppReference(
            HotfixGeneratorTests.SharedChatServiceSource(), "public sealed class Unrelated {}", "Lakona.Custom.App", "Game.Hotfix",
            new Dictionary<string, string> { ["build_property.LakonaProjectRole"] = "ServerApp" }, Hotfix);
        Assert.Empty(result.App.ErrorDiagnostics);
        Assert.Contains(result.Hotfix.GeneratorDiagnostics, d => d.Id == "LAKONA20065" && d.GetMessage().Contains("IChatService"));
    }

    [Fact]
    public void App_proxy_and_implementation_must_use_the_same_call_type_even_for_the_same_request()
    {
        var result = GeneratorTestHost.RunWithGeneratedAppReference(
            HotfixGeneratorTests.SharedChatServiceSource(), """
                using System.Threading.Tasks;
                using Shared.Contracts.Chat;
                using Lakona.Game.Server.Hotfix;
                using Lakona.Game.Server.Hotfix.Abstractions;

                [HotfixService(typeof(IChatService))]
                public sealed class Chat
                {
                    public ValueTask BindAsync(HotfixServiceCall<ChatBindRequest> call) => default;
                }
                """, "Host", "Hotfix", new Dictionary<string, string> { ["build_property.LakonaProjectRole"] = "ServerApp" }, Hotfix);

        Assert.Empty(result.App.ErrorDiagnostics);
        Assert.Contains(result.Hotfix.GeneratorDiagnostics, d => d.Id == "LAKONA20065" && d.GetMessage().Contains("ChatServiceCall"));
    }

    [Fact]
    public void Invalid_candidates_do_not_execute_startup_in_either_format()
    {
        foreach (var options in new[] { Hotfix, null })
        {
            var generated = GeneratorTestHost.RunAndEmit(Source.Replace("services) { }",
                "services) => throw new System.Exception(\"should not run\");"), options);
            var scan = HotfixBehaviorScanner.Scan(generated.Assembly, requiredServiceContracts: [typeof(IDisposable)]);
            Assert.Contains(scan.Diagnostics, d => d.Contains("requires exactly one"));
            Assert.DoesNotContain(scan.Diagnostics, d => d.Contains("should not run") || d.Contains("get_Label"));
        }
    }

    [Fact]
    public void Incomplete_manifest_cannot_fall_back_to_scanning()
    {
        var generated = GeneratorTestHost.RunAndEmit("""
            using Lakona.Game.Server.Hotfix.Abstractions;
            [assembly: HotfixManifest(1, 1)]
            """);
        var scan = HotfixBehaviorScanner.Scan(generated.Assembly);
        Assert.False(scan.Succeeded);
        Assert.Contains(scan.Diagnostics, d => d.Contains("Incomplete Hotfix manifest"));
    }

    private sealed class SourceFile(string path) : IHotfixAssemblySource
    {
        public ValueTask<HotfixAssemblySourceResult> ResolveAsync(CancellationToken cancellationToken = default) =>
            new(new HotfixAssemblySourceResult("fixture", path, Path.GetDirectoryName(path)!));
    }
}
