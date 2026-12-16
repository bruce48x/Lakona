using Microsoft.CodeAnalysis;
using Xunit;

namespace Lakona.Rpc.Analyzers.Tests;

public sealed class LakonaRpcSourceGeneratorTests
{
    [Fact]
    public void SourceGenerator_ClientAndServerReferences_ProduceCompilableGlue()
    {
        var compilation = AnalyzerTestHelpers.CreateCompilation(ContractWithCallbackSource);
        var runResult = AnalyzerTestHelpers.RunGenerator(
            compilation,
            new Dictionary<string, string>
            {
                ["build_property.LakonaRpcGeneratedNamespace"] = "Client.Generated",
                ["build_property.LakonaRpcServerGeneratedNamespace"] = "Server.Generated"
            },
            out var outputCompilation);

        Assert.Empty(runResult.Diagnostics);
        Assert.Empty(AnalyzerTestHelpers.ErrorDiagnostics(outputCompilation));

        var generatedHintNames = runResult.Results
            .Single()
            .GeneratedSources
            .Select(static source => source.HintName)
            .ToArray();

        Assert.Contains("PingServiceClient.g.cs", generatedHintNames);
        var pingServiceClient = GetGeneratedSource(runResult, "PingServiceClient.g.cs");
        Assert.Contains("\"Game.Contracts.IPingService\", \"PingAsync\"", pingServiceClient);
        Assert.Contains("PingNotificationsBinder.g.cs", generatedHintNames);
        Assert.Contains("RpcApi.g.cs", generatedHintNames);
        Assert.Contains("PingServiceBinder.g.cs", generatedHintNames);
        Assert.Contains("PingNotificationsProxy.g.cs", generatedHintNames);
        Assert.Contains("AllServicesBinder.g.cs", generatedHintNames);

        var pingServiceBinder = runResult.Results.Single().GeneratedSources.Single(static source => source.HintName == "PingServiceBinder.g.cs").SourceText.ToString();
        Assert.Contains("serviceName: \"Game.Contracts.IPingService\"", pingServiceBinder);
        Assert.Contains("methodName: \"PingAsync\"", pingServiceBinder);
        Assert.Contains("Func<RpcConnectionInfo", pingServiceBinder);
        Assert.Contains("registry.RegisterPerConnection", pingServiceBinder);
        Assert.DoesNotContain("RpcSession", pingServiceBinder);

        var pingNotificationsProxy = runResult.Results.Single().GeneratedSources.Single(static source => source.HintName == "PingNotificationsProxy.g.cs").SourceText.ToString();
        Assert.Contains("RpcNotificationChannel", pingNotificationsProxy);
        Assert.DoesNotContain("RpcSession", pingNotificationsProxy);

        var allServicesBinder = runResult.Results.Single().GeneratedSources.Single(static source => source.HintName == "AllServicesBinder.g.cs").SourceText.ToString();
        Assert.Contains("[assembly: RpcGeneratedServicesBinder(typeof(Server.Generated.AllServicesBinder))]", allServicesBinder);
        Assert.DoesNotContain("RpcSession", allServicesBinder);

        var rpcApi = runResult.Results.Single().GeneratedSources.Single(static source => source.HintName == "RpcApi.g.cs").SourceText.ToString();
        Assert.Contains("public event Action<RpcUnhandledNotificationContext>? UnhandledNotificationReceived", rpcApi);
        Assert.Contains("public event Action<RpcNotificationHandlerExceptionContext>? NotificationHandlerException", rpcApi);
    }

