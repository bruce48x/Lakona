namespace Lakona.ProjectSystem;

public enum LakonaClientEngine
{
    Unity,
    Tuanjie,
    Godot,
    Console,
    Web
}

public enum LakonaClientEngineVersion
{
    Unity2022,
    Unity60,
    Unity63,
    Tuanjie167,
    Godot46
}

public enum LakonaTransport
{
    Tcp,
    WebSocket,
    Kcp
}

public enum LakonaSerializer
{
    Json,
    MemoryPack
}

public enum LakonaNuGetForUnitySource
{
    Embedded,
    OpenUpm
}

public enum LakonaDeploymentProfile
{
    None,
    Compose
}

public enum LakonaMembershipProvider
{
    Memory,
    Postgres,
    Redis,
    MySql
}

public sealed record LakonaProjectCreationRequest(
    string? ProjectName,
    string? OutputPath,
    LakonaClientEngine ClientEngine = LakonaClientEngine.Unity,
    LakonaClientEngineVersion? ClientEngineVersion = null,
    LakonaTransport Transport = LakonaProjectCreationRules.DefaultTransport,
    LakonaSerializer Serializer = LakonaProjectCreationRules.DefaultSerializer,
    LakonaNuGetForUnitySource NuGetForUnitySource = LakonaNuGetForUnitySource.Embedded,
    LakonaDeploymentProfile DeploymentProfile = LakonaDeploymentProfile.None,
    LakonaMembershipProvider MembershipProvider = LakonaMembershipProvider.Memory,
    string? ClientEditorPath = null)
{
    public string? DotNetExecutablePath { get; init; }
}
