namespace Lakona.ProjectSystem;

internal static class StagedDirectory
{
    private static readonly TimeSpan RetryDelay = TimeSpan.FromMilliseconds(200);

    public static async Task MoveAsync(string source, string destination, CancellationToken token)
    {
        for (var attempt = 0; ; attempt++)
        {
            token.ThrowIfCancellationRequested();
            if (TryMove(source, destination, attempt)) return;
            await Task.Delay(RetryDelay, token).ConfigureAwait(false);
        }
    }

    // Synchronous file transactions cannot yield in the middle of the directory handoff.
    public static void Move(string source, string destination)
    {
        for (var attempt = 0; !TryMove(source, destination, attempt); attempt++)
            Thread.Sleep(RetryDelay);
    }

    private static bool TryMove(string source, string destination, int attempt)
    {
        try
        {
            Directory.Move(source, destination);
            return true;
        }
        catch (IOException error) when (OperatingSystem.IsWindows() && attempt < 10 &&
            (error.HResult & 0xffff) is 5 or 32 or 33 && Directory.Exists(source) && !Path.Exists(destination))
        {
            // A recently opened child can temporarily deny the rename. Never overwrite a competing publication.
            return false;
        }
    }
}
