namespace Lakona.RepositoryGuards.Tests;

internal class TemporaryDirectory : IDisposable
{
    private readonly DirectoryInfo directory = Directory.CreateTempSubdirectory("lakona-fixture-");
    private bool disposed;

    public string Root
    {
        get
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            return directory.FullName;
        }
    }

    protected string Resolve(string relativePath)
    {
        var path = Path.GetFullPath(relativePath, Root);
        if (Path.IsPathRooted(relativePath) || !path.StartsWith(Root + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            throw new ArgumentException("Expected a path inside the temporary directory.", nameof(relativePath));
        return path;
    }

    public void WriteFile(string relativePath, string content)
    {
        var path = Resolve(relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content.Replace("\r\n", "\n"));
    }

    public void Dispose()
    {
        if (disposed)
            return;
        disposed = true;

        directory.Refresh();
        if (!directory.Exists)
            return;
        if (directory.Attributes.HasFlag(FileAttributes.ReparsePoint))
            throw new IOException("The temporary directory was replaced by a link.");

        if (OperatingSystem.IsWindows())
        {
            // Git marks loose objects read-only. Never traverse a link to change its target's attributes.
            var options = new EnumerationOptions
            {
                RecurseSubdirectories = true,
                AttributesToSkip = FileAttributes.ReparsePoint,
                IgnoreInaccessible = false
            };
            foreach (var file in directory.EnumerateFiles("*", options))
                if (file.IsReadOnly)
                    file.IsReadOnly = false;
        }
        directory.Delete(recursive: true);
    }
}
