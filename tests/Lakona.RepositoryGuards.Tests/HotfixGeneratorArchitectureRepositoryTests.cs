using Lakona.RepositoryGuards.Tests.PackageVersions;
using Xunit;

namespace Lakona.RepositoryGuards.Tests;

public sealed class HotfixGeneratorArchitectureRepositoryTests
{
    [Fact]
    public void Actor_generator_has_one_reachable_emission_graph()
    {
        var generatorRoot = Path.Combine(
            GitChangeSetReader.FindRepositoryRoot(),
            "src",
            "Lakona.Game.Server.Hotfix.Generators");
        var source = Read(generatorRoot, "HotfixActorGenerator.cs");

        Assert.Contains("ActorAccessEmitter.Append(builder, contracts);", source, StringComparison.Ordinal);
        Assert.Contains("ActorBehaviorSelectorEmitter.Append(builder, contracts);", source, StringComparison.Ordinal);
        Assert.Contains("AppendActorRegistration(builder, contracts);", source, StringComparison.Ordinal);

        var accessEmitter = Read(generatorRoot, "ActorAccessEmitter.cs");
        var selectorEmitter = Read(generatorRoot, "ActorSelectorEmitter.cs");
        Assert.DoesNotContain("AppendActorPlacementSelector", accessEmitter, StringComparison.Ordinal);
        Assert.DoesNotContain("ActorPlacement<TActor, TKey>", selectorEmitter, StringComparison.Ordinal);

        var removedLegacyEmitters = new[]
        {
            "AppendActorContract(",
            "AppendHotfixActorsClass(",
            "AppendHotfixDistributedRef(",
            "AppendHotfixLocalRef(",
            "AppendHotfixPlacementRef(",
            "AppendHotfixStartupRef(",
            "AppendHotfixActorCallApi(",
            "AppendHotfixResolveBehaviorMethod("
        };

        foreach (var removedLegacyEmitter in removedLegacyEmitters)
        {
            Assert.DoesNotContain(removedLegacyEmitter, source, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void Hotfix_generator_implementation_is_split_by_product()
    {
        var generatorRoot = Path.Combine(
            GitChangeSetReader.FindRepositoryRoot(),
            "src",
            "Lakona.Game.Server.Hotfix.Generators");

        var entry = Read(generatorRoot, "HotfixGenerator.cs");
        Assert.Contains(
            "public sealed class HotfixGenerator : IIncrementalGenerator",
            entry,
            StringComparison.Ordinal);
        Assert.DoesNotContain("partial class HotfixGenerator", entry, StringComparison.Ordinal);
        Assert.Contains("void Initialize(", entry, StringComparison.Ordinal);
        Assert.Contains("HotfixRpcServiceGenerator.Register(context, options);", entry, StringComparison.Ordinal);
        Assert.Contains("new HotfixManifestGenerator()", entry, StringComparison.Ordinal);
        var emit = entry.IndexOf("manifest.Emit(", StringComparison.Ordinal);
        Assert.True(emit >= 0, "The Hotfix generator must emit the shared contract manifest.");

        foreach (var sourcePath in Directory.EnumerateFiles(generatorRoot, "*.cs"))
        {
            var source = File.ReadAllText(sourcePath);
            Assert.DoesNotContain("partial class HotfixGenerator", source, StringComparison.Ordinal);
            Assert.DoesNotContain("partial class HotfixActorGenerator", source, StringComparison.Ordinal);
        }

        // App RPC proxies register separately. Hotfix products contribute to one manifest per compilation.
        var products = new (string Module, string Method)[]
        {
            ("HotfixRpcServiceGenerator", "GenerateRpcServices"),
            ("HotfixActorGenerator", "Generate"),
            ("HotfixTimerGenerator", "ValidateActorTimers"),
            ("HotfixComponentGenerator", "GenerateComponentRegistration"),
            ("HotfixHttpGenerator", "ValidateHttpServices")
        };
        foreach (var (module, method) in products)
        {
            var source = Read(generatorRoot, module + ".cs");
            Assert.Contains($"internal static class {module}", source, StringComparison.Ordinal);
            Assert.Contains($"static void {method}(", source, StringComparison.Ordinal);
            foreach (var other in products.Where(product => product.Module != module))
                Assert.DoesNotContain($"void {other.Method}(", source, StringComparison.Ordinal);

            if (module == "HotfixRpcServiceGenerator")
            {
                Assert.Contains("internal static void Register(", source, StringComparison.Ordinal);
                continue;
            }

            Assert.DoesNotContain("internal static void Register(", source, StringComparison.Ordinal);
            Assert.Contains($"{module}.{method}(output, compilation, manifest);", entry[..emit], StringComparison.Ordinal);
        }

        var manifest = Read(generatorRoot, "HotfixManifestGenerator.cs");
        Assert.Contains("internal void Emit(", manifest, StringComparison.Ordinal);
        Assert.Contains("new HotfixRpcImplementation(context, compilation, this, application?.ContainingAssembly)", manifest, StringComparison.Ordinal);
        Assert.Contains("rpc.ValidateRequiredServices();", manifest, StringComparison.Ordinal);
    }

    private static string Read(string generatorRoot, string fileName)
    {
        var path = Path.Combine(generatorRoot, fileName);
        Assert.True(File.Exists(path), $"Required Hotfix generator product file is missing: {fileName}");
        return File.ReadAllText(path);
    }
}
