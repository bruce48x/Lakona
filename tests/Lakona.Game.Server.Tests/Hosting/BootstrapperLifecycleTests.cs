using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.Loader;
using Lakona.Game.Cluster.Membership;
using Lakona.Game.Server.Health;
using Lakona.Game.Server.Hosting;
using Lakona.Game.Server.Hotfix.Abstractions;
using Lakona.Game.Server.Hotfix;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Xunit;
using Lakona.Game.Server.Actors;
using Lakona.Game.Testing.Fixtures.App;

namespace Lakona.Game.Server.Tests.Hosting;

public sealed partial class BootstrapperLifecycleTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Serializer_factory_failure_during_public_build_releases_prior_instances(bool failCleanup)
    {
        await using var fixture = new Fixture();
        var first = new EndpointSerializerLifetimeTests.AsyncSerializer
        {
            Failure = failCleanup ? new InvalidOperationException("serializer cleanup failed") : null
        };
        var second = new EndpointSerializerLifetimeTests.SyncSerializer();
        var failure = new InvalidOperationException("serializer factory failed");
        var error = await Record.ExceptionAsync(() => fixture.BuildAsync(FreePort(), services => services
            .AddLakonaEndpointSerializer("first", () => first)
            .AddLakonaEndpointSerializer("alias", () => first)
            .AddLakonaEndpointSerializer("second", () => second)
            .AddLakonaEndpointSerializer("broken", () => throw failure)));
        if (failCleanup)
        {
            var errors = Assert.IsType<AggregateException>(error).Flatten().InnerExceptions;
            Assert.Contains(failure, errors);
            Assert.Contains(first.Failure!, errors);
        }
        else Assert.Same(failure, error);
        Assert.Equal(1, first.AsyncDisposals);
        Assert.Equal(1, second.SyncDisposals);
    }

    [Fact]
    public async Task Public_host_keeps_serializer_until_shutdown_and_disposes_it_once()
    {
        await using var fixture = new Fixture();
        var serializer = new EndpointSerializerLifetimeTests.AsyncSerializer();
        var host = await fixture.BuildAsync(FreePort(), services => services
            .AddLakonaEndpointSerializer("owned", () => serializer)
            .AddLakonaEndpointSerializer("alias", () => serializer));
        try
        {
            await host.StartAsync(TestContext.Current.CancellationToken);
            Assert.Equal(0, serializer.AsyncDisposals);
            var registry = host.Services.GetRequiredService<LakonaEndpointRuntimeRegistry>();
            Assert.Same(serializer, registry.GetEndpointSerializer("owned"));
        }
        finally { await StopAndDisposeAsync(host); }
        await ((IAsyncDisposable)host).DisposeAsync();
        Assert.Equal(1, serializer.AsyncDisposals);
    }

    [Fact]
    public async Task Game_host_rejects_rpc_exception_handler_in_App_services()
    {
        await using var fixture = new Fixture();
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            fixture.BuildAsync(FreePort(), services =>
                services.AddSingleton<Lakona.Rpc.Server.RpcServiceExceptionHandler>(_ => 1000)));
        Assert.Contains("Server.Hotfix", error.Message);
        Assert.Contains("[HotfixConfigureServices]", error.Message);
    }

    [Theory]
    [InlineData("heartbeat", "LAKONA10092", true)]
    [InlineData("cluster", "LAKONA10043", true)]
    [InlineData("path", "LAKONA10025", true)]
    [InlineData("duplicate", "LAKONA10024", true)]
    [InlineData("missing", "LAKONA10020", false)]
    [InlineData("serializer", "LAKONA10028", false)]
    [InlineData("service", "LAKONA10030", false)]
    [InlineData("exclude", "LAKONA10030", false)]
    public async Task Invalid_runtime_preempts_resource_factories(string scenario, string code, bool pure)
    {
        await using var fixture = new Fixture();
        fixture.Probe.FailFactory = true;
        var values = new Dictionary<string, string?>
        {
            ["Lakona:Endpoints:7:Transport"] = "tcp",
            ["Lakona:Endpoints:7:Serializer"] = "custom",
            ["Lakona:Endpoints:7:Host"] = "127.0.0.1",
            ["Lakona:Endpoints:7:Port"] = "124"
        };
        switch (scenario)
        {
            case "heartbeat": values["Lakona:Heartbeat:Timeout"] = "00:00:01"; break;
            case "cluster": values["Lakona:Cluster:Endpoint"] = "udp://127.0.0.1:21001"; break;
            case "path": values["Lakona:Endpoints:7:Path"] = "/unexpected"; break;
            case "duplicate": values["Lakona:Endpoints:8:Transport"] = "Tcp"; break;
            case "service": values["Lakona:Endpoints:7:RpcServices:4"] = "unregistered"; break;
            case "exclude": values["Lakona:Endpoints:7:ExcludeRpcServices:4"] = "unregistered"; break;
        }
        var factories = 0;
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.BuildAsync(FreePort(), services =>
        {
            if (scenario != "missing")
                services.AddLakonaEndpointTransport("tcp", _ => throw new InvalidOperationException("unexpected acceptor"));
            if (scenario != "serializer")
                services.AddLakonaEndpointSerializer("custom", () =>
                {
                    factories++;
                    return new EndpointSerializerLifetimeTests.SyncSerializer();
                });
        }, values));
        Assert.Contains(code, error.Message);
        if (scenario == "duplicate") Assert.Contains("Lakona:Endpoints:8:Transport", error.Message);
        if (scenario == "service") Assert.Contains("Lakona:Endpoints:7:RpcServices:4", error.Message);
        if (scenario == "exclude") Assert.Contains("Lakona:Endpoints:7:ExcludeRpcServices:4", error.Message);
        if (pure) Assert.Equal(0, fixture.Probe.Registrations);
        Assert.Equal(0, factories);
        Assert.Null(fixture.Probe.Resource);
        Assert.Equal(0, fixture.Probe.Starts);
    }

    [Fact]
    public async Task Invalid_actor_contract_fails_build_before_component_registration_or_root_factories()
    {
        await using var fixture = new Fixture(invalidStartArgs: true);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.BuildAsync(FreePort()));
        Assert.Contains(typeof(InvalidBootstrapStartArgs).FullName!, error.Message);
        Assert.Contains(typeof(InvalidBootstrapStartArgs).Assembly.GetName().Name!, error.Message);
        Assert.Contains("missing [MemoryPackable]", error.Message);
        Assert.Equal(0, fixture.Probe.Registrations);
        Assert.Null(fixture.Probe.Resource);
    }

    [Fact]
    public async Task Public_host_loads_typed_start_and_preserves_nested_data_through_real_activation()
    {
        await using var fixture = new Fixture();
        var host = await fixture.BuildAsync(FreePort());
        var ct = TestContext.Current.CancellationToken;
        try
        {
            Assert.Equal(1, fixture.Probe.Registrations);
            Assert.Equal(0, fixture.Probe.StartupCallsAtBuild);
            await host.StartAsync(ct);
            Assert.Equal(1, fixture.Probe.Registrations);
            Assert.Equal(1, fixture.Probe.StartupCallsAtStart);
            Assert.NotNull(host.Services.GetRequiredService<IHotfixManager>().Current.LoadedAtUtc);
            var placement = new ActorPlacement<BootstrapSnapshotActor, string>(host.Services.GetRequiredService<IActorPlacementService>(), "snapshot");
            var input = new BootstrapStartArgs { Snapshot = new BootstrapSnapshot { Name = "hero", Items = [3, 5], Scores = new() { ["level"] = 9 } } };
            await placement.EnsureAsync(input, ct);
            input.Snapshot.Items[0] = 99;
            await placement.EnsureAsync(new BootstrapStartArgs { Snapshot = new() { Name = "ignored" } }, ct);
            var runtime = host.Services.GetRequiredService<IActorRuntime>();
            var actorId = Assert.Single(runtime.GetActiveActorIds(typeof(BootstrapSnapshotActor)));
            var snapshot = await runtime.AskAsync<BootstrapSnapshotActor, BootstrapSnapshot>(actorId,
                (actor, _) => new ValueTask<BootstrapSnapshot>(actor.Snapshot!), ct);
            Assert.Equal("hero", snapshot.Name);
            Assert.Equal(new[] { 3, 5 }, snapshot.Items);
            Assert.Equal(9, snapshot.Scores["level"]);
            Assert.Equal(1, fixture.Probe.ActorStarts);
            await placement.DestroyAsync(ct);
            await Assert.ThrowsAsync<InvalidOperationException>(async () =>
                await placement.EnsureAsync(new BootstrapStartArgs { Fail = true }, ct));
            Assert.Empty(runtime.GetActiveActorIds(typeof(BootstrapSnapshotActor)));
            await placement.EnsureAsync(new BootstrapStartArgs { Snapshot = new() { Name = "retry" } }, ct);
            Assert.Equal(3, fixture.Probe.ActorStarts);
            actorId = Assert.Single(runtime.GetActiveActorIds(typeof(BootstrapSnapshotActor)));
            Assert.Equal("retry", await runtime.AskAsync<BootstrapSnapshotActor, string>(actorId,
                (actor, _) => new ValueTask<string>(actor.Snapshot!.Name), ct));
        }
        finally { await StopAndDisposeAsync(host); }
    }

    [Fact]
    public async Task Stable_component_services_are_configured_before_host_build_and_owned_by_root()
    {
        await using var fixture = new Fixture();
        var host = await fixture.BuildAsync(FreePort());
        var resource = host.Services.GetRequiredService<RegisteredResource>();
        Assert.Equal("lifecycle-test", resource.NodeId);
        Assert.Equal(0, fixture.Probe.Starts);
        Assert.Equal(0, resource.Disposals);
        await ((IAsyncDisposable)host).DisposeAsync();
        Assert.Equal(1, resource.Disposals);
        Assert.Equal(1, fixture.Probe.Unloads);
        Assert.NotNull(fixture.Probe.PreparedContext);
        for (var attempt = 0; attempt < 30 && fixture.Probe.PreparedContext.IsAlive; attempt++)
        {
            GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
            await Task.Delay(10, TestContext.Current.CancellationToken);
        }
        Assert.False(fixture.Probe.PreparedContext.IsAlive);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Root_factory_failure_releases_prior_async_resource_and_prepared_context(bool failCleanup)
    {
        await using var fixture = new Fixture();
        fixture.Probe.FailFactory = true;
        fixture.Probe.FailResourceDispose = failCleanup;
        var error = await Assert.ThrowsAnyAsync<Exception>(() => fixture.BuildAsync(FreePort()));
        Assert.Contains("root factory failed", error.ToString());
        if (failCleanup)
        {
            var aggregate = Assert.IsType<AggregateException>(error);
            Assert.Contains(aggregate.InnerExceptions, item => item.Message == "root factory failed");
            Assert.Contains("resource cleanup failed", aggregate.ToString());
        }
        else Assert.IsType<InvalidOperationException>(error);
        Assert.NotNull(fixture.Probe.Resource);
        Assert.Equal(1, fixture.Probe.Resource.Disposals);
        Assert.Equal(1, fixture.Probe.Unloads);
        Assert.Equal(0, fixture.Probe.Starts);
        Assert.Equal(0, fixture.Probe.Stops);
    }

    [Fact]
    public async Task Async_component_start_completes_before_publication_and_readiness()
    {
        await using var fixture = new Fixture();
        fixture.Probe.BlockStart = true;
        var host = await fixture.BuildAsync(FreePort());
        var starting = host.StartAsync(TestContext.Current.CancellationToken);
        try
        {
            await fixture.Probe.StartEntered.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            Assert.False(starting.IsCompleted);
            Assert.Null(host.Services.GetRequiredService<IHotfixManager>().Current.LoadedAtUtc);
            Assert.False(host.Services.GetRequiredService<LakonaGameReadinessEvaluator>().Evaluate().Succeeded);
            Assert.False(host.Services.GetRequiredService<DistributedWorkAdmissionGate>().IsOpen);
            fixture.Probe.StartRelease.TrySetResult();
            await starting.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
            Assert.NotNull(host.Services.GetRequiredService<IHotfixManager>().Current.LoadedAtUtc);
            Assert.True(host.Services.GetRequiredService<LakonaGameReadinessEvaluator>().Evaluate().Succeeded);
        }
        finally
        {
            fixture.Probe.StartRelease.TrySetResult();
            try { await starting; }
            finally { await StopAndDisposeAsync(host); }
        }
    }

    [Fact]
    public async Task Async_component_stop_completes_before_generation_and_root_resource_disposal()
    {
        await using var fixture = new Fixture();
        var host = await fixture.BuildAsync(FreePort());
        await host.StartAsync(TestContext.Current.CancellationToken);
        fixture.Probe.BlockStop = true;
        var stopping = host.StopAsync(TestContext.Current.CancellationToken);
        try
        {
            await fixture.Probe.StopEntered.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            Assert.False(stopping.IsCompleted);
            Assert.Equal(0, fixture.Probe.GenerationDisposals);
            Assert.Equal(0, fixture.Probe.Resource!.Disposals);
            fixture.Probe.StopRelease.TrySetResult();
            await stopping.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
            Assert.Equal(1, fixture.Probe.GenerationDisposals);
            Assert.Equal(0, fixture.Probe.Resource.Disposals);
        }
        finally
        {
            fixture.Probe.StopRelease.TrySetResult();
            try { await stopping; }
            finally { await ((IAsyncDisposable)host).DisposeAsync(); }
        }
        Assert.Equal(1, fixture.Probe.Resource.Disposals);
    }

    [Fact]
    public async Task Http_bind_failure_never_publishes_ready_and_runner_stops_started_components()
    {
        using var blocker = new TcpListener(IPAddress.Loopback, 0);
        blocker.Start();
        await using var fixture = new Fixture();
        var host = await fixture.BuildAsync(((IPEndPoint)blocker.LocalEndpoint).Port);
        var readiness = host.Services.GetRequiredService<LakonaGameReadinessEvaluator>();
        var admission = host.Services.GetRequiredService<DistributedWorkAdmissionGate>();

        await Assert.ThrowsAnyAsync<IOException>(() => LakonaGameServerRunner.RunAsync(host));

        Assert.False(readiness.Evaluate().Succeeded);
        Assert.False(admission.IsOpen);
        Assert.Equal(1, fixture.Probe.Starts);
        Assert.Equal(1, fixture.Probe.Stops);
    }

    [Fact]
    public async Task Admission_waits_for_all_hosted_services_and_closes_before_their_stop()
    {
        await using var fixture = new Fixture();
        var host = await fixture.BuildAsync(FreePort(), services =>
            services.AddSingleton<IHostedService, ObserveAdmissionService>());
        try
        {
            await host.StartAsync(TestContext.Current.CancellationToken);
            Assert.True(host.Services.GetRequiredService<LakonaGameReadinessEvaluator>().Evaluate().Succeeded);
            Assert.True(fixture.Probe.ObservedStart);
            await host.StopAsync(TestContext.Current.CancellationToken);
            Assert.True(fixture.Probe.ObservedStop);
            Assert.Equal(1, fixture.Probe.Stops);
        }
        finally
        {
            await host.StopAsync(CancellationToken.None);
            await ((IAsyncDisposable)host).DisposeAsync();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Public_host_keeps_real_HTTP_and_admission_closed_until_final_started_callback(bool fail)
    {
        var token = TestContext.Current.CancellationToken;
        await using var fixture = new Fixture();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var error = new InvalidOperationException("late startup failure");
        var observer = new HostedLifecycleProbe(started: async ct =>
        {
            entered.TrySetResult();
            await release.Task.WaitAsync(ct);
            if (fail) throw error;
        });
        var port = FreePort();
        var host = await fixture.BuildAsync(port, services => services.AddSingleton<IHostedService>(observer));
        var admission = host.Services.GetRequiredService<DistributedWorkAdmissionGate>();
        var lifetime = host.Services.GetRequiredService<IHostApplicationLifetime>();
        using var client = new HttpClient(new SocketsHttpHandler { UseProxy = false });
        var endpoint = $"http://127.0.0.1:{port}/_lakona/health/ready";
        var startup = host.StartAsync(token);
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(15), token);
            Assert.False(lifetime.ApplicationStarted.IsCancellationRequested);
            Assert.False(admission.TryEnter(out _));
            using var pending = await client.GetAsync(endpoint, token);
            Assert.Equal(HttpStatusCode.ServiceUnavailable, pending.StatusCode);

            release.TrySetResult();
            if (fail) Assert.Same(error, await Record.ExceptionAsync(() => startup));
            else await startup;
            using var after = await client.GetAsync(endpoint, token);
            Assert.Equal(fail ? HttpStatusCode.ServiceUnavailable : HttpStatusCode.OK, after.StatusCode);
            Assert.Equal(!fail, admission.IsOpen);
            Assert.Equal(!fail, lifetime.ApplicationStarted.IsCancellationRequested);
        }
        finally
        {
            release.TrySetResult();
            await Record.ExceptionAsync(() => startup);
            await StopAndDisposeAsync(host);
        }
        Assert.Equal(1, fixture.Probe.Stops);
    }

    [Fact]
    public async Task Later_start_failure_preserves_original_error_when_component_rollback_fails()
    {
        await using var fixture = new Fixture();
        fixture.Probe.FailStop = true;
        var host = await fixture.BuildAsync(FreePort(), services =>
            services.AddSingleton<IHostedService, FailingService>());

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            LakonaGameServerRunner.RunAsync(host));

        Assert.Equal("later startup failed", exception.Message);
        Assert.Equal(1, fixture.Probe.Starts);
        Assert.Equal(1, fixture.Probe.Stops);
    }

    public sealed class LifecycleProbe
    {
        public int Registrations, Starts, Stops, ActorStarts;
        public int StartupCallsAtBuild = -1, StartupCallsAtStart = -1;
        public bool FailStop, ObservedStart, ObservedStop;
        public bool FailFactory, FailResourceDispose, BlockStart, BlockStop;
        public int Unloads, GenerationDisposals;
        public RegisteredResource? Resource;
        public WeakReference? PreparedContext;
        public TaskCompletionSource StartEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource StartRelease { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource StopEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource StopRelease { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    public sealed class RegisteredResource(string nodeId) : IAsyncDisposable
    {
        public string NodeId { get; } = nodeId;
        public int Disposals;
        public bool FailDispose;
        public async ValueTask DisposeAsync()
        {
            await Task.Yield();
            Disposals++;
            if (FailDispose) throw new InvalidOperationException("resource cleanup failed");
        }
    }

    private sealed class ObserveAdmissionService(
        DistributedWorkAdmissionGate admission,
        LakonaGameReadinessEvaluator readiness,
        LifecycleProbe probe) : IHostedService
    {
        public Task StartAsync(CancellationToken cancellationToken)
        {
            Assert.False(admission.IsOpen);
            Assert.False(readiness.Evaluate().Succeeded);
            probe.ObservedStart = true;
            return Task.CompletedTask;
        }

        public Task StopAsync(CancellationToken cancellationToken)
        {
            Assert.False(admission.IsOpen);
            Assert.False(readiness.Evaluate().Succeeded);
            probe.ObservedStop = true;
            return Task.CompletedTask;
        }
    }

    private sealed class FailingService : IHostedService
    {
        public Task StartAsync(CancellationToken cancellationToken) =>
            throw new InvalidOperationException("later startup failed");
        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private sealed class Fixture : IAsyncDisposable
    {
        private readonly string directory = Path.Combine(Path.GetTempPath(), "LakonaHostLifecycle", Guid.NewGuid().ToString("N"));
        public LifecycleProbe Probe { get; } = new();

        public Fixture(bool invalidStartArgs = false)
        {
            _ = typeof(HotfixComponentAttribute).Assembly;
            Directory.CreateDirectory(Path.Combine(directory, "hotfix"));
            File.WriteAllBytes(Path.Combine(directory, "hotfix", "Server.Hotfix.dll"), Compile(
                "LifecycleHotfix" + Guid.NewGuid().ToString("N"),
                """
                using System;
                using System.Threading;
                using System.Threading.Tasks;
                using System.Runtime.Loader;
                using Lakona.Game.Server;
                using Lakona.Game.Server.Hotfix.Abstractions;
                using Lakona.Game.Server.Hotfix;
                using Microsoft.Extensions.DependencyInjection;
                using Microsoft.Extensions.Configuration;
                using Probe = Lakona.Game.Server.Tests.Hosting.BootstrapperLifecycleTests.LifecycleProbe;
                using Resource = Lakona.Game.Server.Tests.Hosting.BootstrapperLifecycleTests.RegisteredResource;
                using SnapshotActor = Lakona.Game.Testing.Fixtures.App.BootstrapSnapshotActor;
                using StartArgs = Lakona.Game.Testing.Fixtures.App.BootstrapStartArgs;
                [assembly: System.Reflection.AssemblyMetadata("LakonaBuildTag", "TestBuild1")]
                [assembly: HotfixApplication(typeof(Lakona.Game.Testing.Fixtures.App.Generated.HotfixApplicationMarker))]
                [assembly: HotfixManifest(1, 5, typeof(SnapshotBehavior), typeof(ProbeComponent), typeof(Registration), typeof(Startup))]
                [assembly: HotfixEntry(typeof(Startup), HotfixEntryKind.ConfigureServices, "Configure", typeof(IServiceCollection))]
                [assembly: HotfixEntry(typeof(SnapshotBehavior), HotfixEntryKind.ActorStart, "Start", typeof(SnapshotActor), typeof(ActorStartCall<StartArgs>))]
                [assembly: HotfixEntry(typeof(ProbeComponent), HotfixEntryKind.ComponentConfigureServices, "Register", typeof(IServiceCollection), typeof(IConfiguration))]
                [assembly: HotfixEntry(typeof(ProbeComponent), HotfixEntryKind.ComponentStart, "Start", typeof(CancellationToken))]
                [assembly: HotfixEntry(typeof(ProbeComponent), HotfixEntryKind.ComponentStop, "Stop", typeof(CancellationToken))]
                [HotfixStartup]
                public static class Startup
                {
                    public static int Calls;
                    [HotfixConfigureServices]
                    public static void Configure(IServiceCollection services) => Calls++;
                }
                [HotfixBehaviorOf(typeof(SnapshotActor))]
                public sealed class SnapshotBehavior(Probe probe)
                {
                    [ActorStart]
                    public ValueTask Start(SnapshotActor actor, ActorStartCall<StartArgs> call)
                    {
                        probe.ActorStarts++;
                        if (call.TryGetArguments(out var args))
                        {
                            actor.Snapshot = args.Snapshot;
                            if (args.Fail) throw new InvalidOperationException("snapshot startup failed");
                        }
                        return default;
                    }
                }
                [HotfixComponent, NodeRole("probe")]
                public sealed class ProbeComponent(Probe probe) : IAsyncDisposable
                {
                    [ComponentConfigureServices]
                    public static void Register(IServiceCollection services, IConfiguration configuration)
                    {
                        foreach (var descriptor in services)
                            if (!descriptor.IsKeyedService && descriptor.ImplementationInstance is Probe owner)
                                owner.Registrations++;
                        services.AddSingleton(provider =>
                        {
                            var probe = provider.GetRequiredService<Probe>();
                            var context = AssemblyLoadContext.GetLoadContext(typeof(ProbeComponent).Assembly);
                            probe.StartupCallsAtBuild = Startup.Calls;
                            probe.PreparedContext = new WeakReference(context);
                            context.Unloading += _ => probe.Unloads++;
                            return probe.Resource = new Resource(configuration["Lakona:Node:Id"]) { FailDispose = probe.FailResourceDispose };
                        });
                        services.AddSingleton<object>(provider => provider.GetRequiredService<Probe>().FailFactory
                            ? throw new InvalidOperationException("root factory failed") : new object());
                    }

                    [ComponentStart]
                    public async ValueTask Start(CancellationToken cancellationToken)
                    {
                        probe.StartupCallsAtStart = Startup.Calls;
                        probe.Starts++;
                        probe.StartEntered.TrySetResult();
                        if (probe.BlockStart) await probe.StartRelease.Task.WaitAsync(cancellationToken);
                    }
                    [ComponentStop]
                    public async ValueTask Stop(CancellationToken cancellationToken)
                    {
                        probe.Stops++;
                        probe.StopEntered.TrySetResult();
                        if (probe.BlockStop) await probe.StopRelease.Task.WaitAsync(cancellationToken);
                        if (probe.FailStop) throw new InvalidOperationException("component rollback failed");
                    }
                    public ValueTask DisposeAsync() { probe.GenerationDisposals++; return default; }
                }
                public sealed class Registration : IHotfixGeneratedServiceRegistration
                {
                    public void Register(IServiceCollection services) => services.AddSingleton<ProbeComponent>();
                }
                """.Replace("using StartArgs = Lakona.Game.Testing.Fixtures.App.BootstrapStartArgs;",
                    invalidStartArgs ? "using StartArgs = Lakona.Game.Testing.Fixtures.App.InvalidBootstrapStartArgs;" :
                    "using StartArgs = Lakona.Game.Testing.Fixtures.App.BootstrapStartArgs;")));
        }

        public Task<IHost> BuildAsync(int httpPort, Action<IServiceCollection>? configure = null,
            IReadOnlyDictionary<string, string?>? overrides = null) =>
            LakonaGameServer.BuildAsync([], builder =>
            {
                builder.ConfigureAppConfiguration(configuration => configuration.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["Lakona:Node:Id"] = "lifecycle-test",
                    ["Lakona:Node:Roles:0"] = "probe",
                    ["Lakona:Cluster:Endpoint"] = $"tcp://127.0.0.1:{FreePort()}",
                    ["Lakona:Health:Enabled"] = "true",
                    ["Lakona:Management:Http:Host"] = "127.0.0.1",
                    ["Lakona:Management:Http:Port"] = httpPort.ToString(),
                    ["Lakona:Hotfix:DebugWatcher"] = "On"
                }));
                if (overrides is not null)
                    builder.ConfigureAppConfiguration(configuration => configuration.AddInMemoryCollection(overrides));
                builder.AddServices(services =>
                {
                    services.AddSingleton(Probe);
                    services.AddSingleton(new ClusterBuildTag("lifecycleTest"));
                    configure?.Invoke(services);
                });
            }, typeof(BootstrapSnapshotActor).Assembly, directory);

        public ValueTask DisposeAsync()
        {
            Directory.Delete(directory, recursive: true);
            return default;
        }

        private static byte[] Compile(string name, string source)
        {
            var paths = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator)
                .Append(typeof(BootstrapperLifecycleTests).Assembly.Location)
                .Append(typeof(HotfixComponentAttribute).Assembly.Location)
                .Append(typeof(BootstrapSnapshotActor).Assembly.Location)
                .Distinct(StringComparer.OrdinalIgnoreCase);
            var compilation = CSharpCompilation.Create(name, [CSharpSyntaxTree.ParseText(source)],
                paths.Select(path => MetadataReference.CreateFromFile(path)),
                new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
            using var stream = new MemoryStream();
            var result = compilation.Emit(stream);
            Assert.True(result.Success, string.Join(Environment.NewLine, result.Diagnostics));
            return stream.ToArray();
        }
    }

    private static async Task StopAndDisposeAsync(IHost host)
    {
        try { await host.StopAsync(CancellationToken.None); }
        finally { await ((IAsyncDisposable)host).DisposeAsync(); }
    }

    private static int FreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }
}
