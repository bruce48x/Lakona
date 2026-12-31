namespace Lakona.Game.Server.Hotfix.Abstractions;

public sealed record HotfixSnapshot
{
    public HotfixSnapshot(
        string? Version,
        string? SourcePath,
        DateTimeOffset? LoadedAtUtc,
        long DispatchTableVersion,
        IReadOnlyList<HotfixMethodKey>? Methods,
        HotfixReloadStatus? LastReloadStatus,
        string? LastFailureMessage,
        string? LastFailureExceptionType,
        IReadOnlyList<HotfixActorHostDescriptor>? ActorHosts = null)
    {
        this.Version = Version;
        this.SourcePath = SourcePath;
        this.LoadedAtUtc = LoadedAtUtc;
        this.DispatchTableVersion = DispatchTableVersion;
        this.Methods = Array.AsReadOnly(Methods?.ToArray() ?? []);
        this.LastReloadStatus = LastReloadStatus;
        this.LastFailureMessage = LastFailureMessage;
        this.LastFailureExceptionType = LastFailureExceptionType;
        this.ActorHosts = Array.AsReadOnly(ActorHosts?.ToArray() ?? []);
    }

    public string? Version { get; }

    public string? SourcePath { get; }

    public DateTimeOffset? LoadedAtUtc { get; }

    public long DispatchTableVersion { get; }

    public IReadOnlyList<HotfixMethodKey> Methods { get; }

    public IReadOnlyList<HotfixActorHostDescriptor> ActorHosts { get; }

    /// <summary>Last reload outcome. Validation and clean cancellation preserve it.</summary>
    public HotfixReloadStatus? LastReloadStatus { get; private init; }

    public string? LastFailureMessage { get; private init; }

    public string? LastFailureExceptionType { get; private init; }

    internal HotfixSnapshot WithReloadStatus(HotfixReloadStatus status, Exception? failure = null) =>
        this with
        {
            LastReloadStatus = status,
            LastFailureMessage = failure is null ? null : HotfixDiagnostics.Message(failure),
            LastFailureExceptionType = failure?.GetType().FullName
        };
}

public sealed record HotfixActorHostDescriptor(
    string Actor,
    string PolicyHash,
    string HotfixVersion,
    IReadOnlyDictionary<string, string>? Metadata = null);