    [Fact]
    public void ServerApp_selects_contract_assemblies_before_checking_service_ids()
    {
        var unmarked = AnalyzerTestHelpers.EmitReference(AnalyzerTestHelpers.CreateCompilation(
            ContractWithCallbackSource, "Shared"));
        var options = new Dictionary<string, string> { ["build_property.LakonaProjectRole"] = "ServerApp" };
        var local = AnalyzerTestHelpers.CreateCompilation("""
            namespace Local
            {
                [Lakona.Rpc.Core.RpcService(1)]
                public interface ILocalService
                {
                    [Lakona.Rpc.Core.RpcMethod(1)]
                    System.Threading.Tasks.ValueTask RunAsync(int request);
                }
            }
            """, additionalReferences: [unmarked]);
        var result = AnalyzerTestHelpers.RunGenerator(local, options, out var output);
        Assert.Empty(result.Diagnostics);
        Assert.Empty(AnalyzerTestHelpers.ErrorDiagnostics(output));
        var sources = result.Results.Single().GeneratedSources;
        Assert.Contains(sources, item => item.HintName == "LocalServiceBinder.g.cs");
        Assert.DoesNotContain(sources, item => item.HintName == "PingServiceBinder.g.cs");

        var contracts = AnalyzerTestHelpers.CreateCompilation(ContractWithCallbackSource, "Microsoft.Game.Contracts",
            includeServerRuntimeReference: false, includeGameClientReference: false, includeClientRuntimeReference: false);
        var role = AnalyzerTestHelpers.RunGenerator(contracts,
            new Dictionary<string, string> { ["build_property.LakonaProjectRole"] = "  sHaReD  " }, out var marked);
        Assert.Empty(role.Diagnostics);
        Assert.Equal("LakonaSharedRole.g.cs", Assert.Single(role.Results.Single().GeneratedSources).HintName);
        var shared = AnalyzerTestHelpers.EmitReference((Microsoft.CodeAnalysis.CSharp.CSharpCompilation)marked);
        var imported = AnalyzerTestHelpers.CreateCompilation("", additionalReferences: [shared]);
        options["build_property._LakonaDirectProjectAssemblies"] = "Other";
        Assert.Empty(AnalyzerTestHelpers.RunGenerator(imported, options, out _).Results.Single().GeneratedSources);
        options["build_property._LakonaDirectProjectAssemblies"] = "Other|Microsoft.Game.Contracts";
        result = AnalyzerTestHelpers.RunGenerator(imported, options, out output);
        Assert.Empty(result.Diagnostics);
        Assert.Empty(AnalyzerTestHelpers.ErrorDiagnostics(output));
        Assert.Contains(result.Results.Single().GeneratedSources, item => item.HintName == "PingServiceBinder.g.cs");
    }

    [Fact]
    public void SourceGenerator_ServerAppRole_DerivesServerNamespaceFromRootNamespace()
    {
        var compilation = AnalyzerTestHelpers.CreateCompilation(ContractWithCallbackSource);
        var runResult = AnalyzerTestHelpers.RunGenerator(
            compilation,
            new Dictionary<string, string>
            {
                ["build_property.LakonaProjectRole"] = "ServerApp",
                ["build_property.RootNamespace"] = "Custom.Server",
                ["build_property.LakonaRpcServerGeneratedNamespace"] = "Conflicting.Generated"
            },
            out var outputCompilation);

        Assert.Empty(runResult.Diagnostics);
        Assert.Empty(AnalyzerTestHelpers.ErrorDiagnostics(outputCompilation));

        var generatedSources = runResult.Results.Single().GeneratedSources;
        Assert.Contains(generatedSources, static source => source.HintName == "PingServiceBinder.g.cs");
        var allServicesBinder = generatedSources
            .Single(static source => source.HintName == "AllServicesBinder.g.cs")
            .SourceText
            .ToString();
        Assert.Contains("namespace Custom.Server.Generated", allServicesBinder, StringComparison.Ordinal);
        Assert.DoesNotContain("Conflicting.Generated", allServicesBinder, StringComparison.Ordinal);
    }

    [Fact]
    public void SourceGenerator_HotfixRole_DoesNotGenerateStableBindings()
    {
        var compilation = AnalyzerTestHelpers.CreateCompilation(ContractWithCallbackSource);
        var runResult = AnalyzerTestHelpers.RunGenerator(
            compilation,
            new Dictionary<string, string>
            {
                ["build_property.LakonaProjectRole"] = "Hotfix"
            },
            out var outputCompilation);

        Assert.Empty(runResult.Diagnostics);
        Assert.Empty(AnalyzerTestHelpers.ErrorDiagnostics(outputCompilation));
        Assert.Empty(runResult.Results.Single().GeneratedSources);
    }

    [Fact]
    public void SourceGenerator_ReferencedContractAssembly_IsDiscoveredForClientGeneration()
    {
        var contractCompilation = AnalyzerTestHelpers.CreateCompilation(ReferencedContractSource, "Contracts");
        var contractReference = AnalyzerTestHelpers.EmitReference(contractCompilation);
        var appCompilation = AnalyzerTestHelpers.CreateCompilation(
            "public sealed class App { }",
            additionalReferences: new[] { contractReference });

        var runResult = AnalyzerTestHelpers.RunGenerator(
            appCompilation,
            null,
            out var outputCompilation);

        Assert.Empty(runResult.Diagnostics);
        Assert.Empty(AnalyzerTestHelpers.ErrorDiagnostics(outputCompilation));

        var generatedSource = string.Join(
            "\n",
            runResult.Results.Single().GeneratedSources.Select(static source => source.SourceText.ToString()));
        Assert.Contains("Referenced.Generated", generatedSource);
        Assert.Contains("ExternalServiceClient", generatedSource);
    }

