using System.Reflection;
using Lakona.Testing.Compilation;
using System.Runtime.Loader;
using Lakona.Game.Server.Actors;
using Lakona.Game.Server.Hotfix.Generators;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;

namespace Lakona.Game.Server.Hotfix.Tests;

internal static class HotfixFixtureCompiler
{
    internal static Compilation Generate(CSharpCompilation compilation, bool allowInvalid = false)
    {
        var output = Generate(compilation, out var errors);
        if (!allowInvalid && errors.Length != 0)
            throw new InvalidOperationException(string.Join(Environment.NewLine, errors.Select(d => d.ToString())));
        return output;
    }

    internal static Compilation Generate(CSharpCompilation compilation, out Diagnostic[] errors)
    {
        CSharpGeneratorDriver.Create([new HotfixGenerator().AsSourceGenerator()], optionsProvider: new ProjectOptions("Hotfix"))
            .RunGeneratorsAndUpdateCompilation(compilation.WithTestApplication(), out var generated, out var diagnostics);
        errors = diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).ToArray();
        return generated;
    }

    internal sealed class ProjectOptions(string role) : AnalyzerConfigOptionsProvider
    {
        public override AnalyzerConfigOptions GlobalOptions { get; } = new Role(role);
        public override AnalyzerConfigOptions GetOptions(SyntaxTree tree) => GlobalOptions;
        public override AnalyzerConfigOptions GetOptions(AdditionalText textFile) => GlobalOptions;

        private sealed class Role(string role) : AnalyzerConfigOptions
        {
            public override bool TryGetValue(string key, out string value)
            {
                value = role;
                return key == "build_property.LakonaProjectRole";
            }
        }
    }
}

internal sealed record TwoAssemblyHotfixFixture(Assembly StableAssembly, Assembly HotfixAssembly)
{
    public static TwoAssemblyHotfixFixture Create(string stableSource, string hotfixSource)
    {
        var references = HotfixTestMetadataReferences.CreateDefaultReferences(
            typeof(Actor<>), typeof(Microsoft.Extensions.DependencyInjection.IServiceCollection));
        var stable = Compile("StableGame", stableSource, references);
        var hotfix = Compile("HotfixGame", hotfixSource, [.. references, MetadataReference.CreateFromImage(stable)]);
        var context = new AssemblyLoadContext("hotfix-fixture", isCollectible: true);
        return new(context.LoadFromStream(new MemoryStream(stable)), context.LoadFromStream(new MemoryStream(hotfix)));
    }

    private static byte[] Compile(string name, string source, MetadataReference[] references)
    {
        var compilation = CSharpCompilation.Create(name + "_" + Guid.NewGuid().ToString("N"),
            [CSharpSyntaxTree.ParseText(source)], references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        Compilation candidate = name == "HotfixGame" ? HotfixFixtureCompiler.Generate(compilation) : compilation;
        using var stream = new MemoryStream();
        var emit = candidate.Emit(stream);
        if (!emit.Success)
            throw new InvalidOperationException(string.Join(Environment.NewLine, emit.Diagnostics));
        return stream.ToArray();
    }
}
