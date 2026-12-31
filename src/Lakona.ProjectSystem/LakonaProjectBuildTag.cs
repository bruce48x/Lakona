using Lakona.Game.Web;
using System.Xml.Linq;
using Lakona.ProjectSystem.Packaging;

namespace Lakona.ProjectSystem;

public static class LakonaProjectBuildTag
{
    public static bool IsValid(string? value) => BuildTagReader.IsValid(value);

    public static void Save(string projectRoot, string value)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(projectRoot);
        SaveInServerDirectory(Path.Combine(Path.GetFullPath(projectRoot), "Server"), value);
    }

    public static bool IsCurrent(string serverDirectory, string expected)
    {
        try
        {
            var document = XDocument.Load(Path.Combine(serverDirectory, "BuildTag.props"));
            return BuildTagReader.Property(document, serverDirectory).Value == expected;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Xml.XmlException or InvalidOperationException)
        {
            return false;
        }
    }

    public static void SaveInServerDirectory(string serverDirectory, string value) =>
        SaveInServerDirectory(serverDirectory, value, expected: null);

    public static void SaveInServerDirectory(string serverDirectory, string value, string? expected)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(serverDirectory);
        if (!IsValid(value))
            throw new ArgumentException("BuildTag must contain 1 to 64 ASCII letters and digits.", nameof(value));

        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(serverDirectory));
        var path = Path.Combine(root, "BuildTag.props");
        var files = new ClientFileTransaction(root);
        var text = files.Read(path) ?? throw new FileNotFoundException("Missing BuildTag.props.", path);
        var document = XDocument.Parse(text, LoadOptions.PreserveWhitespace);
        var property = BuildTagReader.Property(document, path);
        if (expected != null && property.Value != expected)
            throw new InvalidOperationException($"BuildTag changed in '{path}'. Reopen the project before editing.");
        property.Value = value;
        var declaration = document.Declaration == null ? "" : text[..(text.IndexOf("?>", StringComparison.Ordinal) + 2)];
        files.Changes[path] = declaration + document.ToString(SaveOptions.DisableFormatting);
        var stage = Directory.CreateDirectory(FilePublication.NewStage(root)).FullName;
        try { files.Publish(stage, CancellationToken.None); }
        finally { FilePublication.Cleanup(stage); }
    }
}
