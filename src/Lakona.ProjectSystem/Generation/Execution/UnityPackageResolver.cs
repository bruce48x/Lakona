using System.Diagnostics;
using System.Text.Json;
using System.Xml.Linq;
using Lakona.ProjectSystem.Generation.Domain;
using Lakona.ProjectSystem.Generation.Planning;

namespace Lakona.ProjectSystem.Generation.Execution;

internal static class UnityPackageResolver
{
    public static Task<IReadOnlyList<UnityPackage>> ResolveAsync(
        LakonaProjectSpec spec, CancellationToken cancellationToken) =>
        ResolveAsync(DependencyPlanner.Create(ProjectTarget.UnityClient, spec).PackageReferences,
            [PackageCatalog.UnityFeed(spec.ClientEngine)], spec.DotNetExecutablePath ?? "dotnet", cancellationToken);

    internal static async Task<IReadOnlyList<UnityPackage>> ResolveAsync(
        IReadOnlyList<PackageReferenceSpec> roots, IReadOnlyList<string> sources,
        string dotnet, CancellationToken cancellationToken, string? candidateSource = null)
    {
        var directory = Directory.CreateTempSubdirectory("Lakona.UnityPackages.");
        try
        {
            var project = new XElement("Project", new XAttribute("Sdk", "Microsoft.NET.Sdk"),
                new XElement("PropertyGroup",
                    new XElement("TargetFramework", "netstandard2.1"),
                    new XElement("NuGetAudit", false),
                    new XElement("WarningsAsErrors", "NU1603;NU1605;NU1608")),
                new XElement("ItemGroup", roots.Select(item => new XElement("PackageReference",
                    new XAttribute("Include", item.Id), new XAttribute("Version", $"[{item.Version}]")))));
            project.Save(Path.Combine(directory.FullName, "Unity.csproj"));
            var cache = candidateSource == null ? null : Path.Combine(directory.FullName, "packages");
            WriteConfig(directory.FullName, sources, candidateSource);

            await RestoreAsync(dotnet, directory.FullName, cache, cancellationToken)
                .ConfigureAwait(false);
            using var assets = JsonDocument.Parse(await File.ReadAllBytesAsync(
                Path.Combine(directory.FullName, "obj", "project.assets.json"), cancellationToken).ConfigureAwait(false));
            return ReadPackages(assets.RootElement, cache);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    private static void WriteConfig(string directory, IReadOnlyList<string> sources, string? candidateSource)
    {
        var feeds = new XElement("packageSources", new XElement("clear"));
        var config = new XElement("configuration", feeds);
        var mapping = new XElement("packageSourceMapping");
        void Add(string key, string source, params string[] patterns)
        {
            feeds.Add(new XElement("add", new XAttribute("key", key), new XAttribute("value", source)));
            mapping.Add(new XElement("packageSource", new XAttribute("key", key),
                patterns.Select(pattern => new XElement("package", new XAttribute("pattern", pattern)))));
        }

        if (candidateSource != null)
        {
            // Source mapping applies only to cache misses. Resolve into an empty cache and use
            // the normal cache as a feed for third-party dependencies, never for Lakona.*.
            Add("candidate", candidateSource, "Lakona.*", "*");
            var existing = Environment.GetEnvironmentVariable("NUGET_PACKAGES") ??
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".nuget", "packages");
            if (Directory.Exists(existing)) Add("dependencies", Path.GetFullPath(existing), "*");
            config.Add(mapping);
            config.Add(new XElement("fallbackPackageFolders", new XElement("clear")));
        }
        for (var index = 0; index < sources.Count; index++)
            Add($"unity{index}", sources[index], "*");
        config.Save(Path.Combine(directory, "NuGet.Config"));
    }

    internal static IReadOnlyList<UnityPackage> ReadPackages(JsonElement assets, string? privateCache = null)
    {
        var target = ReadUnityTarget(assets);
        var folders = privateCache == null
            ? assets.GetProperty("packageFolders").EnumerateObject().Select(entry => entry.Name).ToArray()
            : [privateCache];
        var libraries = assets.GetProperty("libraries");
        var packages = new List<UnityPackage>();
        foreach (var library in target.EnumerateObject())
        {
            if (library.Value.GetProperty("type").GetString() != "package") continue;
            var parts = library.Name.Split('/');
            var path = libraries.GetProperty(library.Name).GetProperty("path").GetString()!;
            var file = $"{parts[0]}.{parts[1]}.nupkg".ToLowerInvariant();
            var archive = folders.Select(folder => Path.GetFullPath(Path.Combine(folder, path, file))).FirstOrDefault(File.Exists)
                ?? throw new LakonaProjectCreationException($"NuGet did not retain an archive for {library.Name}.");
            packages.Add(new UnityPackage(parts[0], parts[1], File.ReadAllBytes(archive)));
        }
        if (packages.Count == 0)
            throw new LakonaProjectCreationException("NuGet did not resolve any packages for netstandard2.1.");
        return packages.OrderBy(item => item.Id, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    private static JsonElement ReadUnityTarget(JsonElement assets)
    {
        if (assets.ValueKind != JsonValueKind.Object || !assets.TryGetProperty("targets", out var targets)
            || targets.ValueKind != JsonValueKind.Object)
            throw new LakonaProjectCreationException("Expected a targets object in project.assets.json.");

        // Unity.csproj declares one framework and no runtime identifiers. NuGet versions name that target differently.
        var entries = targets.EnumerateObject().ToArray();
        if (entries.Length != 1)
            throw new LakonaProjectCreationException(
                $"Expected one Unity target in project.assets.json, found {entries.Length} [{string.Join(", ", entries.Select(entry => entry.Name))}].");
        if (entries[0].Value.ValueKind != JsonValueKind.Object)
            throw new LakonaProjectCreationException($"Invalid target '{entries[0].Name}' in project.assets.json. Expected an object.");
        return entries[0].Value;
    }

    private static async Task RestoreAsync(string dotnet, string directory, string? privateCache, CancellationToken ct)
    {
        var start = new ProcessStartInfo(dotnet)
        {
            WorkingDirectory = directory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            ArgumentList = { "restore", "Unity.csproj", "--configfile", "NuGet.Config", "--verbosity", "quiet" }
        };
        if (privateCache != null)
        {
            start.ArgumentList.Add("--packages");
            start.ArgumentList.Add(privateCache);
            start.Environment.Remove("RestoreSources");
            start.Environment.Remove("RestoreAdditionalProjectSources");
            start.Environment.Remove("RestoreFallbackFolders");
            start.Environment.Remove("RestoreAdditionalProjectFallbackFolders");
        }
        using var process = new Process { StartInfo = start };
        ct.ThrowIfCancellationRequested();
        try { process.Start(); }
        catch (System.ComponentModel.Win32Exception ex)
        {
            throw new LakonaProjectCreationException($"Cannot start the .NET SDK at '{dotnet}' to resolve Unity packages.", ex);
        }

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromMinutes(3));
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        try { await process.WaitForExitAsync(deadline.Token).ConfigureAwait(false); }
        catch (OperationCanceledException)
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync().ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            throw new LakonaProjectCreationException("Unity package resolution timed out after 3 minutes.");
        }

        var log = await output.ConfigureAwait(false) + await error.ConfigureAwait(false);
        if (process.ExitCode != 0)
            throw new LakonaProjectCreationException($"Cannot resolve Unity dependencies for netstandard2.1. {log.Trim()}");
    }
}