    [Fact]
    public void SourceGenerator_RpcClientWithoutGameClientReference_AutoGeneratesOnlyRpcClient()
    {
        var compilation = AnalyzerTestHelpers.CreateCompilation(
            SimpleClientContractSource,
            includeServerRuntimeReference: false,
            includeGameClientReference: false);

        var runResult = AnalyzerTestHelpers.RunGenerator(compilation, null, out var outputCompilation);

        Assert.Empty(runResult.Diagnostics);
        Assert.Empty(AnalyzerTestHelpers.ErrorDiagnostics(outputCompilation));
        Assert.Contains("RpcApi.g.cs", runResult.Results.Single().GeneratedSources.Select(source => source.HintName));
        Assert.DoesNotContain(runResult.Results.Single().GeneratedSources, source => source.HintName == "LakonaGameClient.g.cs");
    }

    [Theory]
    [InlineData(false, false, false, null, false, false, false)]
    [InlineData(true, false, false, null, true, false, false)]
    [InlineData(true, true, false, null, true, false, true)]
    [InlineData(false, false, true, null, false, true, false)]
    [InlineData(true, false, true, null, true, true, false)]
    [InlineData(true, true, true, null, true, true, false)]
    [InlineData(true, true, true, "ServerApp", false, true, false)]
    [InlineData(true, true, true, "Hotfix", false, false, false)]
    [InlineData(false, false, true, "ServerApp", false, true, false)]
    [InlineData(false, false, true, "Hotfix", false, false, false)]
    [InlineData(false, false, true, "serverapp", false, true, false)]
    [InlineData(false, false, true, "hotfix", false, false, false)]
    public void SourceGenerator_RuntimeReferencesAndRole_DetermineGeneratedProducts(
        bool client, bool game, bool server, string? role,
        bool expectedClient, bool expectedServer, bool expectedGame)
    {
        var compilation = AnalyzerTestHelpers.CreateCompilation(
            ContractWithCallbackSource,
            includeServerRuntimeReference: server,
            includeGameClientReference: game,
            includeClientRuntimeReference: client);
        var options = role is null ? null : new Dictionary<string, string>
        {
            ["build_property.LakonaProjectRole"] = role
        };

        var runResult = AnalyzerTestHelpers.RunGenerator(compilation, options, out var outputCompilation);

        Assert.Empty(runResult.Diagnostics);
        Assert.Empty(AnalyzerTestHelpers.ErrorDiagnostics(outputCompilation));
        var names = runResult.Results.Single().GeneratedSources.Select(source => source.HintName).ToArray();
        Assert.Equal(expectedClient, names.Contains("RpcApi.g.cs"));
        Assert.Equal(expectedClient, names.Contains("PingServiceClient.g.cs"));
        Assert.Equal(expectedClient, names.Contains("PingNotificationsBinder.g.cs"));
        Assert.Equal(expectedServer, names.Contains("AllServicesBinder.g.cs"));
        Assert.Equal(expectedServer, names.Contains("PingServiceBinder.g.cs"));
        Assert.Equal(expectedGame, names.Contains("LakonaGameClient.g.cs"));
    }

    [Fact]
    public void SourceGenerator_UnityAssemblyCSharp_AutoGeneratesClientAndGameWrapper()
    {
        var compilation = AnalyzerTestHelpers.CreateCompilation(
            SimpleClientContractSource,
            assemblyName: "Assembly-CSharp",
            includeServerRuntimeReference: false);

        var runResult = AnalyzerTestHelpers.RunGenerator(compilation, null, out var outputCompilation);

        Assert.Empty(runResult.Diagnostics);
        Assert.Empty(AnalyzerTestHelpers.ErrorDiagnostics(outputCompilation));

        var generatedHintNames = runResult.Results.Single().GeneratedSources.Select(static source => source.HintName).ToArray();
        Assert.Contains("RpcApi.g.cs", generatedHintNames);
        Assert.Contains("PingServiceClient.g.cs", generatedHintNames);
        Assert.Contains("LakonaGameClient.g.cs", generatedHintNames);
        var generatedSource = string.Join(
            "\n",
            runResult.Results.Single().GeneratedSources.Select(static source => source.SourceText.ToString()));
        Assert.Contains("namespace Client.Generated", generatedSource);
    }

    [Fact]
    public void SourceGenerator_UnityCustomAssembly_AutoGeneratesClientAndGameWrapper()
    {
        var compilation = AnalyzerTestHelpers.CreateCompilation(
            SimpleClientContractSource,
            assemblyName: "Game.Client",
            additionalReferences: new[] { AnalyzerTestHelpers.CreateUnityEngineReference() },
            includeServerRuntimeReference: false);

        var runResult = AnalyzerTestHelpers.RunGenerator(compilation, null, out var outputCompilation);

        Assert.Empty(runResult.Diagnostics);
        Assert.Empty(AnalyzerTestHelpers.ErrorDiagnostics(outputCompilation));

        var generatedHintNames = runResult.Results.Single().GeneratedSources.Select(static source => source.HintName).ToArray();
        Assert.Contains("RpcApi.g.cs", generatedHintNames);
        Assert.Contains("PingServiceClient.g.cs", generatedHintNames);
        Assert.Contains("LakonaGameClient.g.cs", generatedHintNames);
    }

