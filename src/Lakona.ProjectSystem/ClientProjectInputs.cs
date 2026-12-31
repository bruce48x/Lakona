using System.Security.Cryptography;
using System.Xml.Linq;

namespace Lakona.ProjectSystem;

// Inspection deliberately accepts renamed and partial layouts. A write plan
// additionally needs an unambiguous host/contract pair and stable inputs.
internal static class ClientProjectInputs
{
    private static readonly StringComparer Paths = OperatingSystem.IsWindows()
        ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    internal static LakonaProjectInspection Bind(LakonaProjectInspection project, ClientFileTransaction files)
    {
        var root = project.RootPath;
        var hosts = Candidates("App", "Server.App.csproj");
        var contracts = Candidates("Shared.csproj");
        if (hosts.Length != 1 || !Paths.Equals(hosts[0], project.ServerPath) || contracts.Length == 0)
            throw new InvalidOperationException("Select a project with one Server.App and an identifiable Shared project.");

        var app = Path.Combine(hosts[0], "App", "Server.App.csproj");
        var xml = XDocument.Parse(files.Read(app)!);
        var references = xml.Descendants().Where(n => n.Name.LocalName == "ProjectReference")
            .Select(n => ((string?)n.Attribute("Include"))?.Replace('\\', '/'))
            .Where(p => p != null && Paths.Equals(Path.GetFileName(p), "Shared.csproj"))
            .Select(p => Path.GetFullPath(p!, Path.GetDirectoryName(app)!)).Distinct(Paths).ToArray();
        var shared = references.Length == 0 && contracts.Length == 1 ? contracts[0]
            : references.Length == 1 ? contracts.SingleOrDefault(p => Paths.Equals(Path.Combine(p, "Shared.csproj"), references[0]))
            : null;
        if (shared == null)
            throw new InvalidOperationException($"Review Shared project references in {app}. Cannot select a unique contract directory.");
        files.Read(Path.Combine(shared, "Shared.csproj"));
        files.Recheck(() =>
        {
            if (!Candidates("Shared.csproj").SequenceEqual(contracts, Paths) ||
                !Candidates("App", "Server.App.csproj").SequenceEqual(hosts, Paths))
                throw new IOException("Project directories changed after preview. Review Server and Shared again.");
        });
        return project with { SharedPath = shared };

        string[] Candidates(params string[] marker) => Directory.EnumerateDirectories(root)
            .Where(path => !Path.GetFileName(path).StartsWith('.') && File.Exists(Path.Combine([path, .. marker])))
            .Order(Paths).ToArray();
    }

    internal static void RequireNoAssemblyDefinitions(ClientFileTransaction files, string shared)
    {
        if (Any()) throw new InvalidOperationException("Review the existing Shared assembly definition before adding Unity.");
        files.Recheck(() =>
        {
            if (Any()) throw new IOException($"Assembly definitions changed after preview: {shared}");
        });
        bool Any() => Directory.EnumerateFiles(shared, "*.asmdef").Any();
    }

    // The supported contract is the ordinary SDK source tree. Imported targets
    // and linked files outside Shared are inputs of the user's build.
    internal static void TrackWebSources(ClientFileTransaction files, string shared)
    {
        var snapshot = Snapshot(shared).OrderBy(p => p.Path, Paths).ToArray();
        files.Recheck(() =>
        {
            if (!Snapshot(shared).OrderBy(p => p.Path, Paths).SequenceEqual(snapshot))
                throw new IOException($"Shared inputs changed during Web generation. Generate again: {shared}");
        });

        IEnumerable<(string Path, string Hash)> Snapshot(string directory)
        {
            foreach (var path in Directory.EnumerateFileSystemEntries(directory))
            {
                if (Directory.Exists(path))
                {
                    if (Path.GetFileName(path) is "bin" or "obj" or "_artifacts" or ".git") continue;
                    files.CheckPath(path);
                    foreach (var item in Snapshot(path)) yield return item;
                }
                else if (Path.GetExtension(path).ToLowerInvariant() is ".cs" or ".csproj" or ".targets" or ".props")
                {
                    files.CheckPath(path);
                    using var stream = File.OpenRead(path);
                    yield return (path, Convert.ToHexString(SHA256.HashData(stream)));
                }
            }
        }
    }
}
