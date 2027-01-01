using System.Reflection;
using Lakona.Rpc.Client;
using Lakona.Rpc.Core;
using Lakona.Rpc.Serializer.Json;
using Lakona.Rpc.Server;
using Lakona.Rpc.Transport.Loopback;
using Xunit;

namespace Lakona.Rpc.Analyzers.Tests;

public sealed class RpcGeneratedBindingTests
{
    private const string First = "public class First : IFirst { public ValueTask<int> Read(int id) => new ValueTask<int>(id); }";
    private const string Exact = "public Second(IEvents events) { result = 1; }";
    private const string Wide = "public Second(object events) { result = 2; }";
    private const string Default = "public Second() { result = 3; }";
    private const string Ambiguous = "public Second(IA first) { } public Second(IB second) { }";

    [Theory]
    [InlineData(Exact + Wide + Default, true, 1)]
    [InlineData(Exact + Wide, false, 1)]
    [InlineData(Wide + Default, true, 2)]
    [InlineData(Default, false, 3)]
    public async Task AutomaticRegistrationExcludesOnlyGeneratedProxiesAndUsesTheBestConstructor(
        string constructors, bool dual, int result)
    {
        var assembly = Compile(constructors, dual);
        await VerifyResponses(builder => builder.BindGeneratedServicesFromAssembly(assembly), result);
    }

    [Theory]
    [InlineData("", "No service implementation")]
    [InlineData(First + " public class Another : First { }", "Multiple service implementations")]
    public void ZeroAndMultipleRealImplementationsReportTheContract(string implementations, string reason)
    {
        var assembly = Compile(Exact, true, implementations);
        var error = Assert.Throws<TargetInvocationException>(() =>
            RpcGeneratedServiceBinder.BindFromAssembly(assembly, new RpcServiceRegistry())).GetBaseException();
        Assert.Contains(reason, error.Message);
        Assert.Contains("IFirst", error.Message);
        Assert.DoesNotContain("FirstClient", error.Message);
    }

    [Theory]
    [InlineData(Ambiguous + Default, 3)]
    [InlineData("public Second(int number) { result = number; }", 4)]
    public async Task FailedAutomaticBindingDoesNotPublishASubsetOrPreventExplicitRecovery(string constructors, int expected)
    {
        var assembly = Compile(constructors, false);
        await VerifyResponses(builder =>
        {
            for (var retry = 0; retry < 2; retry++)
            {
                var failure = Assert.Throws<TargetInvocationException>(() => builder.BindGeneratedServicesFromAssembly(assembly));
                Assert.True(builder.ServiceRegistry.IsEmpty);
                Assert.Contains("Second", failure.GetBaseException().Message);
            }
            var bind = assembly.GetType("Bindings")!.GetMethod("Explicit")!.CreateDelegate<Action<RpcServiceRegistry>>();
            builder.ConfigureServices(bind);
        }, expected);
    }

    [Fact]
    public void LaterBinderFailurePreservesTheExistingRegistryAndNoGeneratedMethods()
    {
        var assembly = Compile(Default, false, extra: """
            public static class Extra
            {
                public static void BindAll(Lakona.Rpc.Server.RpcServiceRegistry registry) =>
                    registry.RegisterRaw(1, 1, (_, _, _, _) => default);
            }
            """);
        var registry = new RpcServiceRegistry();
        registry.RegisterRaw(7, 8, (_, _, _, _) => default);
        Assert.Throws<TargetInvocationException>(() => RpcGeneratedServiceBinder.BindFromAssembly(assembly, registry));
        Assert.True(registry.TryGetDescriptor(7, 8, out _));
        Assert.False(registry.TryGetDescriptor(1, 1, out _));
        Assert.False(registry.TryGetDescriptor(2, 1, out _));
    }

    private static Assembly Compile(string constructors, bool dual, string first = First, string extra = "")
    {
        var attribute = extra.Length == 0 ? "" : "[assembly: Lakona.Rpc.Server.RpcGeneratedServicesBinder(typeof(Extra))]";
        var manual = !dual && (constructors.Contains(Default) || constructors.Contains("Second(int")) ? $$"""
            public static class Bindings
            {
                public static void Explicit(Lakona.Rpc.Server.RpcServiceRegistry registry)
                {
                    Server.Generated.FirstBinder.Bind(registry, new First());
                    Server.Generated.SecondBinder.Bind(registry, new Second({{(constructors.Contains(Default) ? "" : "4")}}));
                }
            }
            """ : "";
        var compilation = AnalyzerTestHelpers.CreateCompilation($$"""
            using System.Threading.Tasks;
            using Lakona.Rpc.Core;
            {{attribute}}
            [RpcService(1)] public interface IFirst { [RpcMethod(1)] ValueTask<int> Read(int id); }
            [RpcService(2, NotificationContract = typeof(IEvents))]
            public interface ISecond { [RpcMethod(1)] ValueTask<int> Read(int id); }
            public interface IA { }
            public interface IB { }
            [RpcNotificationContract] public interface IEvents : IA, IB { [RpcNotification(1)] void Notice(int id); }
            {{first}}
            public class Second : ISecond
            {
                private readonly int result;
                {{constructors}}
                public ValueTask<int> Read(int id) => new ValueTask<int>(result);
            }
            {{extra}}
            {{manual}}
            """, "Generated_" + Guid.NewGuid().ToString("N"), includeClientRuntimeReference: dual);
        var result = AnalyzerTestHelpers.RunGenerator(compilation,
            new Dictionary<string, string> { ["build_property.LakonaRpcGeneratedNamespace"] = "Custom.Bindings" }, out var output);
        Assert.Empty(result.Diagnostics);
        using var image = new MemoryStream();
        var emit = output.Emit(image);
        Assert.True(emit.Success, string.Join(Environment.NewLine, emit.Diagnostics));
        return Assembly.Load(image.ToArray());
    }

    private static async Task VerifyResponses(Action<RpcServerHostBuilder> bind, int expected)
    {
        LoopbackTransport.CreatePair(out var peer, out var server);
        await server.ConnectAsync();
        using var stopping = new CancellationTokenSource();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var serializer = new JsonRpcSerializer();
        var builder = RpcServerHostBuilder.Create().UseSerializer(serializer)
            .UseAcceptor(new NotificationProxyTestHost.SingleConnectionAcceptor(server));
        bind(builder);
        var host = builder.Build();
        var running = host.RunAsync(stopping.Token).AsTask();
        try
        {
            await using var client = new RpcClientRuntime(peer, serializer);
            await client.StartAsync();
            Assert.Equal(9, await client.CallAsync(new RpcMethod<int, int>(1, 1), 9, deadline.Token));
            Assert.Equal(expected, await client.CallAsync(new RpcMethod<int, int>(2, 1), 9, deadline.Token));
        }
        finally
        {
            stopping.Cancel();
            await running.WaitAsync(deadline.Token);
        }
    }
}
