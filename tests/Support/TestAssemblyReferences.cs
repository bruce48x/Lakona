using Microsoft.CodeAnalysis;

namespace Lakona.Testing.Compilation;

internal static class TestAssemblyReferences
{
    // The test host's platform files are fixed for its lifetime. Fixture DLLs can be
    // rebuilt at the same path between reloads and must be read on every request.
    private static readonly Dictionary<string, Lazy<PortableExecutableReference>> Platform =
        ((string?)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES") ?? "")
        .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
        .Distinct(StringComparer.Ordinal)
        .ToDictionary(path => path, path => new Lazy<PortableExecutableReference>(
            () => MetadataReference.CreateFromFile(path)), StringComparer.Ordinal);

    public static PortableExecutableReference FromFile(string path) =>
        Platform.TryGetValue(path, out var reference) ? reference.Value : MetadataReference.CreateFromFile(path);
}
