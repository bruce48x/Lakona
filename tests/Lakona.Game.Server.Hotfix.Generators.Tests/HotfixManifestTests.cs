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
            GeneratorTestHost.RunAndEmit(Source, outputPath: path);
            var invalid = await manager.ValidateAsync(token);
            Assert.False(invalid.Succeeded);
            Assert.Contains(invalid.Diagnostics, d => d.Contains("missing [HotfixManifest]"));
            var missing = await manager.ReloadAsync(token);
            Assert.False(missing.Succeeded);
            Assert.Contains(missing.Diagnostics, d => d.Contains("LakonaProjectRole=Hotfix"));
            Assert.Equal(version, manager.Current.DispatchTableVersion);
            using (var lease = ((IHotfixRuntimeAccessor)manager).AcquireCurrent())
                Assert.Equal(42, await lease.Invoker.InvokeAsync<IManifestProbe, HotfixServiceCall<int>, int>(37, default, token));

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
    public void Manifest_binds_overloads_without_exposing_helpers_or_hooks()
    {
        var source = Source.Replace("public int Helper() => 42;", """
            public int Helper() => 42;
            public ValueTask Echo(TypeIdentityActor actor, IdentityOuter<int>.Inner<string[]> input) => default;
            """);
        var current = GeneratorTestHost.RunAndEmit(source, Hotfix);
        Assert.Empty(current.Result.ErrorDiagnostics);
        var scan = HotfixBehaviorScanner.Scan(current.Assembly);
        Assert.True(scan.Succeeded, string.Join(Environment.NewLine, scan.Diagnostics));
        Assert.Equal(2, scan.ActorMethods.Count);
        Assert.Contains(scan.ActorMethods, m => m.RequestType == typeof(int[]) && m.MethodName == "echo");
        Assert.Contains(scan.ActorMethods, m => m.RequestType == typeof(IdentityOuter<int>.Inner<string[]>) && m.MethodName == "Echo");
        Assert.Equal(2, scan.ActorMethods.Select(m => m.MethodId).Distinct().Count());
        Assert.Single(scan.TimerMethods);
        Assert.Single(scan.ActorLifecycles);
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
    [InlineData("public ValueTask<int> ReadAsync", "public static ValueTask<int> ReadAsync")]
    public void Service_mismatch_is_a_compiler_error(string before, string after)
    {
        var result = GeneratorTestHost.Run(Source.Replace(before, after), Hotfix);
        Assert.DoesNotContain(result.CompilationDiagnostics, d => d.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Error);
        Assert.Contains(result.GeneratorDiagnostics, d => d.Id == "LAKONA20065" && d.Location.IsInSource);
    }

    [Theory]
    [InlineData("[ActorMethod(\"\")]", "LAKONA20046")]
    [InlineData("[ActorMethod(\"wire\"), ActorIgnore]", "LAKONA20047")]
    [InlineData("public ValueTask Call(TypeIdentityActor self, int input, System.Threading.CancellationToken token) => default;", "LAKONA20028")]
    [InlineData("public ValueTask Call(TypeIdentityActor self, Behavior input) => default;", "LAKONA20027")]
    [InlineData("public ValueTask<Behavior> Call(TypeIdentityActor self, int input) => default;", "LAKONA20027")]
    [InlineData("public ValueTask Call(TypeIdentityActor self, System.Collections.Generic.List<Behavior> input) => default;", "LAKONA20027")]
    public void Invalid_actor_declarations_are_rejected_before_manifest_publication(string declaration, string diagnostic)
    {
        var result = GeneratorTestHost.Run(Source.Replace("[ActorMethod(\"echo\")]", declaration), Hotfix);
        Assert.Contains(result.GeneratorDiagnostics, d => d.Id == diagnostic && d.Location.IsInSource);
    }

    [Theory]
    [InlineData("public static void Configure<T>(IServiceCollection services) { }")]
    [InlineData("public static void Configure(ref IServiceCollection services) { }")]
    [InlineData("public static void Configure(in IServiceCollection services) { }")]
    public void Unrepresentable_startup_hooks_are_compiler_errors(string method)
    {
        var result = GeneratorTestHost.Run(Source.Replace("public static void Configure(IServiceCollection services) { }", method), Hotfix);
        Assert.Contains(result.GeneratorDiagnostics, d => d.Id == "LAKONA20066");
    }

    [Fact]
    public void Startup_hooks_require_a_root()
    {
        var result = GeneratorTestHost.Run(Source.Replace("[HotfixStartup]", ""), Hotfix);
        Assert.Contains(result.GeneratorDiagnostics, d => d.Id == "LAKONA20066");
    }

    [Fact]
    public void Empty_hotfix_still_names_its_app_and_ignores_unowned_requirements()
    {
        var options = new Dictionary<string, string> { ["build_property.LakonaProjectRole"] = "ServerApp" };
        var result = GeneratorTestHost.RunWithGeneratedAppReference("", "", "Custom.App", "Game.Hotfix", options, Hotfix);
        Assert.Empty(result.App.ErrorDiagnostics);
        Assert.Empty(result.Hotfix.ErrorDiagnostics);
        Assert.Contains("HotfixApplicationAttribute(typeof(global::Server.App.Generated.HotfixApplicationMarker))", result.Hotfix.GeneratedSource);

        var unrelated = GeneratorTestHost.RunWithReference("", """
            using Lakona.Game.Server.Hotfix.Abstractions;
            [assembly: HotfixRequiredService(typeof(Other.IUnused), typeof(Other.Call<>))]
            namespace Other { public interface IUnused { } public class Call<T> { } }
            """, Hotfix);
        Assert.Empty(unrelated.ErrorDiagnostics);
    }

    [Fact]
    public void Hotfix_requires_one_unambiguous_compiled_app()
    {
        var missing = GeneratorTestHost.RunWithGeneratedAppReference("", "", "Unmarked", "Game.Hotfix", hotfixGlobalOptions: Hotfix);
        Assert.Contains(missing.Hotfix.GeneratorDiagnostics, d => d.Id == "LAKONA20067" && d.GetMessage().Contains("Found 0"));

        var ambiguous = GeneratorTestHost.RunWithReference("", """
            using Lakona.Game.Server.Hotfix.Abstractions;
            [assembly: HotfixApplication(typeof(Other.Marker))]
            namespace Other { public class Marker { } }
            """, Hotfix, "Other.App");
        Assert.Contains(ambiguous.GeneratorDiagnostics, d => d.Id == "LAKONA20067" &&
            d.GetMessage().Contains("Fixture.ServerApp, Other.App"));
    }

    [Fact]
    public void ServerApp_rejects_multiple_direct_shared_projects_and_lists_them_in_stable_order()
    {
        const string marker = "[assembly: System.Reflection.AssemblyMetadata(\"LakonaProjectRole\", \"Shared\")]";
        var options = new Dictionary<string, string>
        {
            ["build_property.LakonaProjectRole"] = "ServerApp",
            ["build_property._LakonaDirectProjectAssemblies"] = "Z.Contracts|A.Contracts|Ordinary"
        };
        var result = GeneratorTestHost.RunWithReferences("", options,
            ("Z.Contracts", marker), ("A.Contracts", marker), ("Ordinary", ""), ("Transitive", marker));
        var error = Assert.Single(result.GeneratorDiagnostics, d => d.Id == "LAKONA20067");
        Assert.Contains("A.Contracts, Z.Contracts", error.GetMessage());
        Assert.DoesNotContain("Transitive", error.GetMessage());
        Assert.DoesNotContain("Ordinary", error.GetMessage());
        Assert.DoesNotContain("HotfixRequiredServiceAttribute", result.GeneratedSource);

        options["build_property._LakonaDirectProjectAssemblies"] = "Z.Contracts";
        var single = GeneratorTestHost.RunWithReferences("", options, ("Z.Contracts", marker), ("A.Contracts", marker));
        Assert.Empty(single.GeneratorDiagnostics);
    }

    [Fact]
    public void Hotfix_cannot_adopt_an_unowned_rpc_from_an_ordinary_reference()
    {
        var result = GeneratorTestHost.RunWithReference("""
            using Lakona.Game.Server.Hotfix;
            using Lakona.Game.Server.Hotfix.Abstractions;
            using Shared.Contracts.Chat;
            [HotfixService(typeof(IChatService))]
            public sealed class Unowned
            {
                public System.Threading.Tasks.ValueTask BindAsync(HotfixServiceCall<ChatBindRequest> call) => default;
            }
            """, HotfixGeneratorTests.SharedChatServiceSource(), Hotfix);
        Assert.Contains(result.GeneratorDiagnostics, d => d.Id == "LAKONA20065" && d.GetMessage().Contains("LakonaProjectRole=Shared"));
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
    public void Missing_manifest_rejects_even_a_filtered_scan_before_startup()
    {
        var generated = GeneratorTestHost.RunAndEmit(Source.Replace("services) { }",
            "services) => throw new System.Exception(\"should not run\");"));
        Assert.Null(generated.Assembly.GetCustomAttribute<HotfixManifestAttribute>());
        var scan = HotfixBehaviorScanner.Scan(generated.Assembly, [generated.Assembly.GetType("Startup")!]);
        Assert.Contains("missing [HotfixManifest]", Assert.Single(scan.Diagnostics));
        Assert.Empty(scan.StartupServices);
    }

    [Fact]
    public void Invalid_contract_prevents_startup()
    {
        var generated = GeneratorTestHost.RunAndEmit(Source.Replace("services) { }",
            "services) => throw new System.Exception(\"should not run\");"), Hotfix);
        var scan = HotfixBehaviorScanner.Scan(generated.Assembly, requiredServiceContracts: [typeof(IDisposable)]);
        Assert.Contains("requires exactly one", Assert.Single(scan.Diagnostics));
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
