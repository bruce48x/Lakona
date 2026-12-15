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
        string dotnet, CancellationToken cancellationToken)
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
            new XElement("configuration", new XElement("packageSources", new XElement("clear"),
                sources.Select((source, index) => new XElement("add",
                    new XAttribute("key", $"unity{index}"), new XAttribute("value", source)))))
                .Save(Path.Combine(directory.FullName, "NuGet.Config"));

            await RestoreAsync(dotnet, directory.FullName, cancellationToken)
                .ConfigureAwait(false);
            using var assets = JsonDocument.Parse(await File.ReadAllBytesAsync(
                Path.Combine(directory.FullName, "obj", "project.assets.json"), cancellationToken).ConfigureAwait(false));
            return ReadPackages(assets.RootElement);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    internal static IReadOnlyList<UnityPackage> ReadPackages(JsonElement assets)
    {
        var target = ReadUnityTarget(assets);
        var folders = assets.GetProperty("packageFolders").EnumerateObject().Select(entry => entry.Name).ToArray();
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
            packages.Add(new UnityPackage(parts[0], parts[1], archive));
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

    private static async Task RestoreAsync(string dotnet, string directory, CancellationToken ct)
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
