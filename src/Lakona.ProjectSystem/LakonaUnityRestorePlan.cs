using Lakona.Game.Web;

namespace Lakona.ProjectSystem;

// A temporary package cache is replaceable. The tracked manifest is not.
public sealed class LakonaUnityRestorePlan
{
    private readonly string client;
    private readonly string manifest;
    private readonly ClientFileTransaction files;
    private readonly string snapshot;

    public LakonaUnityRestorePlan(string clientPath)
    {
        client = Path.TrimEndingDirectorySeparator(Path.GetFullPath(clientPath));
        manifest = Path.Combine(client, "Assets", "packages.config");
        files = new ClientFileTransaction(client);
        files.CheckRecovery();
        snapshot = files.Read(manifest) ?? throw new FileNotFoundException("Missing Unity package manifest.", manifest);
    }

    public bool IsCurrent(string expected) => snapshot.ReplaceLineEndings("\n") == expected.ReplaceLineEndings("\n");

    public string? Publish(LakonaUnityPackages packages, string temporaryProject, bool check)
    {
        packages.Verify(Path.Combine(temporaryProject, "Assets", "Packages"));
        return Install(packages.Manifest, temporaryProject, check);
    }

    internal string? Install(string expected, string temporaryProject, bool check)
    {
        var restored = Path.Combine(temporaryProject, "Assets", "Packages");
        var cache = Path.Combine(client, "Assets", "Packages");
        var previous = Path.Combine(temporaryProject, "previous");
        files.CheckPath(cache);
        if (!IsCurrent(expected))
        {
            if (check) throw new IOException($"Stale Unity manifest: {manifest}");
            files.Changes[manifest] = expected;
        }
        var stage = Directory.CreateDirectory(FilePublication.NewStage(client)).FullName;
        string? warning;
        string? cleanup = null;
        try
        {
            warning = files.Publish(stage, CancellationToken.None, cache, () =>
            {
                var replacing = Directory.Exists(cache);
                if (replacing) Directory.Move(cache, previous);
                var installed = false;
                try
                {
                    StagedDirectory.Move(restored, cache);
                    installed = true;
                    if (files.Changes.Count == 0) files.Validate();
                    else if (!FileChange.Matches(manifest, files.Encode(manifest, expected)))
                        throw new IOException($"Concurrent save detected at {manifest}.");
                }
                catch
                {
                    if (installed) Directory.Move(cache, restored);
                    if (replacing) Directory.Move(previous, cache);
                    throw;
                }
            });
        }
        finally { cleanup = FilePublication.Cleanup(stage); }
        return warning ?? cleanup;
    }
}
