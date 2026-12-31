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

// A restore can outlive its temporary NuGet cache. Keep the selected bytes together
// with their identity so later staging cannot pick up another build of the same version.
internal sealed class UnityPackage(string id, string version, byte[] archive)
{
    public string Id { get; } = id;
    public string Version { get; } = version;

    internal Stream OpenArchive() => new MemoryStream(archive, writable: false);

    internal void Stage(string feed)
    {
        using var output = File.Open(Path.Combine(feed, $"{Id}.{Version}.nupkg"), FileMode.CreateNew, FileAccess.Write);
        output.Write(archive);
    }
}
