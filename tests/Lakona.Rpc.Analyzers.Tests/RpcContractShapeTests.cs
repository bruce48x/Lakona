using Xunit;

namespace Lakona.Rpc.Analyzers.Tests;

public sealed class RpcContractShapeTests
{
    [Theory]
    [InlineData(" : IBase", "", "IQuery")]
    [InlineData("<T>", "", "IQuery")]
    [InlineData("", "[RpcMethod(2)] ValueTask Missing(ref int id);", "Missing")]
    [InlineData("", "[RpcMethod(2)] ValueTask Missing<T>(int id);", "Missing")]
    [InlineData("", "ValueTask Missing(int id);", "Missing")]
    [InlineData("", "int Missing { get; }", "Missing")]
    public void UnsupportedServicesFailAtTheSourceForBothTargets(string suffix, string member, string location)
    {
        var source = $$"""
            using Lakona.Rpc.Core;
            using System.Threading.Tasks;
            public interface IBase { [RpcMethod(3)] ValueTask Inherited(int id); }
            [RpcService(11)]
            public interface IQuery{{suffix}} { [RpcMethod(1)] ValueTask Read(int id); {{member}} }
            """;
        foreach (var client in new[] { true, false })
        {
            var compilation = AnalyzerTestHelpers.CreateCompilation(source,
                includeClientRuntimeReference: client, includeServerRuntimeReference: !client);
            Assert.Empty(AnalyzerTestHelpers.ErrorDiagnostics(compilation));
            var result = AnalyzerTestHelpers.RunGenerator(compilation, null, out _);
            var diagnostic = Assert.Single(result.Diagnostics);
            Assert.Equal("LAKONA40001", diagnostic.Id);
            Assert.Equal(location, diagnostic.Location.SourceTree!.GetText().ToString(diagnostic.Location.SourceSpan));
            Assert.Empty(Assert.Single(result.Results).GeneratedSources);
        }
    }

    [Fact]
    public void PublicTypeCollisionNamesBothContractsBeforeAnyFilesAreEmitted()
    {
        var compilation = AnalyzerTestHelpers.CreateCompilation("""
            using Lakona.Rpc.Core;
            using System.Threading.Tasks;
            namespace A { [RpcService(7)] public interface IQuest { [RpcMethod(1)] ValueTask Read(int id); } }
            namespace B { [RpcService(8)] public interface IQuest { [RpcMethod(2)] ValueTask Read(int id); } }
            """);
        var result = AnalyzerTestHelpers.RunGenerator(compilation, null, out _);
        var error = Assert.Single(result.Diagnostics);
        Assert.Contains("A.IQuest", error.GetMessage());
        Assert.Contains("B.IQuest", error.GetMessage());
        Assert.Empty(Assert.Single(result.Results).GeneratedSources);
    }

    [Fact]
    public void ReservedClientNameIsRejectedBeforeEmission()
    {
        var compilation = AnalyzerTestHelpers.CreateCompilation("""
            using Lakona.Rpc.Core;
            using System.Threading.Tasks;
            [RpcService(1)] public interface IRpc { [RpcMethod(1)] ValueTask Read(int id); }
            """);
        var result = AnalyzerTestHelpers.RunGenerator(compilation, null, out _);
        Assert.Contains("RpcClient", Assert.Single(result.Diagnostics).GetMessage());
        Assert.Empty(Assert.Single(result.Results).GeneratedSources);
    }

    [Fact]
    public void EscapedMethodsOverloadsAndShadowingParametersProduceCompilableGlue()
    {
        var compilation = AnalyzerTestHelpers.CreateCompilation("""
            using System.Threading.Tasks;
            using Lakona.Rpc.Core;
            [RpcService(1, NotificationContract = typeof(IEvents))]
            public interface IQuery
            {
                [RpcMethod(1)] ValueTask Read(int ct);
                [RpcMethod(2)] ValueTask Read(string _client);
                [RpcMethod(3)] ValueTask<int> @class(int classRpcMethod);
                [RpcMethod(4)] ValueTask<int> Find(int Find);
                [RpcMethod(5)] ValueTask<int> Next(int nextRpcMethod);
            }
            [RpcNotificationContract]
            public interface IEvents
            {
                [RpcNotification(1)] void @event(int id);
                [RpcNotification(2)] void @event(string id);
            }
            public class Probe
            {
                public ValueTask Invoke(Client.Generated.QueryClient client) => client.Read(ct: 42);
            }
            """);
        var result = AnalyzerTestHelpers.RunGenerator(compilation, null, out var output);
        Assert.Empty(result.Diagnostics);
        Assert.Empty(AnalyzerTestHelpers.ErrorDiagnostics(output));
    }
}
