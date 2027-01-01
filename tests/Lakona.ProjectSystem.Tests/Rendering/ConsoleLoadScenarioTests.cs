using System.Runtime.Loader;
using Lakona.Game.LoadTesting;
using Lakona.ProjectSystem.Generation.Rendering.Client;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Xunit;

namespace Lakona.ProjectSystem.Tests.Rendering;

public sealed class ConsoleLoadScenarioTests
{
    [Fact]
    public async Task OnlyAcceptedLoginsContributeLatency()
    {
        const string fixture = """
            global using System;
            global using System.Threading;
            global using System.Threading.Tasks;
            using Client.LoadScenarios;
            using Lakona.Game.LoadTesting;
            using Shared.Contracts.Game;

            namespace Shared.Contracts.Game
            {
                public record LoginRequest { public string PlayerName { get; set; } = ""; }
                public record LoginReply(bool Success, string Error);
                public record PlayerInput { public float DirectionX, DirectionY; }
            }
            namespace Client.ClientRuntime
            {
                public record ConsoleClientSettings(string Reply);
                public static class GameClientFactory
                {
                    public static Stub Create(ConsoleClientSettings settings) => new Stub(settings.Reply);
                }
                public sealed class Stub(string reply) : IAsyncDisposable
                {
                    public Stub Api => this;
                    public Stub Shared => this;
                    public Stub Game => this;
                    public ValueTask ConnectAsync(CancellationToken token) => default;
                    public ValueTask DisposeAsync() => default;
                    public ValueTask<LoginReply?> LoginAsync(LoginRequest request) =>
                        ValueTask.FromResult<LoginReply?>(reply == "null" ? null : new LoginReply(reply == "ok", "refused"));
                    public ValueTask SubmitInputAsync(PlayerInput input) => throw new InvalidOperationException("stop after login");
                }
            }
            public static class Probe
            {
                public static ILoadScenario Create(string reply) => new GameLoadScenario(new(new(reply), 1));
            }
            """;
        var references = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator)
            .Append(typeof(LoadRunner).Assembly.Location).Distinct().Select(path => MetadataReference.CreateFromFile(path));
        var compilation = CSharpCompilation.Create("ConsoleProbe",
            new[] { fixture, ConsoleClientCodeTemplates.RenderGameLoadScenarioOptions(), ConsoleClientCodeTemplates.RenderGameLoadScenario() }
                .Select(source => CSharpSyntaxTree.ParseText(source)), references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        using var stream = new MemoryStream();
        var emit = compilation.Emit(stream, cancellationToken: TestContext.Current.CancellationToken);
        Assert.True(emit.Success, string.Join(Environment.NewLine, emit.Diagnostics));
        stream.Position = 0;
        var loader = new AssemblyLoadContext(null, isCollectible: true);
        try
        {
            var create = loader.LoadFromStream(stream).GetType("Probe")!.GetMethod("Create")!
                .CreateDelegate<Func<string, ILoadScenario>>();
            foreach (var response in new[] { "null", "refused", "ok" })
            {
                var summary = await new LoadRunner().RunAsync(create(response), new(1, default, TimeSpan.FromSeconds(10)),
                    TestContext.Current.CancellationToken);
                Assert.Equal(response == "ok" ? "input" : "login", Assert.Single(summary.Errors).OperationName);
                Assert.Equal(1, summary.FailedOperations);
                Assert.Equal(response == "ok" ? 1 : 0, summary.Latencies.Count(sample => sample.OperationName == "login"));
            }
        }
        finally { loader.Unload(); }
    }
}
