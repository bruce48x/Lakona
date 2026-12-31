using Lakona.Game.Web;

namespace Lakona.ProjectSystem;

// Shared publication boundary for client additions and regenerating existing Web SDKs.
internal sealed class ClientFileTransaction(string root)
{
    internal Dictionary<string, string?> Inputs { get; } = new(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
    internal Dictionary<string, string> Changes { get; } = new(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

    private readonly Dictionary<string, ProjectTextFile> originals = new(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
    internal void CheckRecovery()
    {
        if (Directory.EnumerateDirectories(root, ".client-add-*").Any(dir => File.Exists(Path.Combine(dir, "recover.txt"))))
            throw new IOException("An interrupted update needs review. Check .client-add-*/recover.txt before continuing.");
    }

    internal string? Read(string path, long limit = 1024 * 1024)
    {
        if (Inputs.TryGetValue(path, out var value)) return value;
        CheckPath(path);
        var file = new FileInfo(path);
        if (Directory.Exists(path)) throw new IOException($"Expected file, found directory: {path}");
        if (file.Exists && file.Length > limit) throw new InvalidOperationException($"File too large: {path}");
        try
        {
            var original = new ProjectTextFile(file.Exists ? File.ReadAllBytes(path) : null);
            originals.Add(path, original);
            return Inputs[path] = original.Text;
        }
        catch (Exception ex) when (ex is InvalidDataException or System.Text.DecoderFallbackException)
        {
            throw new IOException($"Unsupported or invalid text encoding: {path}", ex);
        }
    }

    internal void CheckPath(string path)
    {
        for (var current = path; current != root; current = Path.GetDirectoryName(current)
            ?? throw new InvalidOperationException("Path outside project."))
        {
            if (new FileInfo(current).LinkTarget != null || new DirectoryInfo(current).LinkTarget != null)
                throw new InvalidOperationException($"Linked path: {current}");
        }
    }

    internal void Validate()
    {
        foreach (var (path, original) in originals)
        {
            CheckPath(path);
            if (original.Bytes == null ? File.Exists(path) || Directory.Exists(path) : !FileChange.Matches(path, original.Bytes))
                throw new IOException($"Project changed after preview. Review again: {path}");
        }
    }

    internal byte[] Encode(string path, string text) => originals[path].Encode(path, text);

    internal void Publish(string stage, CancellationToken token, string? clientPath = null)
    {
        using var gate = new FileStream(Path.Combine(root, ".client-add.lock"), FileMode.CreateNew, FileAccess.Write,
            FileShare.None, 1, FileOptions.DeleteOnClose);
        CheckRecovery();
        Validate();
        var written = new Stack<(string Path, string? Backup)>();
        var journal = Path.Combine(stage, "recover.txt");
        try
        {
            foreach (var (path, content) in Changes)
            {
                token.ThrowIfCancellationRequested();
                var file = Path.Combine(stage, $"change-{written.Count}");
                File.WriteAllBytes(file, Encode(path, content));
                var backup = Inputs[path] == null ? null : file + ".bak";
                File.AppendAllText(journal, $"{backup ?? "new"} -> {path}\n");
                if (backup != null) File.Replace(file, path, backup);
                else File.Move(file, path);
                written.Push((path, backup));
            }
            token.ThrowIfCancellationRequested();
            if (clientPath != null) Directory.Move(Path.Combine(stage, "Client"), clientPath);
        }
        catch (Exception failure)
        {
            try
            {
                while (written.TryPop(out var item))
                {
                    if (File.ReadAllText(item.Path) != Changes[item.Path])
                        throw new IOException($"Concurrent change at {item.Path}");
                    if (item.Backup == null) File.Delete(item.Path);
                    else File.Move(item.Backup, item.Path, overwrite: true);
                }
                File.Delete(journal);
            }
            catch (Exception rollback)
            {
                throw new IOException($"Review recovery files in {stage}", new AggregateException(failure, rollback));
            }
            throw;
        }
        File.Delete(journal);
    }
}
