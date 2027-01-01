using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using Lakona.Game.Server.Hotfix.Loading;
using Lakona.Game.Server.Hotfix.Scanning;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Lakona.Game.Server.Hotfix.Tests;

public sealed class ComponentServiceRegistrationTests
{
    [Theory]
    [InlineData("data", "A", "Z")]
    [InlineData("gateway", "A", null)]
    public void Configuration_obeys_component_roles_and_name_order_without_constructing_components(string role, string first, string? last)
    {
        var assembly = Compile("""
            [HotfixComponent] public sealed class A
            {
                public A() => throw new Exception("Component constructed during registration");
                [ComponentConfigureServices] public static void Register(IServiceCollection services, IConfiguration config) =>
                    services.AddSingleton(_ => new RegistrationProbe(config["value"] + ":A"));
            }
            [HotfixComponent, NodeRole("data")] public sealed class Z
            {
                [ComponentConfigureServices] public static void Register(IServiceCollection services, IConfiguration config) =>
                    services.AddSingleton(_ => new RegistrationProbe(config["value"] + ":Z"));
            }
            """);
        var services = new ServiceCollection();
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["value"] = "configured" }).Build();
        using var registration = HotfixComponentRegistration.Configure(services, Bind(assembly, [role]), config);
        RegistrationProbe[] resources;
        using (var root = services.BuildServiceProvider())
        {
            registration.Initialize(root);
            registration.Initialize(root);
            resources = root.GetServices<RegistrationProbe>().ToArray();
            string[] expected = last is null ? ["configured:" + first] : ["configured:" + first, "configured:" + last];
            Assert.Equal(expected, resources.Select(resource => resource.Name));
            Assert.Same(resources[^1], root.GetRequiredService<RegistrationProbe>());
            Assert.Null(root.GetService(assembly.GetType("A")!));
        }
        Assert.All(resources, resource => Assert.Equal(1, resource.Disposals));
    }

    [Theory]
    [InlineData("public sealed class A { [ComponentConfigureServices] public static void Register(IServiceCollection services, IConfiguration config) {} }")]
    [InlineData("[ComponentState] public sealed class A { [ComponentConfigureServices] public static void Register(IServiceCollection services, IConfiguration config) {} }")]
    [InlineData("[HotfixComponent] public sealed class A { [ComponentConfigureServices] public static void Register<T>(IServiceCollection services, IConfiguration config) {} }")]
    [InlineData("[HotfixComponent] public sealed class A { [ComponentConfigureServices] public static void Register(ref IServiceCollection services, IConfiguration config) {} }")]
    public void Compiler_rejects_unrepresentable_registration_hooks(string source)
    {
        var error = Assert.Throws<InvalidOperationException>(() => Compile(source));
        Assert.Contains("LAKONA20066", error.Message);
    }

    [Theory]
    [InlineData("public void Register(IServiceCollection services, IConfiguration config) {}")]
    [InlineData("private static void Register(IServiceCollection services, IConfiguration config) {}")]
    [InlineData("public static int Register(IServiceCollection services, IConfiguration config) => 0;")]
    [InlineData("public static void Register(IServiceCollection services) {}")]
    [InlineData("public static void Register(IConfiguration config, IServiceCollection services) {}")]
    [InlineData("public static void Register(IServiceCollection services, IConfiguration config = null) {}")]
    [InlineData("public static async void Register(IServiceCollection services, IConfiguration config) { await Task.Yield(); }")]
    public void Invalid_hook_is_rejected_before_configuration_even_when_its_role_is_disabled(string method)
    {
        var assembly = Compile("""
            [HotfixComponent] public sealed class A
            {
                [ComponentConfigureServices] public static void Register(IServiceCollection services, IConfiguration config) => throw new Exception("USER_CODE_EXECUTED");
            }
            """ + "[HotfixComponent, NodeRole(\"data\")] public sealed class Z { [ComponentConfigureServices] " + method + " }");
        var error = Assert.Throws<InvalidOperationException>(() => HotfixComponentRegistration.Configure(
            new ServiceCollection(), Bind(assembly, ["gateway"]), new ConfigurationBuilder().Build()));
        Assert.Contains("public static", error.Message);
        Assert.DoesNotContain("USER_CODE_EXECUTED", error.Message);
    }

    [Theory]
    [InlineData("[HotfixComponent] public sealed class A { [ComponentConfigureServices] public static void First(IServiceCollection services, IConfiguration config) {} [ComponentConfigureServices] public static void Second(IServiceCollection services, IConfiguration config) {} }")]
    public void Configuration_requires_one_method_on_a_hotfix_component(string source)
    {
        var error = Assert.Throws<InvalidOperationException>(() => HotfixComponentRegistration.Configure(
            new ServiceCollection(), Bind(Compile(source)), new ConfigurationBuilder().Build()));
        Assert.Contains("HotfixComponent", error.Message);
    }

    [Theory]
    [InlineData("services.AddTransient<RegistrationProbe>();")]
    [InlineData("services.AddScoped<RegistrationProbe>();")]
    [InlineData("services.AddSingleton(\"instance\");")]
    [InlineData("services.AddSingleton<A>();")]
    [InlineData("services.AddSingleton<ComponentProbeState>();")]
    [InlineData("services.AddSingleton(typeof(System.Collections.Generic.List<>), typeof(System.Collections.Generic.List<>));")]
    [InlineData("services.AddKeyedSingleton<RegistrationProbe>(\"key\", (_, _) => new RegistrationProbe(\"keyed\"));")]
    public void Root_registration_rejects_unsupported_lifetimes_types_and_instances(string body)
    {
        var assembly = Compile("[HotfixComponent] public sealed class A { [ComponentConfigureServices] public static void Register(IServiceCollection services, IConfiguration config) { " + body + " } }");
        var error = Assert.Throws<InvalidOperationException>(() => HotfixComponentRegistration.Configure(
            new ServiceCollection(), Bind(assembly), new ConfigurationBuilder().Build()));
        Assert.Contains("unkeyed singleton of closed stable types", error.Message);
    }

    [Theory]
    [InlineData("services.AddSingleton<object>(_ => new A());")]
    [InlineData("services.AddSingleton<Func<string>>(_ => () => \"retained Hotfix callback\");")]
    public void Factory_must_return_a_stable_resource(string body) => AssertInvalidFactory(body);

    private static void AssertInvalidFactory(string body)
    {
        var assembly = Compile("[HotfixComponent] public sealed class A { [ComponentConfigureServices] public static void Register(IServiceCollection services, IConfiguration config) { " + body + " } }");
        var services = new ServiceCollection();
        using var registration = HotfixComponentRegistration.Configure(services, Bind(assembly), new ConfigurationBuilder().Build());
        using var root = services.BuildServiceProvider();
        var error = Assert.Throws<InvalidOperationException>(() => registration.Initialize(root));
        Assert.Contains("stable resource", error.Message);
    }

    [Theory]
    [InlineData("scoped")]
    [InlineData("transient")]
    [InlineData("singleton")]
    [InlineData("collection")]
    public void Initialization_targets_only_the_component_registration(string existing)
    {
        var counter = new RegistrationCounter();
        var services = new ServiceCollection();
        services.AddSingleton(counter);
        var unrelated = 0;
        RegistrationProbe AppFactory(IServiceProvider provider)
        {
            unrelated++;
            return new RegistrationProbe("app");
        }
        switch (existing)
        {
            case "scoped": services.AddScoped<RegistrationProbe>(AppFactory); break;
            case "transient": services.AddTransient<RegistrationProbe>(AppFactory); break;
            case "singleton": services.AddSingleton<RegistrationProbe>(AppFactory); break;
            case "collection": services.AddSingleton<IEnumerable<RegistrationProbe>>([]); break;
        }
        using var registration = HotfixComponentRegistration.Configure(
            services, Bind(Compile(Reloadable("component"))), new ConfigurationBuilder().Build());
        RegistrationProbe resource;
        using (var root = services.BuildServiceProvider(validateScopes: true))
        {
            registration.Initialize(root);
            Assert.Equal(0, unrelated);
            Assert.Equal(1, counter.FactoryCalls);
            resource = root.GetRequiredService<RegistrationProbe>();
            Assert.Equal("component", resource.Name);
            if (existing == "collection") Assert.Empty(root.GetServices<RegistrationProbe>());
        }
        Assert.Equal(1, resource.Disposals);
    }

    [Fact]
    public void Hidden_factories_that_cannot_be_addressed_through_root_DI_fail_during_build()
    {
        var assembly = Compile("""
            [HotfixComponent] public sealed class A
            {
                [ComponentConfigureServices] public static void Register(IServiceCollection services, IConfiguration config)
                {
                    services.AddSingleton(_ => new RegistrationProbe("first"));
                    services.AddSingleton(_ => new RegistrationProbe("last"));
                }
            }
            """);
        var services = new ServiceCollection();
        services.AddSingleton<IEnumerable<RegistrationProbe>>([]);
        var error = Assert.Throws<InvalidOperationException>(() =>
        {
            using var registration = HotfixComponentRegistration.Configure(services, Bind(assembly), new ConfigurationBuilder().Build());
            using var root = services.BuildServiceProvider();
            registration.Initialize(root);
        });
        Assert.Contains(nameof(RegistrationProbe), error.Message);
        Assert.Contains("IEnumerable", error.Message);
    }

    [Fact]
    public void Rejecting_a_borrowed_provider_does_not_dispose_the_root_or_its_services()
    {
        var assembly = Compile("""
            [HotfixComponent] public sealed class A
            {
                [ComponentConfigureServices] public static void Register(IServiceCollection services, IConfiguration config)
                {
                    services.AddSingleton(_ => new RegistrationProbe("created"));
                    services.AddSingleton<object>(provider => provider);
                }
            }
            """);
        var services = new ServiceCollection();
        using var registration = HotfixComponentRegistration.Configure(services, Bind(assembly), new ConfigurationBuilder().Build());
        RegistrationProbe resource;
        using (var root = services.BuildServiceProvider())
        {
            resource = root.GetRequiredService<RegistrationProbe>();
            var error = Assert.Throws<InvalidOperationException>(() => registration.Initialize(root));
            Assert.Contains("stable resource", error.Message);
            Assert.Equal(0, resource.Disposals);
            Assert.Same(resource, root.GetRequiredService<RegistrationProbe>());
        }
        Assert.Equal(1, resource.Disposals);
    }

    [Fact]
    public void Owned_rejection_keeps_validation_and_cleanup_failures()
    {
        var assembly = Compile("""
            [HotfixComponent] public sealed class A
            {
                [ComponentConfigureServices] public static void Register(IServiceCollection services, IConfiguration config) =>
                    services.AddSingleton<object>(p => new RejectedProvider(p.GetRequiredService<RegistrationCounter>()));
            }
            """);
        var counter = new RegistrationCounter();
        var services = new ServiceCollection().AddSingleton(counter);
        using var registration = HotfixComponentRegistration.Configure(services, Bind(assembly), new ConfigurationBuilder().Build());
        using var root = services.BuildServiceProvider();
        var error = Assert.Throws<AggregateException>(() => registration.Initialize(root));
        Assert.Contains("stable resource", error.InnerExceptions[0].Message);
        Assert.Equal("rejection cleanup", error.InnerExceptions[1].Message);
        Assert.Equal(1, counter.FactoryCalls);
    }

    [Theory]
    [InlineData("typeof(A)")]
    [InlineData("typeof(A).Assembly")]
    [InlineData("typeof(A).Module")]
    [InlineData("typeof(A).GetConstructors()[0]")]
    [InlineData("typeof(A).GetMethod(nameof(A.Register))")]
    public void Root_factories_may_not_return_hotfix_metadata(string result) =>
        AssertInvalidFactory("services.AddSingleton<object>(_ => " + result + ");");

    [Fact]
    public void Stable_metadata_remains_supported()
    {
        var assembly = Compile("""
            [HotfixComponent] public sealed class A
            {
                [ComponentConfigureServices] public static void Register(IServiceCollection services, IConfiguration config) =>
                    services.AddSingleton<object>(_ => typeof(string));
            }
            """);
        var services = new ServiceCollection();
        using var registration = HotfixComponentRegistration.Configure(services, Bind(assembly), new ConfigurationBuilder().Build());
        using var root = services.BuildServiceProvider();
        registration.Initialize(root);
        Assert.Same(typeof(string), root.GetRequiredService<object>());
    }

    [Fact]
    public void Failed_factory_preserves_error_and_root_disposes_previously_created_resources()
    {
        var assembly = Compile("""
            [HotfixComponent] public sealed class A
            {
                [ComponentConfigureServices] public static void Register(IServiceCollection services, IConfiguration config)
                {
                    services.AddSingleton(_ => new RegistrationProbe("created"));
                    services.AddSingleton<object>(_ => throw new ArgumentException("broken root resource"));
                }
            }
            """);
        var services = new ServiceCollection();
        using var registration = HotfixComponentRegistration.Configure(services, Bind(assembly), new ConfigurationBuilder().Build());
        var root = services.BuildServiceProvider();
        var error = Assert.Throws<ArgumentException>(() => registration.Initialize(root));
        Assert.Equal("broken root resource", error.Message);
        var created = root.GetRequiredService<RegistrationProbe>();
        root.Dispose();
        Assert.Equal(1, created.Disposals);
    }

    [Fact]
    public async Task Missing_manifest_stops_initial_load_before_component_registration()
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var bytes = CompileBytes("""
                [HotfixComponent] public sealed class Probe
                {
                    [ComponentConfigureServices]
                    public static void Configure(IServiceCollection services, IConfiguration config) =>
                        throw new InvalidOperationException("USER_CODE_EXECUTED");
                }
                """, runGenerator: false);
            File.WriteAllBytes(Path.Combine(directory.FullName, "Hotfix.dll"), bytes);
            var source = new CurrentDirectoryHotfixAssemblySource(directory.FullName, "Hotfix.dll");
            var services = new ServiceCollection();
            var error = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            {
                using var registration = await HotfixComponentRegistration.PrepareAsync(
                    services, new ConfigurationBuilder().Build(), [], source, []);
            });
            Assert.Contains("missing [HotfixManifest]", error.Message);
            Assert.DoesNotContain("USER_CODE_EXECUTED", error.Message);
            Assert.Empty(services);
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public async Task First_assembly_transfers_to_manager_and_root_factory_does_not_pin_retired_generation()
    {
        var directory = Path.Combine(Path.GetTempPath(), "LakonaComponentRegistration", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "Hotfix.dll");
        var source = new CurrentDirectoryHotfixAssemblySource(directory, "Hotfix.dll");
        var names = new[] { typeof(RegistrationProbe).Assembly.GetName().Name! };
        var services = new ServiceCollection();
        var counter = new RegistrationCounter();
        services.AddSingleton(counter);
        File.WriteAllBytes(path, CompileBytes(Reloadable("v1")));
        using var registration = await HotfixComponentRegistration.PrepareAsync(services, new ConfigurationBuilder().Build(), [], source, names);
        services.AddSingleton(_ => registration);
        await using var root = services.BuildServiceProvider();
        _ = root.GetRequiredService<HotfixComponentRegistration>();
        registration.Initialize(root);
        var resource = root.GetRequiredService<RegistrationProbe>();
        try
        {
            await using var manager = new HotfixManager(source, names, rootServices: root);
            // Changing the file before initial activation must not replace the prepared assembly.
            File.WriteAllBytes(path, CompileBytes(Reloadable("v2")));
            Assert.True((await manager.ReloadAsync(TestContext.Current.CancellationToken)).Succeeded);
            Assert.Equal("v1", resource.Name);
            Assert.Equal("v1", ReadVersion(manager));
            var oldContext = RetiredContext(manager);
            Assert.True((await manager.ValidateAsync(TestContext.Current.CancellationToken)).Succeeded);
            Assert.True((await manager.ReloadAsync(TestContext.Current.CancellationToken)).Succeeded);
            Assert.Equal("v2", ReadVersion(manager));
            Assert.Same(resource, ((IHotfixRuntimeAccessor)manager).Current.Services.GetRequiredService<RegistrationProbe>());
            Assert.Equal(1, counter.FactoryCalls);
            for (var attempt = 0; attempt < 30 && oldContext.IsAlive; attempt++)
            {
                GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
                await Task.Delay(10, TestContext.Current.CancellationToken);
            }
            Assert.False(oldContext.IsAlive);
            await manager.DisposeAsync();
            Assert.Equal(0, resource.Disposals);
            await root.DisposeAsync();
            Assert.Equal(1, resource.Disposals);
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference RetiredContext(HotfixManager manager) =>
        new(((IHotfixRuntimeAccessor)manager).Current.LoadContext!);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static string ReadVersion(HotfixManager manager)
    {
        var runtime = ((IHotfixRuntimeAccessor)manager).Current;
        var type = runtime.MainAssembly!.GetType("A")!;
        return (string)type.GetProperty("Version")!.GetValue(runtime.Services.GetRequiredService(type))!;
    }

    private static string Reloadable(string version) => $$"""
        [HotfixComponent] public sealed class A
        {
            public string Version => "{{version}}";
            [ComponentConfigureServices] public static void Configure(IServiceCollection services, IConfiguration config) =>
                services.AddSingleton(provider => { provider.GetRequiredService<RegistrationCounter>().FactoryCalls++; return new RegistrationProbe("{{version}}"); });
        }
        """;

    private static HotfixContractBinding Bind(Assembly assembly, IReadOnlyList<string>? roles = null) =>
        new(assembly, application: null, context: null, roles, states: null);

    private static Assembly Compile(string declarations) => AssemblyLoadContext.Default.LoadFromStream(new MemoryStream(CompileBytes(declarations)));

    private static byte[] CompileBytes(string declarations, bool runGenerator = true)
    {
        var source = """
            using System;
            using System.Reflection;
            using System.Threading.Tasks;
            using Lakona.Game.Server;
            using Lakona.Game.Server.Hotfix;
            using Lakona.Game.Server.Hotfix.Abstractions;
            using Lakona.Game.Server.Hotfix.Tests;
            using Microsoft.Extensions.Configuration;
            using Microsoft.Extensions.DependencyInjection;
            [assembly: AssemblyMetadata("LakonaProjectRole", "Hotfix")]
            """ + declarations;
        var references = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator)
            .Append(typeof(HotfixComponentRegistration).Assembly.Location).Append(typeof(RegistrationProbe).Assembly.Location)
            .Distinct(StringComparer.OrdinalIgnoreCase).Select(file => MetadataReference.CreateFromFile(file));
        var compilation = CSharpCompilation.Create("ComponentRegistration" + Guid.NewGuid().ToString("N"),
            [CSharpSyntaxTree.ParseText(source)], references, new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        using var stream = new MemoryStream();
        var candidate = runGenerator ? HotfixFixtureCompiler.Generate(compilation) : compilation;
        var result = candidate.Emit(stream);
        Assert.True(result.Success, string.Join(Environment.NewLine, result.Diagnostics));
        return stream.ToArray();
    }
}

public sealed class RejectedProvider(RegistrationCounter counter) : IServiceProvider, IAsyncDisposable
{
    public object? GetService(Type serviceType) => null;
    public async ValueTask DisposeAsync()
    {
        await Task.Yield();
        counter.FactoryCalls++;
        throw new IOException("rejection cleanup");
    }
}

public sealed class RegistrationCounter { public int FactoryCalls; }

public sealed class RegistrationProbe(string name) : IDisposable
{
    public string Name { get; } = name;
    public int Disposals { get; private set; }
    public void Dispose() => Disposals++;
}
