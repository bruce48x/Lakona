namespace Lakona.ProjectSystem.Generation.Domain;

internal sealed record LakonaProjectSpec(
    string Name,
    ProjectLayout Layout,
    ClientEngine ClientEngine,
    ClientEngineVersion? ClientEngineVersion,
    TransportKind Transport,
    SerializerKind Serializer,
    NuGetForUnitySource NuGetForUnitySource,
    DeploymentProfile DeploymentProfile,
    MembershipProviderKind MembershipProvider,
    string? ClientEditorPath = null,
    string? ClientEditorVersion = null,
    string? ClientEditorRevision = null)
{
    // KCP runs over UDP. Probe silent peers so the session lifecycle sees abandoned clients.
    public string[] ServerRunArguments => Transport == TransportKind.Kcp
        ? ["--keepalive-interval=00:00:02", "--keepalive-timeout=00:00:05"]
        : [];

    internal int ServerPort { get; init; } = 20000;
    internal string SharedDirectory { get; init; } = "Shared";
    internal string? SharedPackageName { get; init; }
    public string? DotNetExecutablePath { get; init; }
    public IReadOnlyList<UnityPackage>? UnityPackages { get; init; }
}

internal sealed record UnityPackage(string Id, string Version, string ArchivePath);