    [Fact]
    public void SourceGenerator_NotificationPush_AllowsVoidAndValueTaskReturns()
    {
        var compilation = AnalyzerTestHelpers.CreateCompilation(ContractWithAsyncCallbackSource);
        var runResult = AnalyzerTestHelpers.RunGenerator(
            compilation,
            null,
            out var outputCompilation);

        Assert.Empty(runResult.Diagnostics);
        Assert.Empty(AnalyzerTestHelpers.ErrorDiagnostics(outputCompilation));

        var callbackBinder = runResult.Results
            .Single()
            .GeneratedSources
            .Single(static source => source.HintName == "PingNotificationsBinder.g.cs")
            .SourceText
            .ToString();

        Assert.Contains("receiver.OnNotify(arg);", callbackBinder);
        Assert.Contains("return receiver.OnNotifyAsync(arg);", callbackBinder);

        var proxy = runResult.Results
            .Single()
            .GeneratedSources
            .Single(static source => source.HintName == "PingNotificationsProxy.g.cs")
            .SourceText
            .ToString();

        Assert.Contains("IRpcNotificationDispatchTarget", proxy);
        Assert.Contains("ValueTask IRpcNotificationDispatchTarget.DispatchNotificationAsync<TPayload>(int serviceId, int methodId", proxy);
        Assert.Contains("ValueTask IRpcNotificationDispatchTarget.DispatchEncodedNotificationAsync(int serviceId, int methodId, ReadOnlyMemory<byte> payload", proxy);
        Assert.DoesNotContain("DispatchNotificationAsync(string methodName", proxy);
        Assert.DoesNotContain("object?[] arguments", proxy);
        Assert.DoesNotContain("_ = _session.SendNotificationAsync", proxy);
    }

    [Fact]
    public void SourceGenerator_ServiceApiNames_OverrideConventionNames()
    {
        var compilation = AnalyzerTestHelpers.CreateCompilation(ContractWithExplicitApiNamesSource);
        var runResult = AnalyzerTestHelpers.RunGenerator(
            compilation,
            null,
            out var outputCompilation);

        Assert.Empty(runResult.Diagnostics);
        Assert.Empty(AnalyzerTestHelpers.ErrorDiagnostics(outputCompilation));

        var rpcApi = runResult.Results
            .Single()
            .GeneratedSources
            .Single(static source => source.HintName == "RpcApi.g.cs")
            .SourceText
            .ToString();

        Assert.Contains("public GameplayRpcGroup Gameplay { get; }", rpcApi);
        Assert.Contains("public global::Example.Contracts.IInventoryService Bag { get; }", rpcApi);
        Assert.DoesNotContain("public ExampleRpcGroup Example { get; }", rpcApi);
        Assert.DoesNotContain("public global::Example.Contracts.IInventoryService Inventory { get; }", rpcApi);
    }

    [Fact]
    public void SourceGenerator_DuplicateServiceApiNames_ReportDiagnostic()
    {
        var compilation = AnalyzerTestHelpers.CreateCompilation(ContractWithDuplicateApiNamesSource);
        var runResult = AnalyzerTestHelpers.RunGenerator(
            compilation,
            null,
            out _);

        var diagnostic = Assert.Single(runResult.Diagnostics);
        Assert.Equal("LAKONA40001", diagnostic.Id);
        Assert.Contains("Duplicate generated API service name 'World.Player'", diagnostic.GetMessage());
    }

