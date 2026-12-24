namespace Lakona.ProjectSystem;

public sealed record LakonaProjectClientInfo(
    string Path, LakonaProjectClient Engine, string? Version, IReadOnlyList<LakonaProjectDiagnostic> Diagnostics)
{
    public string Name => System.IO.Path.GetFileName(Path);
}

public sealed record LakonaProjectInspection(
    string RootPath,
    string Name,
    LakonaProjectStatus Status,
    LakonaProjectClient Client,
    string? ClientVersion,
    string? LakonaVersion,
    IReadOnlyList<LakonaProjectDiagnostic> Diagnostics)
{
    public string? SharedPath { get; init; }
    public IReadOnlyList<LakonaProjectClientInfo> Clients { get; init; } = [];

    public string? ServerPath { get; init; }

    public string? ClientPath { get; init; }

    public string? BuildTag { get; init; }

    public bool IsRecognized => Status is LakonaProjectStatus.Ready or LakonaProjectStatus.Incomplete;
}
