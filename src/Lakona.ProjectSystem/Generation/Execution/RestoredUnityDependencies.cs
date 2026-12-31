namespace Lakona.ProjectSystem.Generation.Execution;

internal sealed class RestoredUnityDependencies(
    string rootPath,
    string? cleanupRoot = null) : IDisposable
{
    public string RootPath { get; } = rootPath;
    private string CleanupRoot { get; } = cleanupRoot ?? rootPath;

    public string? CleanupNotice { get; private set; }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(CleanupRoot)) Directory.Delete(CleanupRoot, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            CleanupNotice = $"Clean up temporary Unity restore files at {CleanupRoot}. {ex.Message}";
        }
    }
}
