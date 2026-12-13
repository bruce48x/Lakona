using System.Runtime.Loader;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace Lakona.Testing.Compilation;

// Standalone compiler fixtures need a stable App even when testing a Hotfix with no RPCs.
internal static class HotfixTestApplication
{
    private static readonly Lazy<MetadataReference> Reference = new(Create);

    internal static CSharpCompilation WithTestApplication(this CSharpCompilation compilation) =>
        compilation.AddReferences(Reference.Value);

    private static MetadataReference Create()
    {
        const string source = """
            using Lakona.Game.Server.Hotfix.Abstractions;
            [assembly: HotfixApplication(typeof(Fixture.Marker))]
            namespace Fixture { public static class Marker { } }
            """;
        var references = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .Distinct().Select(TestAssemblyReferences.FromFile);
        var app = CSharpCompilation.Create("Fixture.ServerApp", [CSharpSyntaxTree.ParseText(source)], references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        using var stream = new MemoryStream();
        var emit = app.Emit(stream);
        if (!emit.Success) throw new InvalidOperationException(string.Join(Environment.NewLine, emit.Diagnostics));
        stream.Position = 0;
        AssemblyLoadContext.Default.LoadFromStream(stream);
        return MetadataReference.CreateFromImage(stream.ToArray());
    }
}
