using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using Lakona.ProjectSystem;

namespace Lakona.Hub;

internal sealed record ProjectCreationFailure(string Summary, string Diagnostics, string IssueUrl)
{
    private static readonly Regex ErrorCode = new(@"\b(?:NU|MSB|NETSDK|CS)\d{4}\b", RegexOptions.NonBacktracking);
    private static readonly Regex ProjectFrame = new(@"\bLakona\.(?:ProjectSystem|Hub)\.[\w.]+", RegexOptions.NonBacktracking);
    private static readonly Regex SensitiveData = new(
        @"(?:https?|ssh)://\S+|" +
        @"(?:password|pwd|user[ _-]?(?:id|name)|authorization|bearer|token|secret|api[ _-]?key|connectionstrings?|accountkey|server|host)\b[ \t""']*[:= ]+[^\r\n]*|" +
        @"\b(?:gh[pousr]_|github_pat_)[A-Za-z0-9_]+",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    // Keep the diagnostic after the colon in MSBuild's "file : error NU..." output.
    private static readonly Regex FilePath = new(@"(?:[A-Za-z]:[\\/]|/|\\\\)[^:\r\n]*", RegexOptions.NonBacktracking);

    internal static ProjectCreationFailure Create(
        HubCreationDraft draft, string? sdkVersion, LakonaProjectCreationStage stage, Exception error, HubText text)
    {
        var code = ErrorCode.Match(error.Message).Value;
        var suffix = code.Length == 0 ? "" : $" ({code})";
        var client = $"{draft.ClientId} {draft.ClientVersionId}".TrimEnd();
        var environment = $"""
            - Hub: {HubDiagnostics.CurrentVersion}
            - OS: {RuntimeInformation.OSDescription} ({RuntimeInformation.ProcessArchitecture})
            - .NET SDK: {sdkVersion ?? "unknown"}
            - Client: {client}
            - Transport: {draft.TransportId}
            - Serializer: {draft.SerializerId}
            - Membership: {draft.MembershipProviderId}
            """;
        if (draft.ClientId is "unity" or "tuanjie")
        {
            environment += $"\n- NuGetForUnity: {draft.NuGetSourceId}";
        }

        // A draft URL can reach browser history even when the user never submits it.
        // Only include structured fields and known summaries, never arbitrary process output.
        var title = $"[Hub] Project creation failed: {stage}{suffix}";
        var frame = ProjectFrame.Match(error.StackTrace ?? "").Value;
        var location = frame.Length == 0 ? "" : $"\n- Location: {frame}";
        var body = $"""
            ## Project creation failed
            {Describe(error, stage, HubText.For(HubLanguage.English))}

            ## Environment and configuration
            {environment}

            ## Failure
            - Stage: {stage}{suffix}
            - Exception: {error.GetBaseException().GetType().Name}{location}

            ## Additional context
            <!-- Review before submitting. Add any steps needed to reproduce the problem. -->
            """;

        var details = SensitiveData.Replace(HubDiagnostics.RedactPaths(error.ToString()), "<redacted>");
        details = FilePath.Replace(details, "<path>");
        const int limit = 256 * 1024;
        if (details.Length > limit)
        {
            details = details[..(limit / 2)] + "\n… truncated …\n" + details[^(limit / 2)..];
        }

        var diagnostics = $"""
            Lakona Hub - Project creation failed
            {DateTimeOffset.UtcNow:O}
            {environment}
            - Stage: {stage}{suffix}

            {details}
            """;
        return new(Describe(error, stage, text) + suffix, diagnostics, HubDiagnostics.CreateIssueUrl(title, body));
    }

    private static string Describe(Exception error, LakonaProjectCreationStage stage, HubText text)
    {
        if (error.Message.StartsWith("Target directory already exists and is not empty", StringComparison.Ordinal))
            return text.CreationFolderOccupied;
        if (error.Message.StartsWith("A compatible ", StringComparison.Ordinal) &&
            error.Message.Contains("editor is not installed", StringComparison.Ordinal))
            return text.CreationEditorMissing;
        if (error.GetBaseException() is UnauthorizedAccessException)
            return text.CreationAccessDenied;
        return stage switch
        {
            LakonaProjectCreationStage.RestoringClientDependencies => text.CreationRestoreFailed,
            LakonaProjectCreationStage.WritingProject => text.CreationWriteFailed,
            LakonaProjectCreationStage.GeneratingWebSdk => text.WebSdkFailed,
            _ => text.CreationUnknownFailure
        };
    }
}