    [Fact]
    public void SourceGenerator_GameClientWrapper_ForwardsApiAndAutoBindsCallbacks()
    {
        var runResult = AnalyzerTestHelpers.RunGenerator(
            AnalyzerTestHelpers.CreateCompilation(ContractWithCallbackSource, includeServerRuntimeReference: false),
            new Dictionary<string, string>
            {
                ["build_property.LakonaRpcGeneratedNamespace"] = "Client.Generated"
            },
            out var outputCompilation);

        Assert.Empty(runResult.Diagnostics);
        Assert.Empty(AnalyzerTestHelpers.ErrorDiagnostics(outputCompilation));

        var wrapper = GetGeneratedSource(runResult, "LakonaGameClient.g.cs");
        Assert.Contains("public sealed class LakonaGameClient : IAsyncDisposable", wrapper);
        Assert.Contains("public global::Client.Generated.RpcApi Api", wrapper);
        Assert.Contains("new LakonaGameClientLifecycle(options, client => CreateNotificationBindings(callbackReceivers).Bind(client))", wrapper);
        Assert.Contains("new global::Client.Generated.RpcApi(_lifecycle.Dispatcher)", wrapper);
        Assert.Contains("return _lifecycle.StartSessionAsync(sessionId, cancellationToken);", wrapper);
        Assert.Contains("_lifecycle.EnsureApiReady();", wrapper);
        Assert.Contains("return _lifecycle.ConnectAsync(ct);", wrapper);
        Assert.Contains("return _lifecycle.DisposeAsync();", wrapper);
        Assert.Contains("public event Action<Exception?>? Disconnected", wrapper);
        Assert.Contains("if (receiver is global::Game.Contracts.IPingNotifications pingNotifications)", wrapper);
        Assert.Contains("bindings.Add(pingNotifications);", wrapper);
        Assert.DoesNotContain("System.Reflection", wrapper);

    }

    [Theory]
    [InlineData(FrameworkSessionCallbackContractSource, true)]
    [InlineData(FrameworkSessionCallbackWithoutCancellationTokenSource, false)]
    [InlineData(FrameworkSessionCallbackRequiredCancellationTokenSource, true)]
    public void SourceGenerator_NotificationProxy_UsesDeclaredContractEvenForFrameworkTypeNames(
        string source, bool acceptsCancellationToken)
    {
        var runResult = AnalyzerTestHelpers.RunGenerator(
            AnalyzerTestHelpers.CreateCompilation(source),
            new Dictionary<string, string>
            {
                ["build_property.LakonaRpcServerGeneratedNamespace"] = "Server.Generated"
            },
            out var outputCompilation);

        Assert.Empty(runResult.Diagnostics);
        Assert.Empty(AnalyzerTestHelpers.ErrorDiagnostics(outputCompilation));

        var proxy = GetGeneratedSource(runResult, "LakonaGameSessionCallbackProxy.g.cs");
        Assert.Contains("private const int ServiceId = 5;", proxy);
        Assert.Contains(acceptsCancellationToken
            ? "return this._notifications.SendAsync<global::Lakona.Game.Abstractions.SessionTerminationNotice>(global::Server.Generated.LakonaGameSessionCallbackProxy.ServiceId, 9, notice, cancellationToken: cancellationToken);"
            : "return this._notifications.SendAsync<global::Lakona.Game.Abstractions.SessionTerminationNotice>(global::Server.Generated.LakonaGameSessionCallbackProxy.ServiceId, 9, notice);", proxy);
        Assert.Contains("return _notifications.SendAsync<global::Lakona.Game.Abstractions.SessionTerminationNotice>(serviceId, methodId, (global::Lakona.Game.Abstractions.SessionTerminationNotice)(object)payload!, metadata, cancellationToken);", proxy);
        Assert.Contains("ValueTask IRpcNotificationDispatchTarget.DispatchEncodedNotificationAsync(", proxy);
        Assert.Contains("return _notifications.SendRawAsync<global::Lakona.Game.Abstractions.SessionTerminationNotice>(serviceId, methodId, payload, metadata, cancellationToken);", proxy);
        Assert.DoesNotContain("LakonaInternalCodec", proxy);
        Assert.DoesNotContain("GameSessionNotificationRpcIds", proxy);
    }

    [Fact]
    public void SourceGenerator_GameClientWrapper_CompilesWithoutNotificationContracts()
    {
        var runResult = AnalyzerTestHelpers.RunGenerator(
            AnalyzerTestHelpers.CreateCompilation(SimpleClientContractSource, includeServerRuntimeReference: false),
            new Dictionary<string, string>
            {
                ["build_property.LakonaRpcGeneratedNamespace"] = "Client.Generated",
            },
            out var outputCompilation);

        Assert.Empty(runResult.Diagnostics);
        Assert.Empty(AnalyzerTestHelpers.ErrorDiagnostics(outputCompilation));

        var wrapper = GetGeneratedSource(runResult, "LakonaGameClient.g.cs");
        Assert.Contains("new LakonaGameClientLifecycle(options)", wrapper);
        Assert.DoesNotContain("LakonaGameClient(RpcClientOptions", wrapper, StringComparison.Ordinal);
        Assert.DoesNotContain("_options.RpcOptions", wrapper, StringComparison.Ordinal);
        Assert.Contains("LakonaGameClientLifecycle", wrapper);

        Assert.DoesNotContain("Platform", wrapper);
        Assert.DoesNotContain("GameVersion", wrapper);
        Assert.Contains("ValidateCallbackReceivers(callbackReceivers);", wrapper);
        Assert.Contains("throw new ArgumentNullException(nameof(callbackReceivers), \"Callback receiver cannot be null.\");", wrapper);
        Assert.DoesNotContain("RpcNotificationBindings", wrapper);
    }

