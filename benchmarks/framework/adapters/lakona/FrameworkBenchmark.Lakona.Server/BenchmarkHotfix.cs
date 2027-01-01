using System.Security.Cryptography;
using System.Text.Json;
using Lakona.Game.Server.HotfixAdmin;

namespace FrameworkBenchmark.Lakona.Server;

// Publish into the actual host output, including builds with --artifacts-path.
internal static class BenchmarkHotfix
{
    internal static async Task PrepareAsync(string assembly, string dependencies, string framework, string buildTag)
    {
        var store = new HotfixVersionStore(Path.Combine(AppContext.BaseDirectory, "hotfix"));
        var version = $"benchmark-{Guid.NewGuid():N}";
        var directory = store.VersionDirectory(version);
        Directory.CreateDirectory(directory);
        var manifest = new HotfixPackageManifest(version, DateTimeOffset.UtcNow,
            Path.GetFileName(assembly), framework, buildTag, "framework-benchmark");
        var metadata = Path.Combine(directory, "hotfix.json");
        await File.WriteAllTextAsync(metadata, JsonSerializer.Serialize(manifest, HotfixAdminJson.Options));
        File.Copy(assembly, Path.Combine(directory, manifest.Assembly));
        File.Copy(dependencies, Path.Combine(directory, Path.GetFileName(dependencies)));
        var checksums = new List<string>();
        foreach (var path in Directory.GetFiles(directory).Order(StringComparer.Ordinal))
        {
            await using var file = File.OpenRead(path);
            var hash = await SHA256.HashDataAsync(file);
            checksums.Add($"{Convert.ToHexStringLower(hash)}  {Path.GetFileName(path)}");
        }
        await File.WriteAllLinesAsync(Path.Combine(directory, "checksums.sha256"), checksums);
        await File.WriteAllTextAsync(Path.Combine(directory, "READY"), version);
        await store.ValidateChecksumsAsync(version);
        await store.WritePointerAsync("current.txt", version);
    }
}
