namespace Lakona.Hub;

internal interface IFailureLogStore
{
    string WriteFailureLog(string contents);
}

internal sealed class FileFailureLogStore : IFailureLogStore
{
    private const int MaxRetainedLogs = 20;
    private readonly string logDirectory;
    private readonly string prefix;

    public FileFailureLogStore(string prefix)
        : this(Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Lakona",
            "Hub",
            "logs"), prefix)
    {
    }

    internal FileFailureLogStore(string logDirectory, string prefix)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(logDirectory);
        this.prefix = prefix;
        this.logDirectory = Path.GetFullPath(logDirectory);
    }

    public string WriteFailureLog(string contents)
    {
        ArgumentNullException.ThrowIfNull(contents);
        Directory.CreateDirectory(logDirectory);
        var path = Path.Combine(
            logDirectory,
            $"{prefix}-{DateTimeOffset.UtcNow:yyyyMMdd-HHmmssfff}-{Guid.NewGuid():N}.log");
        File.WriteAllText(path, contents, new System.Text.UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        PruneOldLogs(path);
        return path;
    }

    private void PruneOldLogs(string currentPath)
    {
        foreach (var oldLog in Directory
                     .EnumerateFiles(logDirectory, $"{prefix}-*.log")
                     .Where(path => !StringComparer.Ordinal.Equals(path, currentPath))
                     .OrderByDescending(File.GetCreationTimeUtc)
                     .Skip(MaxRetainedLogs - 1))
        {
            try
            {
                File.Delete(oldLog);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                // A stale log must not hide the current failure.
            }
        }
    }
}