    [Fact]
    public void SourceGenerator_ServiceReferencingUnmarkedInterface_ReportsDiagnostic()
    {
        var source = """
            using System.Threading.Tasks;
            using Lakona.Rpc.Core;

            namespace Game.Contracts
            {
                public sealed class Request { }
                public sealed class Reply { }
                public sealed class Update { }

                [RpcService(1, NotificationContract = typeof(IPingNotifications))]
                public interface IPingService
                {
                    [RpcMethod(1)]
                    ValueTask<Reply> PingAsync(Request request);
                }

                // Deliberately not marked with [RpcNotificationContract].
                public interface IPingNotifications
                {
                    [RpcNotification(1)]
                    void OnNotify(Update update);
                }
            }
            """;

        var runResult = AnalyzerTestHelpers.RunGenerator(
            AnalyzerTestHelpers.CreateCompilation(source),
            null,
            out _);

        var diagnostic = Assert.Single(runResult.Diagnostics);
        Assert.Equal("LAKONA40001", diagnostic.Id);
        Assert.Contains("was not found or is missing a valid [RpcNotificationContract] contract.", diagnostic.GetMessage());
    }

    [Fact]
    public void SourceGenerator_ServiceReferencingNonInterfaceType_ReportsDiagnostic()
    {
        var source = """
            using System.Threading.Tasks;
            using Lakona.Rpc.Core;

            namespace Game.Contracts
            {
                public sealed class Request { }
                public sealed class Reply { }
                public sealed class Update { }

                [RpcService(1, NotificationContract = typeof(Update))]
                public interface IPingService
                {
                    [RpcMethod(1)]
                    ValueTask<Reply> PingAsync(Request request);
                }
            }
            """;

        var runResult = AnalyzerTestHelpers.RunGenerator(
            AnalyzerTestHelpers.CreateCompilation(source),
            null,
            out _);

        var diagnostic = Assert.Single(runResult.Diagnostics);
        Assert.Equal("LAKONA40001", diagnostic.Id);
        Assert.Contains("was not found or is missing a valid [RpcNotificationContract] contract.", diagnostic.GetMessage());
    }

    [Fact]
    public void SourceGenerator_TwoServicesReferencingSameNotificationContract_ReportsDiagnostic()
    {
        var source = """
            using System.Threading.Tasks;
            using Lakona.Rpc.Core;

            namespace Game.Contracts
            {
                public sealed class Request { }
                public sealed class Reply { }
                public sealed class Update { }

                // Deliberately declare the higher service id first. Diagnostics
                // must use protocol ordering rather than syntax-tree order.
                [RpcService(2, NotificationContract = typeof(INotifications))]
                public interface ISecondService
                {
                    [RpcMethod(1)]
                    ValueTask<Reply> SecondAsync(Request request);
                }

                [RpcService(1, NotificationContract = typeof(INotifications))]
                public interface IFirstService
                {
                    [RpcMethod(1)]
                    ValueTask<Reply> FirstAsync(Request request);
                }

                [RpcNotificationContract]
                public interface INotifications
                {
                    [RpcNotification(1)]
                    void OnNotify(Update update);
                }
            }
            """;

        var runResult = AnalyzerTestHelpers.RunGenerator(
            AnalyzerTestHelpers.CreateCompilation(source),
            null,
            out _);

        var diagnostic = Assert.Single(runResult.Diagnostics);
        Assert.Equal("LAKONA40001", diagnostic.Id);
        Assert.Equal(
            "Notification contract interface 'global::Game.Contracts.INotifications' is referenced by multiple RPC services: 'global::Game.Contracts.IFirstService' and 'global::Game.Contracts.ISecondService'. Each notification contract may be referenced by at most one RPC service.",
            diagnostic.GetMessage());
    }

    [Fact]
    public void SourceGenerator_MarkedButUnreferencedNotificationContract_GeneratesNoGlueAndNoError()
    {
        var source = """
            using System.Threading.Tasks;
            using Lakona.Rpc.Core;

            namespace Game.Contracts
            {
                public sealed class Request { }
                public sealed class Reply { }
                public sealed class Update { }

                [RpcService(1)]
                public interface IPingService
                {
                    [RpcMethod(1)]
                    ValueTask<Reply> PingAsync(Request request);
                }

                [RpcNotificationContract]
                public interface IUnreferencedCallback
                {
                    [RpcNotification(1)]
                    void OnNotify(Update update);
                }
            }
            """;

        var runResult = AnalyzerTestHelpers.RunGenerator(
            AnalyzerTestHelpers.CreateCompilation(source),
            null,
            out var outputCompilation);

        Assert.Empty(runResult.Diagnostics);
        Assert.Empty(AnalyzerTestHelpers.ErrorDiagnostics(outputCompilation));

        var generatedHintNames = runResult.Results.Single().GeneratedSources.Select(static source => source.HintName).ToArray();
        Assert.DoesNotContain("UnreferencedCallbackBinder.g.cs", generatedHintNames);
        Assert.DoesNotContain("UnreferencedCallbackProxy.g.cs", generatedHintNames);
    }

