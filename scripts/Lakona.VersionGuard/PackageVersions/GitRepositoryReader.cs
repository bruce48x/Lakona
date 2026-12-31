using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Xml.Linq;

namespace Lakona.VersionGuard.PackageVersions;

// Only query operations are exposed. Git's own optional index updates are disabled.
internal sealed class GitRepositoryReader(string root, IReadOnlyDictionary<string, string?>? environment = null)
{
    private static readonly UTF8Encoding Utf8 = new(false, true);
    public string Root { get; } = Path.GetFullPath(root);

    public bool IsDirty => Run("status", "--porcelain", "--untracked-files=all").Length != 0;

    public bool IsShallow => Run("rev-parse", "--is-shallow-repository").Trim() != "false";

    public string ResolveCommit(string revision) =>
        Run("rev-parse", "--verify", "--end-of-options", revision + "^{commit}").Trim();

    public string[] History(string commit, string projectPath) =>
        Run("log", "--format=%H", commit, "--", projectPath)
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    public string? FirstParent(string commit) =>
        Run("rev-list", "--parents", "-n", "1", commit)
            .Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ElementAtOrDefault(1);

    public string[] TrackedFiles(string glob) => Paths(Run("ls-files", "-z", "--", glob));

    public RepositorySnapshot ReadCommit(string commit)
    {
        var files = new Dictionary<string, GitFile>(StringComparer.Ordinal);
        foreach (var record in Paths(Run("ls-tree", "-r", "-z", "--full-tree", commit)))
        {
            // Only the first tab separates metadata from the literal path.
            var separator = record.IndexOf('\t');
            if (separator < 0 || record[..separator].Split(' ') is not [var mode, _, var id])
                throw new InvalidDataException("Malformed Git tree record.");
            files.Add(record[(separator + 1)..], new GitFile(mode, id));
        }
        return Snapshot(commit, files);
    }

    public RepositorySnapshot Index(RepositorySnapshot baseline)
    {
        var files = new Dictionary<string, GitFile>(
            baseline.Files ?? throw new InvalidOperationException("Expected a committed baseline."), StringComparer.Ordinal);

        // Git alone can distinguish intent-to-add from a staged empty blob. Pin the diff
        // to the same commit used to populate files, even if HEAD moves during the check.
        var output = Run("diff", "--cached", "--raw", "-z", "--no-abbrev", "--no-renames",
            "--no-ext-diff", "--ita-invisible-in-index", "--ignore-submodules=none", baseline.Name, "--");
        var records = Paths(output);
        if (records.Length % 2 != 0 || output.Length != 0 && output[^1] != '\0')
            throw new InvalidDataException("Incomplete staged Git diff.");

        for (var i = 0; i < records.Length; i += 2)
        {
            var path = records[i + 1];
            // With rename detection disabled, each raw record has one NUL-delimited path.
            if (records[i].Split(' ') is not [_, var mode, _, var id, var status])
                throw new InvalidDataException($"Malformed staged Git diff for {path}.");
            switch (status)
            {
                case "D":
                    files.Remove(path);
                    break;
                case "A" or "M" or "T":
                    files[path] = new GitFile(mode, id);
                    break;
                default:
                    throw new InvalidDataException($"Unresolved or invalid Git entry for {path} ({status}).");
            }
        }
        return Snapshot("INDEX", files);
    }

    public RepositorySnapshot WorkingTree()
    {
        var files = Paths(Run("ls-files", "--cached", "--others", "--exclude-standard", "-z", "--", "src"))
            .Where(RepositorySnapshot.IsProject)
            .Distinct(StringComparer.Ordinal)
            .Where(path => File.Exists(Path.Combine(Root, path)))
            .ToDictionary(path => path, path => XDocument.Load(Path.Combine(Root, path)), StringComparer.Ordinal);
        return RepositorySnapshot.WorkingTree(Root, files);
    }

    public IEnumerable<string> WorkingTreeChanges(string baseline) =>
        Paths(Run("diff", "--no-ext-diff", "--no-renames", "--name-only", "-z", baseline, "--"))
            .Concat(Paths(Run("ls-files", "--others", "--exclude-standard", "-z")));

    private RepositorySnapshot Snapshot(string name, Dictionary<string, GitFile> files)
    {
        foreach (var (path, file) in files)
        {
            if (RepositorySnapshot.IsProject(path) && file.Mode is not ("100644" or "100755"))
                throw new InvalidDataException($"Expected a regular project file at {path}.");
        }

        return new RepositorySnapshot(Root, name, files, () => ReadProjects(files));
    }

    private Dictionary<string, XDocument> ReadProjects(Dictionary<string, GitFile> files)
    {
        var projects = files.Where(pair => RepositorySnapshot.IsProject(pair.Key)).ToArray();
        var result = new Dictionary<string, XDocument>(StringComparer.Ordinal);
        if (projects.Length == 0)
            return result;

        // Read the exact object IDs captured above, even if the index changes while we run.
        var request = string.Concat(projects.Select(project => project.Value.Id + "\n"));
        var data = Read(request, ["cat-file", "--batch"]);
        var offset = 0;
        foreach (var (path, file) in projects)
        {
            var end = Array.IndexOf(data, (byte)'\n', offset);
            if (end < 0)
                throw new InvalidDataException($"Missing object header for {path}.");
            var parts = Encoding.ASCII.GetString(data, offset, end - offset).Split(' ');
            offset = end + 1;
            if (parts.Length != 3 || parts[0] != file.Id || parts[1] != "blob" ||
                !int.TryParse(parts[2], NumberStyles.None, CultureInfo.InvariantCulture, out var size) ||
                size >= data.Length - offset || data[offset + size] != '\n')
                throw new InvalidDataException($"Incomplete or unexpected object for {path}.");

            using var stream = new MemoryStream(data, offset, size, writable: false);
            result.Add(path, XDocument.Load(stream));
            offset += size + 1;
        }
        if (offset != data.Length)
            throw new InvalidDataException("Unexpected data after project objects.");
        return result;
    }

    private static string[] Paths(string output) => output.Split('\0', StringSplitOptions.RemoveEmptyEntries);

    private string Run(params string[] arguments) => Utf8.GetString(Read(null, arguments));

    private byte[] Read(string? input, string[] arguments)
    {
        var info = new ProcessStartInfo("git")
        {
            WorkingDirectory = Root,
            RedirectStandardInput = input is not null,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        if (environment is not null)
        {
            info.Environment.Clear();
            foreach (var pair in environment)
                info.Environment.Add(pair);
        }

        info.ArgumentList.Add("--no-optional-locks");
        foreach (var argument in arguments)
            info.ArgumentList.Add(argument);

        using var process = Process.Start(info) ?? throw new InvalidOperationException("Failed to start git.");
        using var output = new MemoryStream();
        var copy = process.StandardOutput.BaseStream.CopyToAsync(output);
        var error = process.StandardError.ReadToEndAsync();
        if (input is not null)
        {
            using var writer = process.StandardInput;
            writer.BaseStream.Write(Encoding.ASCII.GetBytes(input));
        }
        process.WaitForExit();
        copy.GetAwaiter().GetResult();
        var stderr = error.GetAwaiter().GetResult();
        if (process.ExitCode != 0)
            throw new InvalidOperationException($"git {arguments[0]} failed ({process.ExitCode}): {stderr}");
        return output.ToArray();
    }
}
