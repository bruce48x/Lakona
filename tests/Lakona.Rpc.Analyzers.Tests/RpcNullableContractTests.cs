using System.Runtime.Loader;
using Microsoft.CodeAnalysis;
using Xunit;

namespace Lakona.Rpc.Analyzers.Tests;

public sealed class RpcNullableContractTests
{
    [Fact]
    public async Task NullableRequestsWarnAtTheirParametersAndResultsAndNotificationsKeepTheirAnnotations()
    {
        var compilation = AnalyzerTestHelpers.CreateCompilation("""
            #nullable enable
            using System.Threading.Tasks;
            using Lakona.Rpc.Core;

            [RpcService(7, NotificationContract = typeof(INotices))]
            public interface IService
            {
                [RpcMethod(1)] ValueTask<string?> Read(string? query);
                [RpcMethod(2)] ValueTask Save(int? number);
                [RpcMethod(3)] ValueTask SaveAll(string?[] values);
            }

            [RpcNotificationContract]
            public interface INotices
            {
                [RpcNotification(4)] ValueTask Optional(string? maybe);
                [RpcNotification(5)] void Required(string value);
            }

            public static class Probe
            {
                public static void Reject() => new Server.Generated.NoticesProxy(default!).Required(null!);
            }
            """);
        var warnings = await AnalyzerTestHelpers.RunContractIdAnalyzerAsync(compilation);
        Assert.Equal(["number", "query"], warnings.Select(diagnostic =>
        {
            Assert.Equal("LAKONA30007", diagnostic.Id);
            Assert.Equal(DiagnosticSeverity.Warning, diagnostic.Severity);
            return diagnostic.Location.SourceTree!.GetText().ToString(diagnostic.Location.SourceSpan);
        }).Order());
        var result = AnalyzerTestHelpers.RunGenerator(compilation, null, out var output);
        Assert.Empty(result.Diagnostics);
        Assert.Empty(AnalyzerTestHelpers.ErrorDiagnostics(output));
        var generated = string.Join("\n", Assert.Single(result.Results).GeneratedSources.Select(s => s.SourceText.ToString()));
        Assert.Contains("ValueTask<string?> Read(string? query", generated);
        Assert.Contains("SaveAll(string?[] values", generated);
        Assert.Contains("Optional(string? maybe)", generated);
        Assert.DoesNotContain("maybe is null", generated);
        Assert.Contains("value is null", generated);
        Assert.Contains("payload is null", generated);
        using var image = new MemoryStream();
        var emitted = output.Emit(image);
        Assert.True(emitted.Success, string.Join(Environment.NewLine, emitted.Diagnostics));
        var context = new AssemblyLoadContext("nullable-notifications", isCollectible: true);
        try
        {
            image.Position = 0;
            var reject = context.LoadFromStream(image).GetType("Probe")!.GetMethod("Reject")!.CreateDelegate<Action>();
            Assert.Throws<ArgumentNullException>("value", reject);
        }
        finally { context.Unload(); }
    }
}