    [Fact]
    public void SourceGenerator_ServiceWithoutNotificationContract_RemainsValid()
    {
        var runResult = AnalyzerTestHelpers.RunGenerator(
            AnalyzerTestHelpers.CreateCompilation(SimpleClientContractSource),
            null,
            out var outputCompilation);

        Assert.Empty(runResult.Diagnostics);
        Assert.Empty(AnalyzerTestHelpers.ErrorDiagnostics(outputCompilation));

        var generatedHintNames = runResult.Results.Single().GeneratedSources.Select(static source => source.HintName).ToArray();
        Assert.Contains("PingServiceBinder.g.cs", generatedHintNames);
        Assert.DoesNotContain("NotificationsBinder.g.cs", generatedHintNames);
        Assert.DoesNotContain("NotificationsProxy.g.cs", generatedHintNames);
    }

    [Fact]
    public void SourceGenerator_NotificationGlue_UsesOwningServiceIdAndUnchangedMethodIds()
    {
        var runResult = AnalyzerTestHelpers.RunGenerator(
            AnalyzerTestHelpers.CreateCompilation(ContractWithAsyncCallbackSource),
            null,
            out var outputCompilation);

        Assert.Empty(runResult.Diagnostics);
        Assert.Empty(AnalyzerTestHelpers.ErrorDiagnostics(outputCompilation));

        var binder = GetGeneratedSource(runResult, "PingNotificationsBinder.g.cs");
        Assert.Contains("private const int ServiceId = 1;", binder);
        Assert.Contains("= new(ServiceId, 1, \"Game.Contracts.IPingNotifications.OnNotify\");", binder);
        Assert.Contains("= new(ServiceId, 2, \"Game.Contracts.IPingNotifications.OnNotifyAsync\");", binder);

        var proxy = GetGeneratedSource(runResult, "PingNotificationsProxy.g.cs");
        Assert.Contains("private const int ServiceId = 1;", proxy);
        Assert.Contains("SendAsync<global::Game.Contracts.NotifyRequest>(global::Server.Generated.PingNotificationsProxy.ServiceId, 1, request", proxy);
        Assert.Contains("SendAsync<global::Game.Contracts.NotifyRequest>(global::Server.Generated.PingNotificationsProxy.ServiceId, 2, request", proxy);

        var serviceBinder = GetGeneratedSource(runResult, "PingServiceBinder.g.cs");
        Assert.Contains("Func<global::Game.Contracts.IPingNotifications, global::Game.Contracts.IPingService>", serviceBinder);
    }

    private static string GetGeneratedSource(GeneratorDriverRunResult runResult, string hintName) =>
        runResult.Results
            .Single()
            .GeneratedSources
            .Single(source => source.HintName == hintName)
            .SourceText
            .ToString();

    private const string ContractWithCallbackSource = """
        using System.Threading.Tasks;
        using Lakona.Rpc.Core;

        namespace Game.Contracts
        {
            public sealed class PingRequest
            {
                public string Message { get; set; } = string.Empty;
            }

            public sealed class PingReply
            {
                public string Message { get; set; } = string.Empty;
            }

            public sealed class NotifyRequest
            {
                public string Message { get; set; } = string.Empty;
            }

            [RpcService(1, NotificationContract = typeof(IPingNotifications))]
            public interface IPingService
            {
                [RpcMethod(1)]
                ValueTask<PingReply> PingAsync(PingRequest request);
            }

            [RpcNotificationContract]
            public interface IPingNotifications
            {
                [RpcNotification(1)]
                void OnNotify(NotifyRequest request);
            }
        }
        """;

    private const string ReferencedContractSource = """
        using System.Threading.Tasks;
        using Lakona.Rpc.Core;

        namespace Referenced.Generated
        {
            public sealed class ExternalRequest { }
            public sealed class ExternalReply { }

            [RpcService(23)]
            public interface IExternalService
            {
                [RpcMethod(1)]
                ValueTask<ExternalReply> CallAsync(ExternalRequest request);
            }
        }
        """;

