using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Xml.Linq;

namespace Lakona.ProjectSystem.Packaging;

internal static class BuildTagReader
{
    public static string Read(string projectPath, string? expected = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(projectPath);
        var fullProjectPath = Path.GetFullPath(projectPath);
        var projectDirectory = Path.GetDirectoryName(fullProjectPath)!;
        var propsPath = Path.GetFullPath(
            Path.Combine(projectDirectory, "..", "BuildTag.props"));
        var value = File.Exists(propsPath) ? Property(XDocument.Load(propsPath), propsPath).Value : null;
        if (!string.IsNullOrWhiteSpace(value))
        {
            if (!IsValid(value))
            {
                throw new InvalidOperationException(
                    $"LakonaBuildTag in '{propsPath}' must contain 1 to 64 ASCII letters and digits.");
            }

            if (expected != null && expected != value)
                throw new InvalidOperationException($"BuildTag changed from '{expected}' to '{value}' in {propsPath}. Review the project again.");
            return value;
        }

        throw new InvalidOperationException(
            $"Could not resolve LakonaBuildTag for project '{fullProjectPath}'. " +
            $"Define the shared BuildTag.props at '{propsPath}'.");
    }

    internal static XElement Property(XDocument document, string path)
    {
        var definitions = document.Descendants().Where(e =>
            e.Name.LocalName.Equals("LakonaBuildTag", StringComparison.OrdinalIgnoreCase)).ToArray();
        if (definitions.Length != 1 || definitions[0].HasElements ||
            definitions[0].Parent?.Name.LocalName != "PropertyGroup" ||
            definitions[0].Parent?.Parent != document.Root ||
            definitions[0].AncestorsAndSelf().Any(e => e.Attributes().Any(a =>
                a.Name.LocalName.Equals("Condition", StringComparison.OrdinalIgnoreCase))) ||
            document.Descendants().Any(e => e.Name.LocalName is "Import" or "Choose"))
            throw new InvalidOperationException($"Expected one unconditional LakonaBuildTag in '{path}'.");
        return definitions[0];
    }

    // Inspect the published PE without loading project code into the CLI or Hub.
    internal static void VerifyAssembly(string path, string expected)
    {
        try
        {
            using var stream = File.OpenRead(path);
            using var pe = new PEReader(stream);
            var metadata = pe.GetMetadataReader();
            var assembly = metadata.GetAssemblyDefinition();
            var tags = new List<string?>();
            foreach (var handle in assembly.GetCustomAttributes())
            {
                var attribute = metadata.GetCustomAttribute(handle);
                if (attribute.Constructor.Kind != HandleKind.MemberReference) continue;
                var constructor = metadata.GetMemberReference((MemberReferenceHandle)attribute.Constructor);
                if (constructor.Parent.Kind != HandleKind.TypeReference) continue;
                var type = metadata.GetTypeReference((TypeReferenceHandle)constructor.Parent);
                if (!metadata.StringComparer.Equals(type.Name, "AssemblyMetadataAttribute") ||
                    !metadata.StringComparer.Equals(type.Namespace, "System.Reflection")) continue;
                var data = metadata.GetBlobReader(attribute.Value);
                if (data.ReadUInt16() == 1 && data.ReadSerializedString() == "LakonaBuildTag")
                    tags.Add(data.ReadSerializedString());
            }
            if (tags.Count != 1 || tags[0] != expected)
                throw new InvalidOperationException(
                    $"Expected LakonaBuildTag '{expected}' on '{path}', found [{string.Join(", ", tags)}]. " +
                    "Rebuild App and Hotfix with matching assembly metadata.");
        }
        catch (BadImageFormatException ex)
        {
            throw new InvalidDataException($"Cannot read LakonaBuildTag from '{path}'.", ex);
        }
    }

    internal static bool IsValid(string? value) =>
        value is { Length: >= 1 and <= 64 } && value.All(IsAsciiLetterOrDigit);

    private static bool IsAsciiLetterOrDigit(char value) =>
        value is >= 'A' and <= 'Z'
            or >= 'a' and <= 'z'
            or >= '0' and <= '9';
}
