using Lakona.Game.Server.Hotfix.Abstractions;
using Lakona.Game.Server.Observability;
using Microsoft.Extensions.Logging;

namespace Lakona.Game.Server.Hotfix;

// Formatting and providers are extension points. Keep each emission separate
// from state changes, cleanup, and other emissions.
internal sealed class HotfixDiagnostics(ILogger? logger, Func<string> buildTag)
{
    internal static string Message(Exception error)
    {
        try { return error.Message; }
        catch (Exception) { return $"{error.GetType().FullName} (message unavailable)"; }
    }

    internal void Reload(HotfixReloadResult result)
    {
        if (logger is null) return;
        DiagnosticSink.Write(() =>
        {
            if (result.Status == HotfixReloadStatus.SucceededWithWarnings)
            {
                logger.LogWarning(
                    "Hotfix reload succeeded with {WarningCount} warning(s) from {HotfixPath}. LakonaBuildTag={LakonaBuildTag}. Version={Version}. Diagnostics={Diagnostics}",
                    result.Diagnostics.Count, result.Current.SourcePath, buildTag(), result.Current.Version,
                    string.Join(Environment.NewLine, result.Diagnostics));
            }
            else if (result.Succeeded)
            {
                logger.LogInformation(
                    "Hotfix reload succeeded from {HotfixPath} with {MethodCount} method(s). LakonaBuildTag={LakonaBuildTag}. Version={Version}.",
                    result.Current.SourcePath, result.Current.Methods.Count, buildTag(), result.Current.Version);
            }
            else
            {
                logger.LogError("Hotfix reload failed for {HotfixPath}: {ErrorMessage}",
                    result.RequestedPath ?? result.Current.SourcePath ?? "(unresolved)",
                    result.ErrorMessage ?? string.Join(Environment.NewLine, result.Diagnostics));
            }
        });
    }

    internal void Rollback(Exception error) =>
        DiagnosticSink.Write(() => logger?.LogError(error, "Hotfix publication rollback failed."));

    internal void Commit(Exception error, string transactionType) =>
        DiagnosticSink.Write(() => logger?.LogError(error,
            "Hotfix publication transaction {TransactionType} commit failed during published cleanup.",
            transactionType));

    internal void Disposal(Exception error, string transactionType, string phase) =>
        DiagnosticSink.Write(() => logger?.LogError(error,
            "Hotfix publication transaction {TransactionType} disposal failed during {PublicationPhase} cleanup.",
            transactionType, phase));

    internal void Cleanup(IReadOnlyList<Exception> failures, string phase, string? version, string? sourcePath)
    {
        if (logger is null) return;
        if (failures.Count == 0)
        {
            DiagnosticSink.Write(() => logger.LogInformation(
                "Hotfix generation unloaded during {Phase}. Version={HotfixVersion}. SourcePath={HotfixPath}.",
                phase, version ?? "(unknown)", sourcePath ?? "(unresolved)"));
            return;
        }

        foreach (var failure in failures)
            DiagnosticSink.Write(() => logger.LogError(failure,
                "Hotfix resource cleanup failed during {Phase} for version {HotfixVersion}: {CleanupError}",
                phase, version, Message(failure)));
    }
}
