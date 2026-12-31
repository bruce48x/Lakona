using Lakona.Game.Server.Hotfix;
using Lakona.Game.Server.Hotfix.Loading;
using Lakona.Game.Server.Hotfix.Abstractions;
using Lakona.Game.Server.Observability;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using System.Text.Json;

namespace Lakona.Game.Server.HotfixAdmin;

public sealed partial class HotfixAdminController
{
    private readonly SemaphoreSlim _operationLock = new(1, 1);
    private readonly HotfixAdminOptions _options;
    private readonly HotfixVersionStore _store;
    private readonly IHotfixManager _manager;
    private readonly ILogger<HotfixAdminController> _logger;

    public HotfixAdminController(
        HotfixAdminOptions options,
        HotfixVersionStore store,
        IHotfixManager manager,
        ILogger<HotfixAdminController>? logger = null)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _manager = manager ?? throw new ArgumentNullException(nameof(manager));
        _logger = logger ?? NullLogger<HotfixAdminController>.Instance;
    }

    public async Task<HotfixStatusResponse> ActivateAsync(HotfixActivateRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return await RunOperationAsync("activate", request.Version, () =>
        {
            RequireVersionSource(request.Version);
            return ActivateCoreAsync(request.Version, request.ExpectedCurrentVersion, cancellationToken);
        }, cancellationToken).ConfigureAwait(false);
    }

    public Task<HotfixStatusResponse> RollbackAsync(CancellationToken cancellationToken = default) =>
        RunOperationAsync("rollback", null, async () =>
        {
            RequireVersionSource(null);
            var previous = await _store.ReadPointerAsync("previous.txt", cancellationToken).ConfigureAwait(false)
                ?? throw Failure("HOTFIX_NO_PREVIOUS_VERSION", "request", null,
                    "No previous hotfix version is available.", "Install and activate a known-good version explicitly.");
            return await ActivateCoreAsync(previous, null, cancellationToken).ConfigureAwait(false);
        }, cancellationToken);

    public Task<HotfixStatusResponse> ReloadAsync(CancellationToken cancellationToken = default) =>
        RunOperationAsync("reload", null, async () =>
        {
            SetPhase("reload");
            var result = await _manager.ReloadAsync(cancellationToken).ConfigureAwait(false);
            if (!result.Succeeded)
                throw ResultFailure(result, "reload", result.RequestedVersion);
            return result.Diagnostics;
        }, cancellationToken);

    private void RequireVersionSource(string? candidate)
    {
        if (!_manager.SupportsVersionActivation(_store.Root))
            throw Failure("HOTFIX_VERSION_SOURCE_REQUIRED", "request", candidate,
                "This host does not load versions from this store's current.txt.",
                "Reload the development directory or start a version-backed host before activation or rollback.");
    }

    private async Task<IReadOnlyList<string>?> ActivateCoreAsync(
        string version,
        string? expectedCurrentVersion,
        CancellationToken cancellationToken)
    {
        SetPhase("package", version);
        var oldCurrent = await _store.ReadPointerAsync("current.txt", cancellationToken).ConfigureAwait(false);
        var oldPrevious = await _store.ReadPointerAsync("previous.txt", cancellationToken).ConfigureAwait(false);
        if (expectedCurrentVersion is not null && !StringComparer.Ordinal.Equals(oldCurrent, expectedCurrentVersion))
        {
            throw Failure("HOTFIX_CURRENT_VERSION_CHANGED", "request", version,
                $"Hotfix current version changed before activation: expected '{expectedCurrentVersion}', found '{oldCurrent}'.",
                "Read hotfix status and retry with the current version after checking concurrent deployment activity.");
        }

        HotfixPackageManifest manifest;
        try
        {
            manifest = await _store.ReadVerifiedManifestAsync(version, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is InvalidOperationException or ArgumentException or JsonException or IOException or UnauthorizedAccessException)
        {
            throw Failure("HOTFIX_PACKAGE_INVALID", "package", version, exception.Message,
                "Reinstall the original hotfix package; verify its manifest, checksums, READY marker and file permissions.");
        }
        if (!StringComparer.Ordinal.Equals(manifest.BuildTag, _options.BuildTag))
        {
            throw Failure("HOTFIX_BUILD_TAG_MISMATCH", "package", version,
                $"Hotfix package BuildTag '{manifest.BuildTag}' does not match running server BuildTag '{_options.BuildTag}'.",
                "Build the hotfix against this server's stable release, or deploy the matching full server package.");
        }

        var changesVersion = !StringComparer.Ordinal.Equals(oldCurrent, version);
        if (!changesVersion && StringComparer.Ordinal.Equals(_manager.Current.Version, version))
        {
            // A retry confirms the published version without consuming its rollback target.
            // Keep package/precondition checks above; explicit reload remains a separate operation.
            cancellationToken.ThrowIfCancellationRequested();
            return null;
        }

        SetPhase("validation");
        var validationSource = new CurrentDirectoryHotfixAssemblySource(
            _store.VersionDirectory(version),
            manifest.Assembly);
        var validation = await _manager.ValidateAsync(validationSource, cancellationToken).ConfigureAwait(false);
        if (!validation.Succeeded)
        {
            throw ResultFailure(validation, "validation", version);
        }

        SetPhase("reload");
        var transition = new HotfixVersionTransition(version,
            token => changesVersion ? SwitchPointersAsync(version, oldCurrent, oldPrevious, token) : Task.CompletedTask,
            error => changesVersion ? RestorePointersAsync(oldCurrent, oldPrevious, error) : Task.CompletedTask);
        var result = _manager is IHotfixVersionPublisher publisher
            ? await publisher.ReloadVersionAsync(transition, cancellationToken).ConfigureAwait(false)
            : await ReloadCustomManagerAsync(transition, cancellationToken).ConfigureAwait(false);
        if (!result.Succeeded)
            throw ResultFailure(result, "reload", version);
        return Array.AsReadOnly(validation.Diagnostics.Concat(result.Diagnostics).Distinct(StringComparer.Ordinal).ToArray());
    }

    private ValueTask<HotfixReloadResult> ReloadCustomManagerAsync(
        HotfixVersionTransition transition, CancellationToken token)
    {
        // Legacy managers expose only Current. They must serialize their other
        // writers and change the dispatch generation on every publication.
        var generation = _manager.Current.DispatchTableVersion;
        return transition.ExecuteAsync(_manager.ReloadAsync, () =>
        {
            var current = _manager.Current;
            return current.DispatchTableVersion != generation && current.Version == transition.Version;
        }, token);
    }

    internal HotfixAdminException InvalidRequest() => Failure("HOTFIX_INVALID_REQUEST", "request", null,
        "A JSON request body with a hotfix version is required.", "Provide a JSON object with a non-empty version field.");

    private HotfixAdminException ResultFailure(HotfixReloadResult result, string stage, string? candidate) =>
        Failure(stage == "validation" ? "HOTFIX_VALIDATION_FAILED" : "HOTFIX_RELOAD_FAILED", stage,
            candidate, result.ErrorMessage ?? $"Hotfix {stage} failed.",
            stage == "validation"
                ? "Fix the reported declarations, constructor dependencies or configuration, rebuild the candidate and retry activation."
                : "Check the reported loading or publication failure and server logs; fix the candidate or its runtime prerequisites before retrying.",
            result.Diagnostics);

    private HotfixAdminException Failure(string code, string stage, string? candidate, string message,
        string remediation, IReadOnlyList<string>? diagnostics = null)
    {
        var current = _manager.Current;
        var diagnostic = new HotfixAdminDiagnostic(code, stage, candidate, message, remediation,
            Guid.NewGuid().ToString("N"), current.Version, current.DispatchTableVersion,
            Array.AsReadOnly(diagnostics?.ToArray() ?? []));
        RecordFailure(diagnostic);
        DiagnosticSink.Write(() => _logger.LogWarning(
            "Hotfix operation failed: {Code}, stage {Stage}, candidate {CandidateVersion}, correlation {CorrelationId}: {Message}",
            code, stage, candidate, diagnostic.CorrelationId, message));
        return new HotfixAdminException(diagnostic);
    }
}
