using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Xml.Linq;

namespace Lakona.VersionGuard.PackageVersions;

internal sealed record GitEdit(string Commit, string Path, GitFile? Before, GitFile? After);

// Only query operations are exposed. Git's own optional index updates are disabled.
internal sealed class GitRepositoryReader(string root, IReadOnlyDictionary<string, string?>? environment = null)
{
    private static readonly UTF8Encoding Utf8 = new(false, true);
    public string Root { get; } = Path.GetFullPath(root);

    public bool IsDirty => Run("status", "--porcelain", "--untracked-files=all").Length != 0;

    public bool IsShallow => Run("rev-parse", "--is-shallow-repository").Trim() != "false";

    public string ResolveCommit(string revision) =>
        Run("rev-parse", "--verify", "--end-of-options", revision + "^{commit}").Trim();

    public IEnumerable<GitEdit> ProjectEdits(string head, IEnumerable<string> paths)
    {
        var records = Run(["log", "--first-parent", "--diff-merges=first-parent", "--root",
            "--no-renames", "--no-abbrev", "--raw", "--format=%H", "-z", head, "--",
            .. paths.Select(path => ":(literal)" + path)]);
        return ParseEdits(records, head.Length);
    }

    // Send the exact commit pairs to one Git process. A raw diff has one
    // NUL-delimited path per edit, even when a path resembles a commit ID.
    public Dictionary<string, HashSet<string>> ChangesSince(
        string head, IEnumerable<string> bases, bool worktree)
    {
        var changes = bases.Distinct(StringComparer.Ordinal)
            .ToDictionary(commit => commit, _ => new HashSet<string>(StringComparer.Ordinal), StringComparer.Ordinal);
        var input = string.Concat(changes.Keys.Select(commit => $"{commit} {head}\n"));
        var output = Read(input, ["diff-tree", "--stdin", "--always", "-r", "-z",
            "--no-renames", "--no-abbrev", "--raw", "--ignore-submodules=none"]);
        var missing = changes.Keys.ToHashSet(StringComparer.Ordinal);
        var tracked = worktree ? TrackedChanges(head).ToHashSet(StringComparer.Ordinal) : [];
        var overlaps = new Dictionary<string, List<GitEdit>>(StringComparer.Ordinal);
        foreach (var edit in ParseEdits(Utf8.GetString(output), head.Length, missing))
        {
            changes[edit.Commit].Add(edit.Path);
            if (!tracked.Contains(edit.Path)) continue;
            if (!overlaps.TryGetValue(edit.Commit, out var edits))
                overlaps.Add(edit.Commit, edits = []);
            edits.Add(edit);
        }
        if (missing.Count != 0) throw new InvalidDataException("Incomplete Git comparison.");
        if (!worktree) return changes;

        // The local file may undo a committed change. Ask Git once per
        // distinct historical file state, including its mode or absence.
        var untracked = UntrackedFiles();
        var differs = new Dictionary<(string Path, GitFile? File), bool>();
        foreach (var (commit, paths) in changes)
        {
            paths.UnionWith(tracked);
            if (overlaps.TryGetValue(commit, out var edits))
            {
                HashSet<string>? direct = null;
                foreach (var edit in edits)
                {
                    var key = (edit.Path, edit.After);
                    if (!differs.TryGetValue(key, out var changed))
                    {
                        direct ??= TrackedChanges(commit).ToHashSet(StringComparer.Ordinal);
                        differs[key] = changed = direct.Contains(edit.Path);
                    }
                    if (!changed) paths.Remove(edit.Path);
                }
            }
            paths.UnionWith(untracked);
        }
        return changes;
    }

    private static IEnumerable<GitEdit> ParseEdits(string output, int idLength, HashSet<string>? missing = null)
    {
        if (output.Length != 0 && output[^1] != '\0') throw new InvalidDataException("Truncated Git diff.");
        var records = Paths(output);
        string? commit = null;
        for (var i = 0; i < records.Length; i++)
        {
            var record = records[i].TrimStart('\n');
            if (!record.StartsWith(':'))
            {
                if (record.Length != idLength || !record.All(char.IsAsciiHexDigit) ||
                    missing is not null && !missing.Remove(record))
                    throw new InvalidDataException("Malformed project history commit.");
                commit = record;
                continue;
            }

            if (commit is null || ++i >= records.Length ||
                record.Split(' ') is not [var oldMode, var newMode, var oldId, var newId, var status] ||
                status is not ("A" or "D" or "M" or "T"))
                throw new InvalidDataException("Malformed project history record.");
            yield return new GitEdit(commit, records[i],
                status == "A" ? null : new GitFile(oldMode[1..], oldId),
                status == "D" ? null : new GitFile(newMode, newId));
        }
    }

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
        TrackedChanges(baseline).Concat(UntrackedFiles());

    private string[] TrackedChanges(string baseline) =>
        Paths(Run("diff", "--no-ext-diff", "--no-renames", "--name-only", "-z", baseline, "--"));

    private string[] UntrackedFiles() => Paths(Run("ls-files", "--others", "--exclude-standard", "-z"));

    private RepositorySnapshot Snapshot(string name, Dictionary<string, GitFile> files)
    {
        foreach (var (path, file) in files)
        {
            if (RepositorySnapshot.IsProject(path) && file.Mode is not ("100644" or "100755"))
                throw new InvalidDataException($"Expected a regular project file at {path}.");
        }

        return new RepositorySnapshot(Root, name, files, () => ReadProjects(files));
    }

    internal Dictionary<string, XDocument> ReadProjects(Dictionary<string, GitFile> files)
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
