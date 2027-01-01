using System.Net;
using Lakona.Game.Server.Hotfix.Scanning;
using Lakona.Game.Testing.Fixtures.App;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.Loader;
using System.Text.Json;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Lakona.Game.Abstractions;
using Lakona.Game.Abstractions.Sessions;
using Lakona.Game.Cluster;
using Lakona.Game.Cluster.Rpc;
using Lakona.Game.Cluster.Rpc.Membership;
using Lakona.Game.Server.Actors;
using Lakona.Game.Server.Configuration;
using Lakona.Game.Server.Guardrails;
using Lakona.Game.Server.Health;
using Lakona.Game.Server.Hosting;
using Lakona.Game.Server.Hotfix;
using Lakona.Game.Server.Hotfix.Abstractions;
using Lakona.Game.Server.Hotfix.Dispatch;
using Lakona.Game.Server.HotfixAdmin;
using Lakona.Game.Server.Hotfix.Loading;
using Lakona.Game.Server.Observability;
using Lakona.Game.Server.ReliablePush;
using Lakona.Game.Server.Sessions;
using Lakona.Rpc.Core;
using Lakona.Rpc.Serializer.Json;
using Lakona.Rpc.Serializer.MemoryPack;
using Lakona.Rpc.Server;
using Xunit;

namespace Lakona.Game.Server.Tests;

public sealed class LakonaGameServerTests
{
    [Fact]
    public void Cluster_contracts_are_owned_by_game_server_assembly()
    {
        Assert.Same(typeof(LakonaGameServer).Assembly, typeof(NodeId).Assembly);
    }

    [Fact]
    public void Cluster_rpc_implementation_is_not_exported()
    {
        var exportedClusterRpcTypes = typeof(ILakonaGameServer)
            .Assembly
            .GetExportedTypes()
            .Where(static type => type.Namespace?.StartsWith(
                "Lakona.Game.Cluster.Rpc",
                StringComparison.Ordinal) == true)
            .Select(static type => type.FullName!)
            .Order(StringComparer.Ordinal)
            .ToArray();

        Assert.Empty(exportedClusterRpcTypes);

        Type[] protocolAdapters =
        [
            typeof(ActorHostClient),
            typeof(HotfixActorClusterHandler),
            typeof(ClientNotificationBatchOptions),
            typeof(ClusterClientNotificationDispatcher),
            typeof(ClientNotificationCommandBinder),
            typeof(LocalClientNotificationCommandDispatcher),
            typeof(IClientNotificationRemoteDispatcher),
            typeof(LakonaClusterRpcServerConfigurator)
        ];
        Assert.All(protocolAdapters, static type => Assert.False(type.IsPublic));
    }

    [Fact]
    public void Cluster_membership_read_interface_resolves_to_the_single_state_owner()
    {
        using var provider = new ServiceCollection()
            .AddTestEndpointRuntimes()
            .AddLakonaGameServer()
            .BuildServiceProvider();

        var membership = provider.GetRequiredService<IClusterMembership>();
        var state = provider.GetRequiredService<ClusterMembershipState>();
        var hostedService = provider.GetRequiredService<MembershipTableHostedService>();

        Assert.Same(state, membership);
        Assert.DoesNotContain(typeof(IClusterMembership), hostedService.GetType().GetInterfaces());
        Assert.Throws<InvalidOperationException>(() => membership.Current);
    }

    [Fact]
    public void Public_game_server_entry_point_name_is_not_reused_by_runtime_implementation()
    {
        var publicTypesNamedLakonaGameServer = typeof(ILakonaGameServer)
            .Assembly
            .GetExportedTypes()
            .Where(static type => type.Name == "LakonaGameServer")
            .Select(static type => type.FullName!)
            .Order(StringComparer.Ordinal)
            .ToArray();

        Assert.Equal(
            ["Lakona.Game.Server.Hosting.LakonaGameServer"],
            publicTypesNamedLakonaGameServer);
    }

    [Fact]
    public void Hotfix_admin_options_default_debug_watcher_to_off_when_unconfigured()
    {
        var configuration = new ConfigurationBuilder().Build();
        var method = typeof(Lakona.Game.Server.Hosting.LakonaGameServerBootstrapper).GetMethod(
            "CreateDefaultHotfixAdminOptions",
            BindingFlags.NonPublic | BindingFlags.Static)!;

        var options = Assert.IsType<HotfixAdminOptions>(
            method.Invoke(null, [configuration, AppContext.BaseDirectory, "test-build"]));

        Assert.Equal("Off", options.DebugWatcher);
    }

    [Fact]
    public void Default_hotfix_registers_file_watcher_when_debug_watcher_is_on()
    {
        var services = new ServiceCollection().AddTestEndpointRuntimes();
        var baseDirectory = Path.Combine(
            Path.GetTempPath(),
            "LakonaDefaultHotfixWatcherTests",
            Guid.NewGuid().ToString("N"));

        ConfigureDefaultHotfix(services, baseDirectory, "On");

        Assert.Contains(
            services,
            descriptor => descriptor.ServiceType == typeof(IHostedService)
                && descriptor.ImplementationType == typeof(HotfixFileWatcherHostedService));

        using var provider = services.BuildServiceProvider();
        var options = provider.GetRequiredService<IOptions<HotfixFileWatcherOptions>>().Value;
        Assert.Equal(Path.Combine(baseDirectory, "hotfix"), options.Directory);
        Assert.Equal("reload.signal", options.Filter);
    }

    [Fact]
    public void Default_hotfix_does_not_register_file_watcher_when_debug_watcher_is_off()
    {
        var services = new ServiceCollection().AddTestEndpointRuntimes();
        var baseDirectory = Path.Combine(
            Path.GetTempPath(),
            "LakonaDefaultHotfixWatcherTests",
            Guid.NewGuid().ToString("N"));

        ConfigureDefaultHotfix(services, baseDirectory, "Off");

        Assert.DoesNotContain(
            services,
            descriptor => descriptor.ServiceType == typeof(IHostedService)
                && descriptor.ImplementationType == typeof(HotfixFileWatcherHostedService));
    }

    [Fact]
    public void Public_game_server_contract_does_not_expose_reliable_push_protocol_methods()
    {
        var methodNames = typeof(ILakonaGameServer)
            .GetMethods()
            .Select(static method => method.Name)
            .ToHashSet(StringComparer.Ordinal);

        Assert.DoesNotContain("PublishReliablePushAsync", methodNames);
        Assert.DoesNotContain("ReplayReliablePushAsync", methodNames);
        Assert.DoesNotContain("AckReliablePushAsync", methodNames);
    }

    [Fact]
    public void Public_game_server_contract_does_not_expose_framework_handshake_recovery()
    {
        var methodNames = typeof(ILakonaGameServer)
            .GetMethods()
            .Select(static method => method.Name)
            .ToHashSet(StringComparer.Ordinal);

        Assert.DoesNotContain("ResumeSessionAsync", methodNames);
    }

    [Fact]
    public void Public_game_server_contract_requires_every_operation()
    {
        Assert.All(
            typeof(ILakonaGameServer).GetMethods(),
            static method => Assert.True(
                method.IsAbstract,
                $"{method.Name} must be implemented explicitly."));
    }

    [Fact]
    public void Session_contracts_do_not_expose_callback_storage_methods()
    {
        var gameServerMethods = typeof(ILakonaGameServer).GetMethods();
        var registryMethods = typeof(IGameSessionRegistry).GetMethods();

        Assert.All(gameServerMethods.Where(static method => method.IsGenericMethod), method =>
            Assert.Equal("StartSessionAsync", method.Name));
        Assert.DoesNotContain(gameServerMethods, static method => method.Name is "BindCurrentSessionAsync" or "GetCallbackAsync");
        Assert.DoesNotContain(registryMethods, static method => method.IsGenericMethod);
        Assert.DoesNotContain(
            registryMethods,
            static method => method.Name.Contains("Callback", StringComparison.Ordinal));
    }

    [Fact]
    public void Public_client_notification_api_does_not_expose_reliable_push_delivery_controls()
    {
        var targetType = typeof(ClientNotificationTarget<>);
        var method = Assert.Single(targetType.GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.DeclaredOnly));

