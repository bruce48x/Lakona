namespace Lakona.ProjectSystem.Generation.Domain;

internal sealed class PackageCatalog
{
    public static string UnityFeed(ClientEngine engine) => engine == ClientEngine.Tuanjie
        ? "https://nuget.cdn.azure.cn/v3/index.json"
        : "https://api.nuget.org/v3/index.json";

    public string MicrosoftExtensionsLoggingConsole => "8.0.0";
    public string MicrosoftExtensionsLoggingConsoleServer => "10.0.0";
    public string MemoryPack => "1.21.4";
    public string LakonaGameAbstractions => global::GeneratedProjectPackageVersions.LakonaGameAbstractions;
    public string LakonaGameClient => global::GeneratedProjectPackageVersions.LakonaGameClient;
    public string LakonaGameLoadTesting => global::GeneratedProjectPackageVersions.LakonaGameLoadTesting;
    public string LakonaGameWeb => global::GeneratedProjectPackageVersions.LakonaGameWeb;
    public string LakonaGameServer => global::GeneratedProjectPackageVersions.LakonaGameServer;
    public string LakonaGameClusteringPostgres => global::GeneratedProjectPackageVersions.LakonaGameClusteringPostgres;
    public string LakonaGameClusteringRedis => global::GeneratedProjectPackageVersions.LakonaGameClusteringRedis;
    public string LakonaGameClusteringMySql => global::GeneratedProjectPackageVersions.LakonaGameClusteringMySql;
    public string LakonaRpcCore => global::GeneratedProjectPackageVersions.LakonaRpcCore;
    public string LakonaRpcClient => global::GeneratedProjectPackageVersions.LakonaRpcClient;
    public string LakonaRpcTransportTcp => global::GeneratedProjectPackageVersions.LakonaRpcTransportTcp;
    public string LakonaRpcTransportWebSocket => global::GeneratedProjectPackageVersions.LakonaRpcTransportWebSocket;
    public string LakonaRpcTransportKcp => global::GeneratedProjectPackageVersions.LakonaRpcTransportKcp;
    public string LakonaRpcSerializerJson => global::GeneratedProjectPackageVersions.LakonaRpcSerializerJson;
    public string LakonaRpcSerializerMemoryPack => global::GeneratedProjectPackageVersions.LakonaRpcSerializerMemoryPack;
    public string SystemTextJson => "8.0.6";
    public string WebSystemTextJson => "10.0.16";
}
