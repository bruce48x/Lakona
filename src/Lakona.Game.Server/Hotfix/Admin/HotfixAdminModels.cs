using System.Text.Json;

namespace Lakona.Game.Server.HotfixAdmin;

public sealed record HotfixStatusResponse(
    string DebugWatcher,
    string? CurrentPointerVersion,
    string? PreviousPointerVersion,
    string? LoadedVersion,
    long DispatchTableVersion,
    int MethodCount,
    string? LastReloadStatus,
    string? LastFailureMessage,
    string BuildTag)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public HotfixAdminOperation? ActiveOperation { get; init; }
    public HotfixAdminDiagnostic? LastOperationFailure { get; init; }
    public IReadOnlyList<string> LastOperationWarnings { get; init; } = [];
}

/// <summary>Progress of an operation on this controller. Sequence restarts with the process.</summary>
public sealed record HotfixAdminOperation(long Sequence, string Kind, string Phase, string? TargetVersion);

public sealed record HotfixActivateRequest(
    string Version,
    string? ExpectedCurrentVersion,
    string? OperationId);

public sealed record HotfixPackageManifest(
    string Version,
    DateTimeOffset BuiltAtUtc,
    string Assembly,
    string TargetFramework,
    string BuildTag,
    string ToolVersion);

public static class HotfixAdminJson
{
    public static JsonSerializerOptions Options { get; } = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true
    };
}