    private const string SimpleClientContractSource = """
        using System.Threading.Tasks;
        using Lakona.Rpc.Core;

        namespace UnityContracts
        {
            public sealed class PingRequest { }
            public sealed class PingReply { }

            [RpcService(7)]
            public interface IPingService
            {
                [RpcMethod(1)]
                ValueTask<PingReply> PingAsync(PingRequest request);
            }
        }
        """;

    private const string ContractWithAsyncCallbackSource = """
        using System.Threading.Tasks;
        using Lakona.Rpc.Core;

        namespace Game.Contracts
        {
            public sealed class PingRequest { }
            public sealed class PingReply { }
            public sealed class NotifyRequest { }

            [RpcService(1, NotificationContract = typeof(IPingNotifications))]
            public interface IPingService
            {
                [RpcMethod(1)]
                ValueTask<PingReply> PingAsync(PingRequest request);
            }

            [RpcNotificationContract]
            public interface IPingNotifications
            {
                [RpcNotification(1)]
                void OnNotify(NotifyRequest request);

                [RpcNotification(2)]
                ValueTask OnNotifyAsync(NotifyRequest request);
            }
        }
        """;

    private const string ContractWithExplicitApiNamesSource = """
        using System.Threading.Tasks;
        using Lakona.Rpc.Core;

        namespace Example.Contracts
        {
            public sealed class InventoryRequest { }
            public sealed class InventoryReply { }

            [RpcService(1, ApiGroup = "Gameplay", ApiName = "Bag")]
            public interface IInventoryService
            {
                [RpcMethod(1)]
                ValueTask<InventoryReply> GetAsync(InventoryRequest request);
            }
        }
        """;

    private const string ContractWithDuplicateApiNamesSource = """
        using System.Threading.Tasks;
        using Lakona.Rpc.Core;

        namespace Example.Contracts
        {
            public sealed class PlayerRequest { }
            public sealed class PlayerReply { }

            [RpcService(1, ApiGroup = "World", ApiName = "Player")]
            public interface IPlayerService
            {
                [RpcMethod(1)]
                ValueTask<PlayerReply> GetAsync(PlayerRequest request);
            }

            [RpcService(2, ApiGroup = "World", ApiName = "Player")]
            public interface IAvatarService
            {
                [RpcMethod(1)]
                ValueTask<PlayerReply> GetAsync(PlayerRequest request);
            }
        }
        """;

    private const string FrameworkSessionCallbackContractSource = """
        using System.Threading;
        using System.Threading.Tasks;
        using Lakona.Rpc.Core;

        namespace Lakona.Game.Abstractions
        {
            public sealed class FrameworkRequest { }
            public sealed class FrameworkReply { }

            [RpcService(5, NotificationContract = typeof(ILakonaGameSessionCallback))]
            public interface IFrameworkSessionService
            {
                [RpcMethod(1)]
                ValueTask<FrameworkReply> PingAsync(FrameworkRequest request);
            }

            [RpcNotificationContract]
            public interface ILakonaGameSessionCallback
            {
                [RpcNotification(9)]
                ValueTask OnSessionTerminatedAsync(
                    SessionTerminationNotice notice,
                    CancellationToken cancellationToken = default);
            }
        }
        """;

    private const string FrameworkSessionCallbackWithoutCancellationTokenSource = """
        using System.Threading.Tasks;
        using Lakona.Rpc.Core;

        namespace Lakona.Game.Abstractions
        {
            public sealed class FrameworkRequest { }
            public sealed class FrameworkReply { }

            [RpcService(5, NotificationContract = typeof(ILakonaGameSessionCallback))]
            public interface IFrameworkSessionService
            {
                [RpcMethod(1)]
                ValueTask<FrameworkReply> PingAsync(FrameworkRequest request);
            }

            [RpcNotificationContract]
            public interface ILakonaGameSessionCallback
            {
                [RpcNotification(9)]
                ValueTask OnSessionTerminatedAsync(SessionTerminationNotice notice);
            }
        }
        """;

    private const string FrameworkSessionCallbackRequiredCancellationTokenSource = """
        using System.Threading;
        using System.Threading.Tasks;
        using Lakona.Rpc.Core;

        namespace Lakona.Game.Abstractions
        {
            public sealed class FrameworkRequest { }
            public sealed class FrameworkReply { }

            [RpcService(5, NotificationContract = typeof(ILakonaGameSessionCallback))]
            public interface IFrameworkSessionService
            {
                [RpcMethod(1)]
                ValueTask<FrameworkReply> PingAsync(FrameworkRequest request);
            }

            [RpcNotificationContract]
            public interface ILakonaGameSessionCallback
            {
                [RpcNotification(9)]
                ValueTask OnSessionTerminatedAsync(
                    SessionTerminationNotice notice,
                    CancellationToken cancellationToken);
            }
        }
        """;
}
