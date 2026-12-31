namespace Lakona.RepositoryGuards.Tests;

internal static class RepositoryRoot
{
    public static string Find()
    {
        foreach (var startDirectory in new[] { Environment.CurrentDirectory, AppContext.BaseDirectory })
        {
            var directory = startDirectory;
            while (!string.IsNullOrEmpty(directory))
            {
                if (File.Exists(Path.Combine(directory, "Lakona.slnx")) && Directory.Exists(Path.Combine(directory, "src")))
                    return directory;

                directory = Directory.GetParent(directory)?.FullName ?? string.Empty;
            }
        }

        throw new InvalidOperationException("Could not locate repository root.");
    }
}
