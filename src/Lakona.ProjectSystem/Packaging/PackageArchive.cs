namespace Lakona.ProjectSystem.Packaging;

internal static class PackageArchive
{
    public static async Task<string> PublishAsync(string target, Func<string, CancellationToken, Task> create,
        CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var temporary = Path.Combine(Path.GetDirectoryName(target)!, $".{Path.GetFileName(target)}.{Guid.NewGuid():N}.tmp");
        try
        {
            await create(temporary, token).ConfigureAwait(false);
            // Moving is the commit point. Never report cancellation after the archive is visible.
            token.ThrowIfCancellationRequested();
            try { File.Move(temporary, target); }
            catch (IOException error) when (File.Exists(target) || Directory.Exists(target))
            {
                throw new InvalidOperationException($"Package already exists: '{target}'.", error);
            }
            return target;
        }
        finally
        {
            if (File.Exists(temporary)) File.Delete(temporary);
        }
    }
}