        Assert.True(targetType.IsValueType);
        Assert.Equal("EnqueueGenerated", method.Name);
        Assert.Equal(typeof(ClientNotificationStatus), method.ReturnType);
        Assert.DoesNotContain(
            method.GetParameters(),
            static parameter => parameter.ParameterType == typeof(CancellationToken));
        Assert.DoesNotContain(
            method.GetParameters(),
            static parameter => parameter.ParameterType.FullName?.Contains(
                "ClientNotificationIntent",
                StringComparison.Ordinal) == true);
    }

    [Fact]
    public void Client_notifications_expose_only_generated_command_creation()
    {
        var assembly = typeof(ILakonaGameServer).Assembly;

        Assert.Null(assembly.GetType("Lakona.Game.Server.Sessions.ClientNotificationRelay"));
        Assert.Null(assembly.GetType("Lakona.Game.Server.Sessions.IClientNotificationRelay"));
        Assert.Empty(typeof(ClientNotificationCommandFactory).GetMethods(
            BindingFlags.Public | BindingFlags.Static | BindingFlags.DeclaredOnly));
        Assert.Null(assembly.GetType("Lakona.Game.Cluster.Rpc.ClientNotificationArgument"));
    }

    [Fact]
    public void Server_assembly_does_not_retain_unimplemented_lifecycle_remnants()
    {
        var assembly = typeof(ILakonaGameServer).Assembly;

        Assert.Null(assembly.GetType("Lakona.Game.Server.Sessions.ReconnectStatus"));
        Assert.Null(assembly.GetType("Lakona.Game.Server.LocalAdmin.LakonaLocalAdminRequestTracker"));
    }

    [Fact]
    public void Hotfix_surface_does_not_expose_string_dispatched_state_calls()
    {
        var serverAssembly = typeof(ILakonaGameServer).Assembly;
        var abstractionsAssembly = typeof(HotfixBehaviorOfAttribute).Assembly;
        var stringDispatchMethods = typeof(HotfixDispatch)
            .GetMethods(BindingFlags.Public | BindingFlags.Static | BindingFlags.DeclaredOnly)
            .Where(static method => method.Name is "CreateKey" or "Invoke" or "InvokeValueTaskAsync")
            .ToArray();

        Assert.Null(serverAssembly.GetType("Lakona.Game.Server.Hotfix.HotfixCall`1"));
        Assert.Null(abstractionsAssembly.GetType(
            "Lakona.Game.Server.Hotfix.Abstractions.HotfixStateAttribute"));
        Assert.Empty(stringDispatchMethods);
    }

    [Fact]
    public void Startup_actor_registration_exposes_only_the_typed_model()
    {
        var legacyRegistration = typeof(ActorHostBuilder)
            .GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
            .Where(static method => method.Name == nameof(ActorHostBuilder.RegisterStartup))
            .Where(static method => !method.IsGenericMethod)
            .ToArray();
        var declarationProperties = typeof(ActorStartupDeclaration)
            .GetProperties(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
            .Select(static property => property.Name)
            .ToHashSet(StringComparer.Ordinal);

        Assert.Empty(legacyRegistration);
        Assert.DoesNotContain("IsLegacy", declarationProperties);
        Assert.DoesNotContain("Name", declarationProperties);
        Assert.DoesNotContain("CreatePlan", declarationProperties);
        Assert.Null(typeof(ActorHostBuilder).Assembly.GetType(
            "Lakona.Game.Server.Hotfix.Abstractions.ActorStartupContext"));
        Assert.Null(typeof(ActorHostBuilder).Assembly.GetType(
            "Lakona.Game.Server.Hotfix.Abstractions.ActorStartupPlan"));
        Assert.Null(typeof(ActorHostBuilder).Assembly.GetType(
            "Lakona.Game.Server.Hotfix.Abstractions.ActorStartupInstance"));
    }

    [Fact]
    public async Task Selecting_a_typed_client_notification_target_does_not_allocate()
    {
        var services = new ServiceCollection().AddTestEndpointRuntimes();
        services.AddLakonaGameServerSessions();
        await using var provider = services.BuildServiceProvider();
        var notifications = provider.GetRequiredService<IClientNotifications>();
        var session = new GameSessionKey("owner", "session");

        _ = notifications.ForSession<ITestNotificationCallback>(session);
        var before = GC.GetAllocatedBytesForCurrentThread();
        ClientNotificationTarget<ITestNotificationCallback> target = default;
        for (var i = 0; i < 10_000; i++)
        {
            target = notifications.ForSession<ITestNotificationCallback>(session);
        }

        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        GC.KeepAlive(target);
        Assert.Equal(0, allocated);
    }

    [Fact]
    public void Public_server_api_does_not_export_reliable_push_control_services()
    {
        var forbiddenTypes = new HashSet<string>(StringComparer.Ordinal)
        {
            "Lakona.Game.Server.ReliablePush.IReliablePushReplayBuffer",
            "Lakona.Game.Server.ReliablePush.IReliablePushAckService",
            "Lakona.Game.Server.ReliablePush.ReliablePushDeliver",
            "Lakona.Game.Server.ReliablePush.ReliablePushRecord",
            "Lakona.Game.Server.ReliablePush.ReliablePushSessionOwnerKey",
            "Lakona.Game.Server.Sessions.ClientNotificationIntent",
            "Lakona.Game.Server.Sessions.ClientNotificationDelivery",
            "Lakona.Game.Server.Sessions.ClientNotificationPublishResult",
            "Lakona.Game.Server.Sessions.ClientNotificationAcceptance",
            "Lakona.Game.Server.Sessions.ClientNotificationRelay",
            "Lakona.Game.Server.Sessions.IClientNotificationRelay"
        };
        var exported = typeof(ILakonaGameServer)
            .Assembly
            .GetExportedTypes()
            .Select(static type => type.FullName!)
            .ToHashSet(StringComparer.Ordinal);

        Assert.Empty(forbiddenTypes.Intersect(exported, StringComparer.Ordinal));
    }

    [Fact]
    public void AddServices_CanUseHostConfiguration()
    {
        var hostBuilder = Host.CreateApplicationBuilder([]);
        hostBuilder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Marker"] = "configured"
        });
        var serverBuilder = new LakonaGameServerBuilder(hostBuilder);

        serverBuilder.AddServices((services, configuration) =>
            services.AddSingleton(new ConfiguredValue(configuration["Marker"] ?? "")));
        serverBuilder.ApplyToHostBuilder();

        using var provider = hostBuilder.Services.BuildServiceProvider();
        var value = provider.GetRequiredService<ConfiguredValue>();

        Assert.Equal("configured", value.Value);
    }

    [Fact]
    public void Runtime_options_binding_uses_concrete_management_defaults()
    {
        var configuration = new ConfigurationBuilder().Build();

        var options = Lakona.Game.Server.Hosting.LakonaGameServerBootstrapper.CreateRuntimeOptionsForTesting(configuration);

        Assert.False(options.Management.Admin.Enabled);
    }

    [Fact]
    public async Task Full_startup_builds_one_authoritative_runtime_graph()
    {
        EnsureDevelopmentHotfixAssemblyExists();
        using var host = await LakonaGameServer.BuildAsync(
            [],
            server =>
            {
                server.ConfigureAppConfiguration(configuration =>
                    configuration.AddInMemoryCollection(new Dictionary<string, string?>
                    {
                        ["Lakona:Endpoints:0:Transport"] = "websocket",
                        ["Lakona:Endpoints:0:Serializer"] = "messages-v2",
                        ["Lakona:Endpoints:0:Host"] = "127.0.0.1",
                        ["Lakona:Endpoints:0:Port"] = "20000",
                        ["Lakona:Endpoints:0:Path"] = "/ws",
                        ["Lakona:Hotfix:DebugWatcher"] = "On"
                    }));
                server.RegisterEndpointTransport("websocket", static _ =>
                    throw new InvalidOperationException("Build must not open a listener."));
                server.RegisterEndpointSerializer("messages-v2", static () => new JsonRpcSerializer());
            },
            typeof(BootstrapSnapshotActor).Assembly);

        Assert.Single(host.Services.GetServices<LakonaGameRuntimeOptions>());
        Assert.Equal(
            [
                ("initial-hotfix", LakonaNodeLifecycleStage.Hotfix),
                ("rpc-listeners", LakonaNodeLifecycleStage.ClusterTransport),
                ("membership", LakonaNodeLifecycleStage.Membership),
                ("actor-directory", LakonaNodeLifecycleStage.ActorDirectory),
                ("actor-activations", LakonaNodeLifecycleStage.ActorActivations),
                ("startup-actors", LakonaNodeLifecycleStage.StartupActors),
                ("membership-stopping", LakonaNodeLifecycleStage.MembershipStopping)
            ],
            host.Services.GetServices<ILakonaNodeLifecycleParticipant>()
                .OrderBy(static participant => participant.Stage)
                .Select(static participant => (participant.Name, participant.Stage)));
    }

    [Fact]
    public async Task Full_startup_with_client_endpoint_keeps_enabled_cluster_health_route()
    {
        EnsureDevelopmentHotfixAssemblyExists();

        using var host = await LakonaGameServer.BuildAsync(
            [],
            server =>
            {
                server.ConfigureAppConfiguration(configuration =>
                    configuration.AddInMemoryCollection(new Dictionary<string, string?>
                    {
                        ["Lakona:Node:Id"] = "gateway-1",
                        ["Lakona:Cluster:Endpoint"] = "tcp://127.0.0.1:21002",
                        ["Lakona:Health:ClusterDiagnosticsEnabled"] = "true",
                        ["Lakona:Hotfix:DebugWatcher"] = "On",
                        ["Lakona:Endpoints:0:Transport"] = "websocket",
                        ["Lakona:Endpoints:0:Serializer"] = "json",
                        ["Lakona:Endpoints:0:Host"] = "127.0.0.1",
                        ["Lakona:Endpoints:0:Port"] = "20000",
                        ["Lakona:Endpoints:0:Path"] = "/ws"
                    }));
                server.AddServices(static services => services.AddTestEndpointRuntimes());
            },
            typeof(BootstrapSnapshotActor).Assembly);

        Assert.Contains(host.Services.GetServices<ILakonaHealthHttpRoute>(),
            static route => route.Path == "/_lakona/health/cluster");
    }

    private static Task<IHost> BuildStartupHostAsync(
        string[] args, Action<LakonaGameServerBuilder> configure, string baseDirectory) =>
        LakonaGameServer.BuildAsync(args, server =>
        {
            configure(server);
            server.AddServices(static services => services.AddTestEndpointRuntimes());
        }, typeof(BootstrapSnapshotActor).Assembly, baseDirectory);

    private static async Task BuildAndDisposeStartupHostAsync(
        string[] args, Action<LakonaGameServerBuilder> configure, string baseDirectory)
    {
        using var host = await BuildStartupHostAsync(args, configure, baseDirectory);
    }

    [Fact]
    public async Task Startup_validation_accepts_debug_watcher_current_directory_hotfix_layout()
    {
        var baseDirectory = Path.Combine(
            Path.GetTempPath(),
            "LakonaStartupValidationTests",
            Guid.NewGuid().ToString("N"));
        try
        {
            var hotfixRoot = Path.Combine(baseDirectory, "hotfix");
            Directory.CreateDirectory(hotfixRoot);
            WriteEmptyHotfixAssembly(Path.Combine(hotfixRoot, "Server.Hotfix.dll"));
            Assert.False(File.Exists(Path.Combine(hotfixRoot, "current.txt")));

            var error = await Record.ExceptionAsync(() =>
                BuildAndDisposeStartupHostAsync(
                    [],
                    server =>
                    {
                        server.ConfigureAppConfiguration(configuration =>
                            configuration.AddInMemoryCollection(new Dictionary<string, string?>
                            {
                                ["Lakona:Endpoints:0:Transport"] = "websocket",
                                ["Lakona:Endpoints:0:Serializer"] = "json",
                                ["Lakona:Endpoints:0:Host"] = "127.0.0.1",
                                ["Lakona:Endpoints:0:Port"] = "20000",
                                ["Lakona:Endpoints:0:Path"] = "/ws",
                                ["Lakona:Hotfix:DebugWatcher"] = "On"
                            }));
                    },
                    baseDirectory));

            Assert.Null(error);
        }
        finally
        {
            if (Directory.Exists(baseDirectory))
            {
                Directory.Delete(baseDirectory, recursive: true);
            }
        }
    }

    [Fact]
    public async Task Full_startup_and_readiness_accept_default_hotfix_version_pointer_layout()
    {
        var baseDirectory = Path.Combine(
            Path.GetTempPath(),
            "LakonaReadinessContextTests",
            Guid.NewGuid().ToString("N"));
        try
        {
            var hotfixRoot = Path.Combine(baseDirectory, "hotfix");
            var version = "2026.06.30.1";
            var versionDirectory = Path.Combine(hotfixRoot, "versions", version);
            Directory.CreateDirectory(versionDirectory);
            File.WriteAllText(Path.Combine(hotfixRoot, "current.txt"), version);
            WriteEmptyHotfixAssembly(Path.Combine(versionDirectory, "Server.Hotfix.dll"));
            CompleteInstallation(versionDirectory, "Server.Hotfix.dll", "TestBuild1");
            Assert.False(File.Exists(Path.Combine(hotfixRoot, "Server.Hotfix.dll")));

            using var host = await BuildStartupHostAsync(
                [],
                server =>
                {
                    server.ConfigureAppConfiguration(configuration =>
                        configuration.AddInMemoryCollection(new Dictionary<string, string?>
                        {
                            ["Lakona:Endpoints:0:Transport"] = "websocket",
                            ["Lakona:Endpoints:0:Serializer"] = "json",
                            ["Lakona:Endpoints:0:Host"] = "127.0.0.1",
                            ["Lakona:Endpoints:0:Port"] = "20000",
                            ["Lakona:Endpoints:0:Path"] = "/ws"
                        }));
                },
                baseDirectory);

            var snapshot = new LakonaGameReadinessEvaluator(
                host.Services.GetRequiredService<LakonaGameRuntimeOptions>(),
                host.Services.GetRequiredService<ClusterOptions>(),
                host.Services.GetRequiredService<LakonaHealthReadinessState>(),
                host.Services.GetRequiredService<LakonaGameRuntimeValidator>()).Evaluate();

            Assert.True(snapshot.Succeeded);
            Assert.DoesNotContain(snapshot.Diagnostics, static diagnostic => diagnostic.Code == "LAKONA10071");
        }
        finally
        {
            if (Directory.Exists(baseDirectory))
            {
                Directory.Delete(baseDirectory, recursive: true);
            }
        }
    }

    [Fact]
    public async Task Startup_validation_rejects_invalid_default_hotfix_pointer_with_stale_debug_dll()
    {
        var baseDirectory = Path.Combine(
            Path.GetTempPath(),
            "LakonaStartupValidationTests",
            Guid.NewGuid().ToString("N"));
        try
        {
            var hotfixRoot = Path.Combine(baseDirectory, "hotfix");
            Directory.CreateDirectory(hotfixRoot);
            File.WriteAllText(Path.Combine(hotfixRoot, "current.txt"), "..");
            File.WriteAllText(Path.Combine(hotfixRoot, "Server.Hotfix.dll"), "");

            var error = await Record.ExceptionAsync(() =>
                BuildAndDisposeStartupHostAsync(
                    [],
                    server =>
                    {
                        server.ConfigureAppConfiguration(configuration =>
                            configuration.AddInMemoryCollection(new Dictionary<string, string?>
                            {
                                ["Lakona:Endpoints:0:Transport"] = "websocket",
                                ["Lakona:Endpoints:0:Serializer"] = "json",
                                ["Lakona:Endpoints:0:Host"] = "127.0.0.1",
                                ["Lakona:Endpoints:0:Port"] = "20000",
                                ["Lakona:Endpoints:0:Path"] = "/ws"
                            }));
                    },
                    baseDirectory));

            Assert.NotNull(error);
            Assert.Contains("path", error.Message, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            if (Directory.Exists(baseDirectory))
            {
                Directory.Delete(baseDirectory, recursive: true);
            }
        }
    }

    [Fact]
    public void ClusterEndpointConfigurationRegistersClusterRpcServer()
    {
        var services = new ServiceCollection().AddTestEndpointRuntimes();
        var runtime = new LakonaGameRuntimeOptions
        {
            Node = new LakonaGameNodeOptions { Id = "data-1" },
            Cluster = new LakonaGameClusterOptions
            {
                Endpoint = "tcp://127.0.0.1:21001"
            }
        };
        services.AddSingleton(runtime);
        services.AddSingleton(runtime.ToClusterOptions());
        services.UseReadySingleNodeMembership("data-1");
        services.AddLakonaGameClusterEndpoint();

        var configurator = Assert.Single(services, service =>
            service.ServiceType == typeof(IRpcServerConfigurator));
        var instance = Assert.IsType<LakonaClusterRpcServerConfigurator>(
            configurator.ImplementationInstance);
        Assert.Equal("cluster", instance.Transport);
    }

    [Fact]
    public void SessionOnlyCompositionUsesRejectingRemoteNotificationDispatcher()
    {
        var services = new ServiceCollection();
        services.AddLakonaGameServerSessions();

        using var provider = services.BuildServiceProvider();

        Assert.IsType<RejectingClientNotificationRemoteDispatcher>(
            provider.GetRequiredService<IClientNotificationRemoteDispatcher>());
    }

    [Fact]
    public async Task ClusterEndpointCompositionReplacesEveryDispatcherRegistrationShapeInMultiNodeConfiguration()
    {
        var services = new ServiceCollection().AddTestEndpointRuntimes();
        services.AddLakonaGameServerSessions();
        services.AddSingleton<IClientNotificationRemoteDispatcher, CustomClientNotificationRemoteDispatcher>();
        services.AddSingleton<IClientNotificationRemoteDispatcher>(
            static _ => new CustomClientNotificationRemoteDispatcher());
        services.AddSingleton<IClientNotificationRemoteDispatcher>(
            new CustomClientNotificationRemoteDispatcher());
        var runtime = new LakonaGameRuntimeOptions
        {
            Node = new LakonaGameNodeOptions { Id = "data-1" },
            Cluster = new LakonaGameClusterOptions
            {
                Endpoint = "tcp://127.0.0.1:21001"
            }
        };
        services.AddSingleton(runtime);
        services.AddSingleton(runtime.ToClusterOptions());
        services.UseReadySingleNodeMembership("data-1");

        services.AddLakonaGameClusterEndpoint();
        await using var provider = services.BuildServiceProvider();

        Assert.Single(services, static descriptor =>
            descriptor.ServiceType == typeof(IClientNotificationRemoteDispatcher));
        Assert.IsType<ClusterClientNotificationDispatcher>(
            provider.GetRequiredService<IClientNotificationRemoteDispatcher>());
    }

    [Fact]
    public void ClusterEndpointCompositionRejectsMissingMembership()
    {
        var services = new ServiceCollection().AddTestEndpointRuntimes();

        var exception = Assert.Throws<InvalidOperationException>(() =>
            services.AddLakonaGameClusterEndpoint());

        Assert.Contains("requires IClusterMembership", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ClusterEndpointCompositionRegistersMembershipProbeTransport()
    {
        var services = new ServiceCollection().AddTestEndpointRuntimes();
        var runtime = new LakonaGameRuntimeOptions
        {
            Node = new LakonaGameNodeOptions { Id = "data-1" }
        };
        services.AddSingleton(runtime);
        services.AddSingleton(new ClusterOptions { SendTimeoutMilliseconds = 4000 });
        services.UseReadySingleNodeMembership("data-1");
        services.AddLakonaGameClusterEndpoint();

        using var provider = services.BuildServiceProvider();

        Assert.IsType<RpcMembershipProbeTransport>(
            provider.GetRequiredService<IMembershipProbeTransport>());
    }

    [Fact]
    public async Task InitialHotfixLoad_Throws_WhenReloadFails()
    {
        var services = new ServiceCollection().AddTestEndpointRuntimes();
        services.AddLogging();
        services.AddSingleton<IHotfixManager>(new FailingHotfixManager());
        await using var provider = services.BuildServiceProvider();

        var hotfix = provider.GetRequiredService<IHotfixManager>();
        var result = await hotfix.ReloadAsync(TestContext.Current.CancellationToken);

        Assert.False(result.Succeeded);
        Assert.Equal(HotfixReloadStatus.Failed, result.Status);
        Assert.Contains("Server.Hotfix.dll", result.RequestedPath, StringComparison.Ordinal);
    }

    [Fact]
    public void Default_hotfix_host_assemblies_are_discovered_from_required_contracts()
    {
        var names = HotfixApplicationContract.FromApp(typeof(BootstrapSnapshotActor).Assembly).HostAssemblyNames;

        Assert.Contains(typeof(BootstrapSnapshotActor).Assembly.GetName().Name!, names);
        Assert.DoesNotContain("Shared", names);
        Assert.DoesNotContain("Server.App", names);
        Assert.DoesNotContain("State.Contracts", names);
        Assert.DoesNotContain(typeof(LakonaGameServerTests).Assembly.GetName().Name!, names);
        Assert.Contains(typeof(ILakonaGameServer).Assembly.GetName().Name!, names);
    }

    [Fact]
    public void AddLakonaGameServer_registers_default_framework_services()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Lakona:Node:Id"] = "test-node"
            })
            .Build();

        using var provider = new ServiceCollection()
            .AddTestEndpointRuntimes()
            .AddLakonaGameServer(configuration)
            .BuildServiceProvider();

        Assert.NotNull(provider.GetService<Lakona.Game.Server.Actors.IActorRuntime>());
        Assert.NotNull(provider.GetService<Lakona.Game.Server.Sessions.IGameSessionRegistry>());
        Assert.NotNull(provider.GetService<ReliablePushOptions>());
    }

    [Fact]
    public void Game_server_does_not_expose_actor_message_recording()
    {
        var assembly = typeof(ILakonaGameServer).Assembly;

        Assert.Null(assembly.GetType("Lakona.Game.Server.Diagnostics.IMessageLogStore"));
        Assert.Null(assembly.GetType("Lakona.Game.Server.Diagnostics.InMemoryMessageLogStore"));
        Assert.Null(assembly.GetType("Lakona.Game.Server.Diagnostics.MessageReplayer"));
    }

    [Fact]
    public void AddLakonaGameServer_registers_actor_hosting_lifecycle_api()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Lakona:Node:Id"] = "test-node"
            })
            .Build();

        using var provider = new ServiceCollection()
            .AddTestEndpointRuntimes()
            .AddLakonaGameServer(configuration)
            .BuildServiceProvider();

        Assert.NotNull(provider.GetService<ActorActivationCatalog>());
    }

    [Fact]
    public void Generated_registration_discovery_registers_explicit_assemblies()
    {
        GeneratedRegistrationProbe.Reset();
        var services = new ServiceCollection().AddTestEndpointRuntimes();

        LakonaGameGeneratedServiceRegistrationDiscovery.RegisterDiscovered(
            services,
            typeof(GeneratedRegistrationProbe.Registration).Assembly);

        Assert.True(GeneratedRegistrationProbe.Registered);
        Assert.Contains(services, descriptor => descriptor.ServiceType == typeof(GeneratedRegistrationProbe));
    }

    [Fact]
    public async Task AddLakonaGameServer_registers_client_notifications_after_notification_api_exists()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Lakona:Node:Id"] = "test-node"
            })
            .Build();

        await using var provider = new ServiceCollection()
            .AddTestEndpointRuntimes()
            .AddLakonaGameServer(configuration)
            .BuildServiceProvider();

        Assert.NotNull(provider.GetService<IClientNotifications>());
        Assert.Null(typeof(ILakonaGameServer).Assembly.GetType("Lakona.Game.Server.Sessions.IClientSessionIndex"));
        Assert.Null(typeof(ILakonaGameServer).Assembly.GetType("Lakona.Game.Server.Sessions.InMemoryClientSessionIndex"));
    }

    [Fact]
    public void Required_contracts_come_from_app_metadata_once_per_contract()
    {
        var app = typeof(LakonaGameServerTests).Assembly;
        var contracts = HotfixApplicationContract.FromApp(app).RequiredServices.Keys;

        Assert.Equal([typeof(GeneratedRequiredServiceForTest)], contracts);
    }

    [Fact]
    public void Unmarked_assemblies_are_not_empty_apps()
    {
        var error = Assert.Throws<InvalidOperationException>(() => HotfixApplicationContract.FromApp(typeof(HotfixManager).Assembly));
        Assert.Contains("missing [HotfixApplication]", error.Message);
        Assert.Empty(HotfixApplicationContract.FromApp(typeof(BootstrapSnapshotActor).Assembly).RequiredServices);
    }

    [Fact]
    public async Task Default_hotfix_source_resolves_current_version_pointer()
    {
        var root = Path.Combine(Path.GetTempPath(), "LakonaDefaultHotfixSourceTests", Guid.NewGuid().ToString("N"));
        try
        {
            var hotfixRoot = Path.Combine(root, "hotfix");
            var versionRoot = Path.Combine(hotfixRoot, "versions", "v2");
            Directory.CreateDirectory(versionRoot);
            var assemblyPath = Path.Combine(versionRoot, "Custom.Hotfix.dll");
            await File.WriteAllTextAsync(Path.Combine(hotfixRoot, "current.txt"), "v2", TestContext.Current.CancellationToken);
            await File.WriteAllTextAsync(assemblyPath, "dll", TestContext.Current.CancellationToken);
            CompleteInstallation(versionRoot, "Custom.Hotfix.dll", "test");

            var services = new ServiceCollection().AddTestEndpointRuntimes();
            ConfigureDefaultHotfix(services, root, "Off");
            using var provider = services.BuildServiceProvider();

            var source = Assert.IsType<VersionPointerHotfixAssemblySource>(
                provider.GetRequiredService<IHotfixAssemblySource>());
            var resolved = await source.ResolveAsync(TestContext.Current.CancellationToken);

            Assert.Equal(assemblyPath, resolved.AssemblyPath);
            Assert.Equal("v2", resolved.Version);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Theory]
    [InlineData(null)]
    [InlineData("json")]
    public async Task Legacy_registry_preserves_direct_establishment_and_recovery(string? profile)
    {
        var ct = TestContext.Current.CancellationToken;
        var registry = DispatchProxy.Create<IGameSessionRegistry, LegacySessionRegistry>();
        var notifier = new FirstEstablishmentGate();
        notifier.Acknowledge.SetResult();
        var services = new ServiceCollection().AddTestEndpointRuntimes().AddLogging();
        services.AddSingleton(registry);
        services.AddSingleton<IGameSessionEstablishedNotifier>(notifier);
        services.AddLakonaGameServer();
        services.UseReadySingleNodeMembership();
        await using var provider = services.BuildServiceProvider();
        var server = provider.GetRequiredService<ILakonaGameServer>();
        var endpoints = provider.GetRequiredService<GameConnectionDeliveryPolicyRegistry>();
        endpoints.Set("login", true, "endpoint", profile);
        endpoints.Set("reconnect", true, "endpoint", profile);

        var error = await Assert.ThrowsAsync<NotSupportedException>(() => server.StartSessionAsync("player", ct).AsTask());
        Assert.Contains(nameof(IGameSessionEndpointBindingRegistry), error.Message);
        Assert.Equal(0, registry.GetDiagnosticsSnapshot().TotalSessions);

        var session = await server.StartSessionAsync("player", "login", ct);
        var established = Assert.Single(notifier.Notifications);
        Assert.Equal(session.SessionId, established.SessionId);
        await server.MarkSessionDisconnectedAsync(session, "login", ct);
        var recovery = await provider.GetRequiredService<IGameSessionHandshakeRecoveryService>()
            .RecoverAsync(established.ResumeTicket, "reconnect", "endpoint", ct);
        Assert.Equal(GameSessionRecoveryStatus.Resumed, recovery.Status);
        Assert.Equal(session, await registry.GetCurrentSessionAsync("reconnect", ct));
        Assert.Single(notifier.Notifications);
    }

    private static async Task<TestCallbackConnection> BindReplayTargetAsync(
        IServiceProvider provider, GameSessionKey session, TestCallback callback)
    {
        var ct = TestContext.Current.CancellationToken;
        var sessions = provider.GetRequiredService<IGameSessionRegistry>();
        provider.GetRequiredService<GameConnectionDeliveryPolicyRegistry>()
            .Set("replacement", true, "test-endpoint", "json");
        await sessions.PrepareProfiledSessionBindingAsync(session, "replacement", "json", ct);
        await sessions.CommitSessionBindingAsync(session, "replacement", ct);
        Assert.True(await sessions.IsReliableReplayPendingAsync(session, ct));
        return new TestCallbackConnection(sessions,
            provider.GetRequiredService<GameFrameworkConnectionRegistry>(),
            provider.GetRequiredService<GameSessionCallbackProxyRegistry>(), "replacement", callback);
    }

    [Fact]
    public async Task OnlyExplicitRecoveryReplaysReliablePush()
    {
        var services = new ServiceCollection().AddTestEndpointRuntimes();
        services.AddSingleton<IGameSessionEstablishedNotifier, NoopGameSessionEstablishedNotifier>();
        services.AddLakonaGameServer();
        services.UseReadySingleNodeMembership();
        await using var provider = services.BuildServiceProvider();
        var server = provider.GetRequiredService<ILakonaGameServer>();
        var notifications = provider.GetRequiredService<IClientNotifications>();
        var callback = new TestCallback();
        provider.GetRequiredService<GameConnectionDeliveryPolicyRegistry>()
            .Set("connection-a", true, "test-endpoint", "json");
        var session = await server.StartSessionAsync(
            "player-a",
            "connection-a",
            TestContext.Current.CancellationToken);
        await using var connection = new TestCallbackConnection(
            provider.GetRequiredService<IGameSessionRegistry>(),
            provider.GetRequiredService<GameFrameworkConnectionRegistry>(),
            provider.GetRequiredService<GameSessionCallbackProxyRegistry>(),
            "connection-a",
            callback);

        var publish = notifications
            .ForSession<ITestNotificationCallback>(session)
            .EnqueueGenerated(
                1,
                1,
                nameof(ITestNotificationCallback.NotifyAsync),
                "payload");
        await ((ClientNotificationCommandRouter)provider.GetRequiredService<IClientNotificationCommandRouter>())
            .WaitForIdleAsync(session, TestContext.Current.CancellationToken);

        Assert.Equal(ClientNotificationStatus.Accepted, publish);
        Assert.Equal(["payload"], callback.Delivered);
        var heartbeat = provider.GetRequiredService<IGameHeartbeatService>();
        await heartbeat.HeartbeatAsync("connection-a", new GameHeartbeatRequest { SessionId = session.SessionId },
            TestContext.Current.CancellationToken);
        Assert.Equal(["payload"], callback.Delivered);
        await using var replacement = await BindReplayTargetAsync(provider, session, callback);
        var reply = await heartbeat.HeartbeatAsync("replacement", new GameHeartbeatRequest { SessionId = session.SessionId },
            TestContext.Current.CancellationToken);
        Assert.Equal(GameHeartbeatStatus.Ok, reply.Status);
        Assert.Equal(["payload", "payload"], callback.Delivered);
    }

    [Fact]
    public async Task ClientNotificationsPublishesReplayableIntentThroughSessionCallback()
    {
        var services = new ServiceCollection().AddTestEndpointRuntimes();
        services.AddSingleton<IGameSessionEstablishedNotifier, NoopGameSessionEstablishedNotifier>();
        services.AddLakonaGameServer();
        services.UseReadySingleNodeMembership();
        await using var provider = services.BuildServiceProvider();
        var server = provider.GetRequiredService<ILakonaGameServer>();
        var notifications = provider.GetRequiredService<IClientNotifications>();
        var reliablePush = provider.GetRequiredService<IReliablePushRuntime>();
        var callback = new TestCallback();
        provider.GetRequiredService<GameConnectionDeliveryPolicyRegistry>()
            .Set("connection-a", true, "test-endpoint", "json");
        var session = await server.StartSessionAsync(
            "player-a",
            "connection-a",
            TestContext.Current.CancellationToken);
        await using var connection = new TestCallbackConnection(
            provider.GetRequiredService<IGameSessionRegistry>(),
            provider.GetRequiredService<GameFrameworkConnectionRegistry>(),
            provider.GetRequiredService<GameSessionCallbackProxyRegistry>(),
            "connection-a",
            callback);

        var publish = notifications
            .ForSession<ITestNotificationCallback>(session)
            .EnqueueGenerated(
                1,
                1,
                nameof(ITestNotificationCallback.NotifyAsync),
                "payload");
        await ((ClientNotificationCommandRouter)provider.GetRequiredService<IClientNotificationCommandRouter>())
            .WaitForIdleAsync(session, TestContext.Current.CancellationToken);
        await using var replacement = await BindReplayTargetAsync(provider, session, callback);
        Assert.True(await reliablePush.TryReplayAsync(session, "replacement", TestContext.Current.CancellationToken));

        Assert.Equal(ClientNotificationStatus.Accepted, publish);
        Assert.Equal(["payload", "payload"], callback.Delivered);
    }

    [Fact]
    public void SessionTerminationNoticeCarriesFixedFrameworkReasonWithoutSessionIdentity()
    {
        var issuedAt = new DateTimeOffset(2026, 6, 4, 1, 2, 3, TimeSpan.Zero);

        var notice = new SessionTerminationNotice(
            SessionTerminationReason.ReplacedByNewLogin,
            "This account logged in elsewhere.",
            issuedAt);

        Assert.Equal(SessionTerminationReason.ReplacedByNewLogin, notice.Reason);
        Assert.Equal("This account logged in elsewhere.", notice.Message);
        Assert.Equal(issuedAt, notice.IssuedAt);
    }

    [Fact]
    public async Task TerminateSessionNotifiesClientAndPreservesResumeOutcome()
    {
        var services = new ServiceCollection().AddTestEndpointRuntimes();
        services.AddSingleton<IGameSessionEstablishedNotifier, NoopGameSessionEstablishedNotifier>();
        services.AddLakonaGameServer();
        services.UseReadySingleNodeMembership();
        using var provider = services.BuildServiceProvider();
        var server = provider.GetRequiredService<ILakonaGameServer>();
        var session = await server.StartSessionAsync(
            "player-a",
            "connection-a",
            TestContext.Current.CancellationToken);
        await using var connection = await TestFrameworkNotificationConnection.CreateAsync(
            provider.GetRequiredService<GameFrameworkConnectionRegistry>(),
            "connection-a",
            TestContext.Current.CancellationToken);

        await server.TerminateSessionAsync(
            session,
            SessionTerminationReason.ReplacedByNewLogin,
            message: "Duplicate login.",
            cancellationToken: TestContext.Current.CancellationToken);
        var resume = await provider.GetRequiredService<IGameSessionRegistry>()
            .TryResumeAsync(session, TestContext.Current.CancellationToken);
        var received = await connection.TerminationNotice
            .WaitAsync(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken);

        Assert.Equal(SessionTerminationReason.ReplacedByNewLogin, received.Reason);
        Assert.Equal("Duplicate login.", received.Message);
        Assert.Equal(SessionResumeStatus.Terminated, resume.Status);
        Assert.NotNull(resume.Termination);
        Assert.Equal(received.Reason, resume.Termination.Reason);
        Assert.Equal(received.Message, resume.Termination.Message);
        Assert.Equal(received.IssuedAt, resume.Termination.IssuedAt);
    }

    [Fact]
    public async Task TerminateSessionUsesConnectionCapturedByAtomicRegistryTransition()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var session = new GameSessionKey("player-a", "session-a");
        var registry = DispatchProxy.Create<IGameSessionRegistry, TerminationSnapshotSessionRegistry>();
        ((TerminationSnapshotSessionRegistry)registry).TerminatedSession =
            new GameSessionSnapshot(session, "connection-b");
        var services = new ServiceCollection()
            .AddTestEndpointRuntimes()
            .AddLogging()
            .AddSingleton(registry)
            .AddSingleton<IGameSessionEstablishedNotifier, NoopGameSessionEstablishedNotifier>();
        services.AddLakonaGameServer();
        services.UseReadySingleNodeMembership();
        await using var provider = services.BuildServiceProvider();
        await using var connection = await TestFrameworkNotificationConnection.CreateAsync(
            provider.GetRequiredService<GameFrameworkConnectionRegistry>(),
            "connection-b",
            cancellationToken);
        using var pendingHandshakes = new SemaphoreSlim(0, 1);
        await using var connectionLease = provider
            .GetRequiredService<GameHandshakeConnectionStateRegistry>()
            .RegisterPending(
                "connection-b",
                TimeSpan.FromMinutes(1),
                pendingHandshakes,
                provider.GetRequiredService<ILoggerFactory>().CreateLogger("termination-test"));
        Assert.True(provider.GetRequiredService<GameHandshakeConnectionStateRegistry>()
            .MarkComplete("connection-b"));

        await provider.GetRequiredService<ILakonaGameServer>().TerminateSessionAsync(
            session,
            SessionTerminationReason.Policy,
            message: "Removed by policy.",
            options: new SessionTerminationOptions { KeepTerminalStateForResume = false },
            cancellationToken: cancellationToken);

        var notice = await connection.TerminationNotice.WaitAsync(
            TimeSpan.FromSeconds(2),
            cancellationToken);
        Assert.Equal(SessionTerminationReason.Policy, notice.Reason);
        Assert.Equal("Removed by policy.", notice.Message);
        Assert.True(connectionLease.SessionCancellation.IsCancellationRequested);
    }

    [Fact]
    public async Task TerminateSessionCompletesWhenNotificationTimesOut()
    {
        var services = new ServiceCollection().AddTestEndpointRuntimes();
        var logger = new RecordingLogger<DefaultLakonaGameServer>();
        services.AddSingleton<ILogger<DefaultLakonaGameServer>>(logger);
        services.AddSingleton<IGameSessionEstablishedNotifier, NoopGameSessionEstablishedNotifier>();
        services.AddLakonaGameServer();
        services.UseReadySingleNodeMembership();
        using var provider = services.BuildServiceProvider();
        var server = provider.GetRequiredService<ILakonaGameServer>();
        await using var rpcSession = TestRpcSession.Create(
            new ConfigurableSendTransport(WaitUntilCanceledAsync),
            new JsonRpcSerializer(),
            ownsTransport: true,
            connectionId: "connection-a");
        provider.GetRequiredService<GameFrameworkConnectionRegistry>()
            .Set("connection-a", new RpcNotificationChannel(rpcSession));
        var session = await server.StartSessionAsync(
            "player-a",
            "connection-a",
            TestContext.Current.CancellationToken);

        await server.TerminateSessionAsync(
            session,
            SessionTerminationReason.Policy,
            options: new SessionTerminationOptions
            {
                NotifyTimeout = TimeSpan.FromMilliseconds(10)
            },
            cancellationToken: TestContext.Current.CancellationToken);

        var entry = Assert.Single(logger.Entries);
        Assert.Equal(LogLevel.Debug, entry.Level);
        Assert.Contains("Timed out notifying terminated game session", entry.Message);
        Assert.Equal("connection-a", entry.Properties["ConnectionId"]);
        Assert.Equal(TimeSpan.FromMilliseconds(10), entry.Properties["NotifyTimeout"]);
    }

    [Fact]
    public async Task TerminateSessionLogsDebugWhenNotificationFails()
    {
        var services = new ServiceCollection().AddTestEndpointRuntimes();
        var logger = new RecordingLogger<DefaultLakonaGameServer>();
        services.AddSingleton<ILogger<DefaultLakonaGameServer>>(logger);
        services.AddSingleton<IGameSessionEstablishedNotifier, NoopGameSessionEstablishedNotifier>();
        services.AddLakonaGameServer();
        services.UseReadySingleNodeMembership();
        using var provider = services.BuildServiceProvider();
        var server = provider.GetRequiredService<ILakonaGameServer>();
        var exception = new InvalidOperationException("boom");
        var transport = new ConfigurableSendTransport(_ => throw exception);
        await using var rpcSession = TestRpcSession.Create(
            transport,
            new JsonRpcSerializer(),
            ownsTransport: true,
            connectionId: "connection-a");
        provider.GetRequiredService<GameFrameworkConnectionRegistry>()
            .Set("connection-a", new RpcNotificationChannel(rpcSession));
        var session = await server.StartSessionAsync(
            "player-a",
            "connection-a",
            TestContext.Current.CancellationToken);

        await server.TerminateSessionAsync(
            session,
            SessionTerminationReason.Policy,
            cancellationToken: TestContext.Current.CancellationToken);

        var entry = Assert.Single(logger.Entries);
        Assert.Equal(LogLevel.Debug, entry.Level);
        Assert.Equal(exception, entry.Exception);
        Assert.Contains("Failed to notify terminated game session", entry.Message);
        Assert.Equal("connection-a", entry.Properties["ConnectionId"]);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(25)]
    public async Task Termination_closes_connection_before_waiting_for_inflight_push_cleanup(
        int notifyTimeoutMilliseconds)
    {
        var ct = TestContext.Current.CancellationToken;
        var services = new ServiceCollection().AddTestEndpointRuntimes();
        services.AddSingleton<IGameSessionEstablishedNotifier, NoopGameSessionEstablishedNotifier>();
        services.AddLakonaGameServerReliablePush(options =>
        {
            options.MaxPendingBytesPerSession = 1024;
            options.MaxPendingBytesPerProcess = 1024;
        });
        services.AddLakonaGameServer();
        services.UseReadySingleNodeMembership();
        await using var provider = services.BuildServiceProvider();
        var server = provider.GetRequiredService<ILakonaGameServer>();
        var session = await server.StartSessionAsync("player-a", "connection-a", ct);
        var states = provider.GetRequiredService<GameHandshakeConnectionStateRegistry>();
        using var pendingHandshakes = new SemaphoreSlim(0, 1);
        await using var lease = states.RegisterPending("connection-a", TimeSpan.FromMinutes(1),
            pendingHandshakes, provider.GetRequiredService<ILoggerFactory>().CreateLogger("termination-test"));
        Assert.True(states.MarkComplete("connection-a"));
        using var sendCancellation = CancellationTokenSource.CreateLinkedTokenSource(ct, lease.SessionCancellation);
        var sendEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sendCanceled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSend = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var rpcSession = TestRpcSession.Create(new ConfigurableSendTransport(async token =>
        {
            sendEntered.TrySetResult();
            try { await WaitUntilCanceledAsync(token); }
            finally
            {
                sendCanceled.TrySetResult();
                await releaseSend.Task;
            }
        }), new JsonRpcSerializer(), ownsTransport: true, connectionId: "connection-a");
        var notifications = new RpcNotificationChannel(rpcSession);
        provider.GetRequiredService<GameFrameworkConnectionRegistry>().Set("connection-a", notifications);
        var history = provider.GetRequiredService<IReliablePushReplayBuffer>();
        var payload = new byte[700];
        var publishing = history.TryPublishAsync(session, "blocked", payload, static () => new(true),
            _ => notifications.SendRawAsync(1, 1, payload, cancellationToken: sendCancellation.Token),
            ct, retainedBytes: payload.Length).AsTask();
        Task? terminating = null;
        try
        {
            await sendEntered.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
            terminating = server.TerminateSessionAsync(session, SessionTerminationReason.Policy,
                options: new SessionTerminationOptions
                { NotifyTimeout = TimeSpan.FromMilliseconds(notifyTimeoutMilliseconds) },
                cancellationToken: ct).AsTask();

            await sendCanceled.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
            Assert.True(lease.SessionCancellation.IsCancellationRequested);
            Assert.Equal(SessionResumeStatus.Terminated,
                (await provider.GetRequiredService<IGameSessionRegistry>().TryResumeAsync(session, ct)).Status);
            Assert.False(terminating.IsCompleted);
            // A blocked send still owns its bytes. Other sessions can send without retaining.
            var overflow = new GameSessionKey("player-b", "overflow");
            await history.TryPublishAsync(overflow, "blocked", new byte[200], static () => new(true), _ => default, ct, retainedBytes: 200);
            Assert.False(history.CanReplayFrom(overflow, 0));
        }
        finally
        {
            sendCancellation.Cancel();
            releaseSend.TrySetResult();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                publishing.WaitAsync(TimeSpan.FromSeconds(5), ct));
            if (terminating is not null) await terminating.WaitAsync(TimeSpan.FromSeconds(5), ct);
        }

        Assert.False(history.CanReplayFrom(session, 1));
        var replayed = new List<ReliablePushRecord>();
        await history.TryReplayAsync(session, static () => new(0L), record => { replayed.Add(record); return default; },
            cancellationToken: ct);
        Assert.Empty(replayed);
        await history.TryPublishAsync(new GameSessionKey("player-c", "next-session"), "fits", payload, static () => new(true), _ => default, ct, retainedBytes: payload.Length);
    }

    [Fact]
    public async Task TerminateSessionPublishesLifecycleHookWithLiveCallbackAndContainsHandlerFailures()
    {
        var services = new ServiceCollection().AddTestEndpointRuntimes();
        var throwingHandler = new ThrowingLifecycleHandler();
        var recordingHandler = new RecordingLifecycleHandler();
        services.AddSingleton<IGameSessionLifecycleHandler>(throwingHandler);
        services.AddSingleton<IGameSessionLifecycleHandler>(recordingHandler);
        services.AddSingleton<IGameSessionEstablishedNotifier, NoopGameSessionEstablishedNotifier>();
        services.AddLakonaGameServer();
        services.UseReadySingleNodeMembership();
        using var provider = services.BuildServiceProvider();
        var server = provider.GetRequiredService<ILakonaGameServer>();
        var session = await server.StartSessionAsync(
            "player-a",
            "connection-a",
            TestContext.Current.CancellationToken);
        await using var connection = await TestFrameworkNotificationConnection.CreateAsync(
            provider.GetRequiredService<GameFrameworkConnectionRegistry>(),
            "connection-a",
            TestContext.Current.CancellationToken);

        await server.TerminateSessionAsync(
            session,
            SessionTerminationReason.Policy,
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.True(throwingHandler.WasCalled);
        Assert.Single(recordingHandler.Terminated);
        Assert.Equal(session, recordingHandler.Terminated[0].Session);
        Assert.Equal(
            SessionTerminationReason.Policy,
            (await connection.TerminationNotice.WaitAsync(
                TimeSpan.FromSeconds(2),
                TestContext.Current.CancellationToken)).Reason);
    }

    [Fact]
    public async Task TerminateSessionPublishesLifecycleHookWithoutLiveCallback()
    {
        var services = new ServiceCollection().AddTestEndpointRuntimes();
        var recordingHandler = new RecordingLifecycleHandler();
        services.AddSingleton<IGameSessionLifecycleHandler>(recordingHandler);
        services.AddLakonaGameServer();
        services.UseReadySingleNodeMembership();
        using var provider = services.BuildServiceProvider();
        var server = provider.GetRequiredService<ILakonaGameServer>();
        var session = await server.StartSessionAsync(
            "player-a",
            TestContext.Current.CancellationToken);

        await server.TerminateSessionAsync(
            session,
            SessionTerminationReason.Policy,
            cancellationToken: TestContext.Current.CancellationToken);

        var context = Assert.Single(recordingHandler.Terminated);
        Assert.Equal(session, context.Session);
        Assert.Equal(SessionTerminationReason.Policy, context.Notice.Reason);
    }

    [Fact]
    public async Task Termination_cleanup_ignores_caller_cancellation_after_terminal_commit()
    {
        using var cancellation = new CancellationTokenSource();
        var services = new ServiceCollection().AddTestEndpointRuntimes();
        services.AddSingleton<IGameSessionLifecycleHandler>(
            new CancelingTerminationHandler(cancellation));
        services.AddSingleton<IGameSessionEstablishedNotifier, NoopGameSessionEstablishedNotifier>();
        services.AddLakonaGameServer();
        services.UseReadySingleNodeMembership();
        await using var provider = services.BuildServiceProvider();
        var server = provider.GetRequiredService<ILakonaGameServer>();
        var session = await server.StartSessionAsync(
            "player-a",
            "connection-a",
            TestContext.Current.CancellationToken);

        await server.TerminateSessionAsync(
            session,
            SessionTerminationReason.Policy,
            cancellationToken: cancellation.Token);

        Assert.True(cancellation.IsCancellationRequested);
        Assert.Equal(
            SessionResumeStatus.Terminated,
            (await provider.GetRequiredService<IGameSessionRegistry>()
                .TryResumeAsync(session, TestContext.Current.CancellationToken)).Status);
    }

    private interface ITestNotificationCallback
    {
        ValueTask NotifyAsync(string payload);
    }

    private sealed class TestCallback : ITestNotificationCallback, IRpcNotificationDispatchTarget
    {
        public List<string> Delivered { get; } = new();

        public ValueTask DispatchEncodedNotificationAsync(int serviceId, int methodId, ReadOnlyMemory<byte> payload,
            RpcPushMetadata? metadata, CancellationToken cancellationToken = default)
        {
            Delivered.Add(JsonSerializer.Deserialize<string>(payload.Span)!);
            return default;
        }

        public ValueTask NotifyAsync(string payload)
        {
            Delivered.Add(payload);
            return default;
        }

        public ValueTask DispatchNotificationAsync<TPayload>(
            int serviceId,
            int methodId,
            TPayload payload,
            RpcPushMetadata? metadata,
            CancellationToken cancellationToken = default)
        {
            Delivered.Add(Assert.IsType<string>(payload));
            return default;
        }

    }

    private static int GetFreePort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            return ((IPEndPoint)listener.LocalEndpoint).Port;
        }
        finally
        {
            listener.Stop();
        }
    }

    private static void EnsureDevelopmentHotfixAssemblyExists()
    {
        var hotfixPath = Path.Combine(AppContext.BaseDirectory, "hotfix", "Server.Hotfix.dll");
        Directory.CreateDirectory(Path.GetDirectoryName(hotfixPath)!);
        WriteEmptyHotfixAssembly(hotfixPath);
    }

    private static void CompleteInstallation(string root, string assembly, string tag)
    {
        var manifest = new HotfixPackageManifest(Path.GetFileName(root), DateTimeOffset.UtcNow, assembly, "net10.0", tag, "test");
        File.WriteAllText(Path.Combine(root, "hotfix.json"), JsonSerializer.Serialize(manifest, HotfixAdminJson.Options));
        File.WriteAllLines(Path.Combine(root, "checksums.sha256"), new[] { assembly, "hotfix.json" }.Select(file =>
            Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(Path.Combine(root, file)))) + " " + file));
        File.WriteAllText(Path.Combine(root, "READY"), "");
    }

    private static void WriteEmptyHotfixAssembly(string path)
    {
        var references = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator)
            .Distinct(StringComparer.OrdinalIgnoreCase).Select(file => MetadataReference.CreateFromFile(file));
        var compilation = CSharpCompilation.Create("StartupHotfix" + Guid.NewGuid().ToString("N"),
            [CSharpSyntaxTree.ParseText("""
                using Lakona.Game.Server.Hotfix.Abstractions;
                [assembly: System.Reflection.AssemblyMetadata("LakonaBuildTag", "TestBuild1")]
                [assembly: HotfixApplication(typeof(Lakona.Game.Testing.Fixtures.App.Generated.HotfixApplicationMarker))]
                [assembly: HotfixManifest(1, 0)]
                """)], references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        using var stream = new MemoryStream();
        var result = compilation.Emit(stream);
        Assert.True(result.Success, string.Join(Environment.NewLine, result.Diagnostics));
        File.WriteAllBytes(path, stream.ToArray());
    }

    private static void ConfigureDefaultHotfix(
        IServiceCollection services,
        string baseDirectory,
        string debugWatcher)
    {
        LakonaGameServerBootstrapper.ConfigureDefaultHotfix(services, baseDirectory, new HotfixAdminOptions
        {
            DebugWatcher = debugWatcher,
            HotfixRoot = Path.Combine(baseDirectory, "hotfix"),
            BuildTag = "test"
        }, HotfixApplicationContract.FromApp(typeof(BootstrapSnapshotActor).Assembly));
    }

    private static LakonaGameRuntimeValidator CreateRuntimeValidator()
    {
        return new LakonaGameRuntimeValidator();
    }

    private sealed record ConfiguredValue(string Value);

    private sealed class GeneratedRegistrationProbe
    {
        public static bool Registered { get; private set; }

        public static void Reset()
        {
            Registered = false;
        }

        public sealed class Registration : ILakonaGameGeneratedServiceRegistration
        {
            public void Register(IServiceCollection services)
            {
                Registered = true;
                services.TryAddSingleton<GeneratedRegistrationProbe>();
            }
        }
    }

    public interface GeneratedRequiredServiceForTest
    {
        [RpcMethod(1)] ValueTask Run(int request);
    }

    private sealed class FixedHotfixRuntimeAccessor : IHotfixRuntimeAccessor
    {
        public FixedHotfixRuntimeAccessor(IServiceProvider services)
        {
            Current = new HotfixRuntimeSnapshot(new HotfixServiceInvoker(), services);
        }

        public HotfixRuntimeSnapshot Current { get; }
    }

    private sealed class ConfigurableSendTransport(
        Func<CancellationToken, ValueTask> sendFrame) : ITransport
    {
        public bool IsConnected => true;

        public ValueTask ConnectAsync(CancellationToken cancellationToken = default) => default;

        public ValueTask SendFrameAsync(
            ReadOnlyMemory<byte> frame,
            CancellationToken cancellationToken = default)
            => sendFrame(cancellationToken);

        public async ValueTask<TransportFrame> ReceiveFrameAsync(
            CancellationToken cancellationToken = default)
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return TransportFrame.Empty;
        }

        public ValueTask DisposeAsync() => default;
    }

    private static async ValueTask WaitUntilCanceledAsync(CancellationToken cancellationToken)
    {
        await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
    }

    public class LegacySessionRegistry : DispatchProxy
    {
        private readonly InMemoryGameSessionRegistry registry = new();

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            var result = targetMethod!.Invoke(registry, args);
            return result is ValueTask<GameSessionBindResult> binding ? LegacyResultAsync(binding) : result;
        }

        private static async ValueTask<GameSessionBindResult> LegacyResultAsync(ValueTask<GameSessionBindResult> binding)
            => new((await binding).SessionBecameActive);
    }

    public class TerminationSnapshotSessionRegistry : DispatchProxy
    {
        public GameSessionSnapshot? TerminatedSession { get; set; }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod?.Name == nameof(IGameSessionRegistry.MarkSessionTerminatedAsync))
            {
                return new ValueTask<GameSessionSnapshot?>(TerminatedSession);
            }

            throw new NotSupportedException(
                $"{targetMethod?.Name ?? "Unknown operation"} is not supported by this focused test registry.");
        }
    }

    private sealed class RecordingLogger<T> : ILogger<T>
    {
        public List<LogEntry> Entries { get; } = [];

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            var properties = state is IEnumerable<KeyValuePair<string, object?>> values
                ? values.ToDictionary(static pair => pair.Key, static pair => pair.Value)
                : new Dictionary<string, object?>();
            Entries.Add(new LogEntry(logLevel, exception, formatter(state, exception), properties));
        }
    }

    private sealed record LogEntry(
        LogLevel Level,
        Exception? Exception,
        string Message,
        IReadOnlyDictionary<string, object?> Properties);

    private sealed class CancelingTerminationHandler(CancellationTokenSource cancellation)
        : IGameSessionLifecycleHandler
    {
        public ValueTask OnConnectionOpenedAsync(
            GameConnectionContext context,
            CancellationToken cancellationToken = default) => default;

        public ValueTask OnSessionBoundAsync(
            GameSessionBindingContext context,
            CancellationToken cancellationToken = default) => default;

        public ValueTask OnSessionDisconnectedAsync(
            GameSessionBindingContext context,
            CancellationToken cancellationToken = default) => default;

        public ValueTask OnSessionExpiredAsync(
            GameSessionBindingContext context,
            CancellationToken cancellationToken = default) => default;

        public ValueTask OnSessionTerminatedAsync(
            GameSessionTerminationContext context,
            CancellationToken cancellationToken = default)
        {
            cancellation.Cancel();
            return default;
        }
    }

    private sealed class ThrowingLifecycleHandler : IGameSessionLifecycleHandler
    {
        public bool WasCalled { get; private set; }

        public ValueTask OnConnectionOpenedAsync(GameConnectionContext context, CancellationToken cancellationToken = default)
        {
            return default;
        }

        public ValueTask OnSessionBoundAsync(GameSessionBindingContext context, CancellationToken cancellationToken = default)
        {
            return default;
        }

        public ValueTask OnSessionDisconnectedAsync(GameSessionBindingContext context, CancellationToken cancellationToken = default)
        {
            return default;
        }

        public ValueTask OnSessionExpiredAsync(GameSessionBindingContext context, CancellationToken cancellationToken = default)
        {
            return default;
        }

        public ValueTask OnSessionTerminatedAsync(GameSessionTerminationContext context, CancellationToken cancellationToken = default)
        {
            WasCalled = true;
            throw new InvalidOperationException("boom");
        }
    }

    private sealed class RecordingLifecycleHandler : IGameSessionLifecycleHandler
    {
        public List<GameSessionTerminationContext> Terminated { get; } = [];

        public ValueTask OnConnectionOpenedAsync(GameConnectionContext context, CancellationToken cancellationToken = default)
        {
            return default;
        }

        public ValueTask OnSessionBoundAsync(GameSessionBindingContext context, CancellationToken cancellationToken = default)
        {
            return default;
        }

        public ValueTask OnSessionDisconnectedAsync(GameSessionBindingContext context, CancellationToken cancellationToken = default)
        {
            return default;
        }

        public ValueTask OnSessionExpiredAsync(GameSessionBindingContext context, CancellationToken cancellationToken = default)
        {
            return default;
        }

        public ValueTask OnSessionTerminatedAsync(GameSessionTerminationContext context, CancellationToken cancellationToken = default)
        {
            Terminated.Add(context);
            return default;
        }
    }

    private sealed class CustomClientNotificationRemoteDispatcher : IClientNotificationRemoteDispatcher
    {
        public ValueTask<ClientNotificationStatus> DispatchAsync(
            RouteLocation target,
            ClientNotificationCommand command,
            CancellationToken cancellationToken = default)
        {
            throw new InvalidOperationException(
                "Cluster composition retained a custom remote notification dispatcher.");
        }
    }

    internal sealed class FailingHotfixManager : IHotfixManager
    {
        public event EventHandler<HotfixReloadResult>? Reloaded
        {
            add { }
            remove { }
        }

        public HotfixSnapshot Current => new(
            Version: null,
            SourcePath: "",
            LoadedAtUtc: null,
            DispatchTableVersion: 0,
            Methods: [],
            LastReloadStatus: HotfixReloadStatus.Failed,
            LastFailureMessage: null,
            LastFailureExceptionType: null);

        public ValueTask<HotfixReloadResult> ValidateAsync(CancellationToken cancellationToken = default)
        {
            return ReloadAsync(cancellationToken);
        }

        public ValueTask<HotfixReloadResult> ValidateAsync(
            Lakona.Game.Server.Hotfix.Loading.IHotfixAssemblySource source,
            CancellationToken cancellationToken = default)
        {
            return ValidateAsync(cancellationToken);
        }

        public ValueTask<HotfixReloadResult> ReloadAsync(CancellationToken cancellationToken = default)
        {
            var result = new HotfixReloadResult(
                Status: HotfixReloadStatus.Failed,
                Current: Current,
                RequestedVersion: "1",
                RequestedPath: @"C:\app\hotfix\Server.Hotfix.dll",
                Diagnostics: ["missing assembly"],
                ErrorMessage: "Reload failed");
            return new ValueTask<HotfixReloadResult>(result);
        }
    }
}
