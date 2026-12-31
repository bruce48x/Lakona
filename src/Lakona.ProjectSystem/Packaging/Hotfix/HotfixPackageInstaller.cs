using System.IO.Compression;
using System.Text.Json;

namespace Lakona.ProjectSystem.Packaging.Hotfix;

internal sealed class HotfixPackageInstaller
{
    public async Task<string> InstallAsync(string zipPath, string root, CancellationToken cancellationToken = default)
    {
        using var installation = await PrepareAsync(zipPath, root, cancellationToken).ConfigureAwait(false);
        return await installation.PublishAsync(cancellationToken).ConfigureAwait(false);
    }

    internal static async Task<PreparedInstallation> PrepareAsync(
        string zipPath, string root, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(zipPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(root);
        cancellationToken.ThrowIfCancellationRequested();

        root = Path.GetFullPath(root);
        var staging = Path.Combine(root, "staging", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(staging);
        try
        {
            await ZipFile.ExtractToDirectoryAsync(zipPath, staging, cancellationToken).ConfigureAwait(false);
            HotfixPackageVerifier.ValidateReservedPaths(staging, package: true);
            var manifest = await ReadManifestAsync(staging, cancellationToken).ConfigureAwait(false);
            HotfixPackageVerifier.ValidateVersionName(manifest.Version);
            await HotfixPackageVerifier.VerifyChecksumsAsync(
                staging, manifest.Assembly, allowReadyMarker: false, cancellationToken).ConfigureAwait(false);

            // READY is private until the verified tree is published in one rename.
            cancellationToken.ThrowIfCancellationRequested();
            using (File.Open(Path.Combine(staging, "READY"), FileMode.CreateNew, FileAccess.Write)) { }
            return new PreparedInstallation(staging, Path.Combine(root, "versions"), manifest);
        }
        catch
        {
            Directory.Delete(staging, recursive: true);
            throw;
        }
    }

    private static async Task<HotfixPackageManifest> ReadManifestAsync(string directory, CancellationToken token)
    {
        await using var stream = File.OpenRead(Path.Combine(directory, "hotfix.json"));
        return await JsonSerializer.DeserializeAsync(stream, HotfixJson.Context.HotfixPackageManifest, token)
            .ConfigureAwait(false) ?? throw new InvalidOperationException("Hotfix package manifest is invalid.");
    }

    internal sealed class PreparedInstallation(string staging, string versions, HotfixPackageManifest manifest) : IDisposable
    {
        private bool published;

        public async Task<string> PublishAsync(CancellationToken cancellationToken)
        {
            var target = Path.Combine(versions, manifest.Version);
            cancellationToken.ThrowIfCancellationRequested();
            Directory.CreateDirectory(versions);
            if (!Directory.Exists(target))
            {
                try
                {
                    // The rename is the commit point. After it succeeds neither
                    // cancellation nor cleanup can revoke the installed version.
                    cancellationToken.ThrowIfCancellationRequested();
                    Directory.Move(staging, target);
                    published = true;
                    return manifest.Version;
                }
                catch (Exception error) when (
                    error is IOException or UnauthorizedAccessException && Directory.Exists(target))
                {
                    // A concurrent winner must pass the same checks as a reinstall.
                }
            }

            await VerifyExistingAsync(target, cancellationToken).ConfigureAwait(false);
            return manifest.Version;
        }

        private async Task VerifyExistingAsync(string target, CancellationToken token)
        {
            if (!File.Exists(Path.Combine(target, "READY")))
                throw new InvalidOperationException($"Installed hotfix version '{manifest.Version}' is missing READY.");

            try
            {
                var expected = await File.ReadAllTextAsync(Path.Combine(staging, "checksums.sha256"), token).ConfigureAwait(false);
                var actual = await File.ReadAllTextAsync(Path.Combine(target, "checksums.sha256"), token).ConfigureAwait(false);
                if (!StringComparer.Ordinal.Equals(expected, actual))
                    throw new InvalidOperationException("The same version already exists with different content.");

                await HotfixPackageVerifier.VerifyChecksumsAsync(
                    target, manifest.Assembly, allowReadyMarker: true, token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException)
            {
                throw new InvalidOperationException($"Cannot reuse installed hotfix version '{manifest.Version}': {ex.Message}", ex);
            }
        }

        public void Dispose()
        {
            if (!published && Directory.Exists(staging)) Directory.Delete(staging, recursive: true);
        }
    }
}
