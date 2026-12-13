using Lakona.ProjectSystem.Generation.Domain;
using Lakona.ProjectSystem.Generation.Execution;
using Lakona.ProjectSystem.Generation.Planning;
using Lakona.ProjectSystem.Generation.Rendering.Common;

namespace Lakona.ProjectSystem;

/// <summary>Resolved dependencies for maintaining an existing Unity client with NuGetForUnity.</summary>
public sealed class LakonaUnityPackages
{
    private readonly IReadOnlyList<UnityPackage> _packages;

    private LakonaUnityPackages(IReadOnlyList<UnityPackage> packages, IReadOnlyList<PackageReferenceSpec> roots)
    {
        _packages = packages;
        var direct = roots.Select(item => item.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var lines = PackageReferenceRenderer.RenderNuGetForUnityPackages(packages.Select(item =>
            new PackageReferenceSpec(item.Id, item.Version, direct.Contains(item.Id))));
        Manifest = $"<?xml version=\"1.0\" encoding=\"utf-8\"?>\n<packages>\n{lines}\n</packages>\n".ReplaceLineEndings("\n");
    }

    public string Manifest { get; }
    public int Count => _packages.Count;

    public static async Task<LakonaUnityPackages> ResolveAsync(
        IReadOnlyCollection<LakonaTransport> transports, LakonaSerializer serializer, bool includeGame,
        string localPackageSource, CancellationToken cancellationToken = default)
    {
        if (transports.Count == 0)
            throw new ArgumentException("Select at least one Unity transport.", nameof(transports));

        var roots = DependencyPlanner.UnityRoots(transports.Select(ProjectSpecFactory.Map),
            ProjectSpecFactory.Map(serializer), includeGame, new PackageCatalog());
        var packages = await UnityPackageResolver.ResolveAsync(roots,
            [Path.GetFullPath(localPackageSource), PackageCatalog.UnityFeed(ClientEngine.Unity)],
            "dotnet", cancellationToken).ConfigureAwait(false);
        return new LakonaUnityPackages(packages, roots);
    }

    /// <summary>Write the manifest and point the temporary project's NuGet.config at the resolved archives.</summary>
    public void StageForRestore(string temporaryProject)
    {
        File.WriteAllText(Path.Combine(temporaryProject, "Assets", "packages.config"), Manifest);
        UnityDependencyRestorer.StageResolvedPackages(temporaryProject, _packages);
    }

    public void Verify(string restoredDirectory) => UnityDependencyRestorer.VerifyPackages(Manifest, restoredDirectory);
}
