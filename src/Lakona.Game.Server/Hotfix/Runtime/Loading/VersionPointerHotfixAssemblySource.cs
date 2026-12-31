using Lakona.Game.Server.HotfixAdmin;

namespace Lakona.Game.Server.Hotfix.Loading;

public sealed class VersionPointerHotfixAssemblySource : IHotfixAssemblySource
{
    private readonly string _rootDirectory;
    private readonly string _pointerFileName;
    private readonly string? _assemblyFileName;
    private readonly string? _buildTag;

    internal VersionPointerHotfixAssemblySource(string rootDirectory, string buildTag)
    {
        _rootDirectory = rootDirectory;
        _pointerFileName = "current.txt";
        _buildTag = buildTag;
    }

    internal bool Uses(string directory) => _pointerFileName == "current.txt" &&
        Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory)).Equals(
            Path.TrimEndingDirectorySeparator(Path.GetFullPath(_rootDirectory)),
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    public VersionPointerHotfixAssemblySource(string rootDirectory, string pointerFileName, string assemblyFileName)
    {
        _rootDirectory = rootDirectory ?? throw new ArgumentNullException(nameof(rootDirectory));
        _pointerFileName = pointerFileName ?? throw new ArgumentNullException(nameof(pointerFileName));
        _assemblyFileName = assemblyFileName ?? throw new ArgumentNullException(nameof(assemblyFileName));
    }

    public async ValueTask<HotfixAssemblySourceResult> ResolveAsync(CancellationToken cancellationToken = default)
    {
        var root = Path.GetFullPath(_rootDirectory);
        var pointerFileName = PathValidation.RequireSafeFileName(_pointerFileName, nameof(_pointerFileName));
        if (_assemblyFileName != null) PathValidation.RequireSafeFileName(_assemblyFileName, nameof(_assemblyFileName));
        var pointerPath = PathValidation.GetContainedPath(root, pointerFileName, nameof(_pointerFileName));
        var version = (await File.ReadAllTextAsync(pointerPath, cancellationToken).ConfigureAwait(false)).Trim();
        if (string.IsNullOrWhiteSpace(version) || version.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
        {
            throw new InvalidOperationException($"Hotfix version pointer '{pointerPath}' contains an invalid version.");
        }

        var versionsDirectory = PathValidation.GetContainedPath(root, "versions", "versions");
        var versionDirectory = PathValidation.GetContainedPath(versionsDirectory, version, "version");
        var store = new HotfixVersionStore(root);
        var manifest = await store.ReadVerifiedManifestAsync(version, cancellationToken).ConfigureAwait(false);
        if (_buildTag != null && !StringComparer.Ordinal.Equals(_buildTag, manifest.BuildTag))
            throw new InvalidOperationException($"Hotfix package BuildTag '{manifest.BuildTag}' does not match '{_buildTag}'.");
        if (_assemblyFileName != null && !StringComparer.Ordinal.Equals(_assemblyFileName, manifest.Assembly))
            throw new InvalidOperationException($"Hotfix manifest entry '{manifest.Assembly}' does not match '{_assemblyFileName}'.");
        var assemblyPath = PathValidation.GetContainedPath(versionDirectory, manifest.Assembly, nameof(manifest.Assembly));
        return new HotfixAssemblySourceResult(version, assemblyPath, versionDirectory);
    }
}
