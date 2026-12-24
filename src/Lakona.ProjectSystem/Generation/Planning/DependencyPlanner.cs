using Lakona.ProjectSystem.Generation.Domain;
using DomainPackageCatalog = Lakona.ProjectSystem.Generation.Domain.PackageCatalog;

namespace Lakona.ProjectSystem.Generation.Planning;

internal enum ProjectTarget
{
    Shared,
    ServerApp,
    UnityClient,
    GodotClient,
    MinimalClient,
    ConsoleClient
}

internal static class DependencyPlanner
{
    private const string AnalyzerIncludeAssets = "runtime; build; native; contentfiles; analyzers; buildtransitive";

    public static DependencyPlan Create(ProjectTarget target, LakonaProjectSpec spec)
    {
        var catalog = new DomainPackageCatalog();
        var references = target switch
        {
            ProjectTarget.Shared => CreateSharedPlan(spec, catalog),
            ProjectTarget.ServerApp => CreateServerAppPlan(spec, catalog),
            ProjectTarget.UnityClient => CreateUnityClientPlan(spec, catalog),
            ProjectTarget.GodotClient or ProjectTarget.MinimalClient => CreateManagedClientPlan(spec, catalog),
            ProjectTarget.ConsoleClient => CreateConsoleClientPlan(spec, catalog),
            _ => throw new ArgumentOutOfRangeException(nameof(target), target, null)
        };

        return new DependencyPlan(references);
    }

    private static IReadOnlyList<PackageReferenceSpec> CreateSharedPlan(LakonaProjectSpec spec, DomainPackageCatalog catalog)
    {
        var references = new List<PackageReferenceSpec>
        {
            Sdk("Lakona.Rpc.Core", catalog.LakonaRpcCore)
        };

        references.Add(Sdk("MemoryPack", catalog.MemoryPack));
        references.Add(Sdk("MemoryPack.Generator", catalog.MemoryPack, privateAssets: "all", includeAssets: AnalyzerIncludeAssets));
        // Web contracts can use JSON attributes on both Shared target frameworks.
        if (spec.ClientEngine == ClientEngine.Web)
            references.Add(Sdk("System.Text.Json", catalog.WebSystemTextJson));

        return references;
    }

    private static IReadOnlyList<PackageReferenceSpec> CreateServerAppPlan(LakonaProjectSpec spec, DomainPackageCatalog catalog)
    {
        var references = new List<PackageReferenceSpec>
        {
            Sdk("Lakona.Game.Server", catalog.LakonaGameServer),
            Sdk("Microsoft.Extensions.Logging.Console", catalog.MicrosoftExtensionsLoggingConsoleServer),
            Sdk(GetTransportPackage(spec.Transport), GetTransportVersion(spec.Transport, catalog)),
            Sdk(GetSerializerPackage(spec.Serializer), GetSerializerVersion(spec.Serializer, catalog)),
            Sdk("MemoryPack", catalog.MemoryPack),
            Sdk("MemoryPack.Generator", catalog.MemoryPack, privateAssets: "all", includeAssets: AnalyzerIncludeAssets)
        };

        if (spec.ClientEngine == ClientEngine.Web)
            references.Add(Sdk("Lakona.Game.Web", catalog.LakonaGameWeb, privateAssets: "all"));

        if (spec.MembershipProvider != MembershipProviderKind.Memory)
        {
            references.Add(Sdk(
                GetMembershipPackage(spec.MembershipProvider),
                GetMembershipVersion(spec.MembershipProvider, catalog)));
        }

        return references;
    }

    internal static IReadOnlyList<PackageReferenceSpec> UnityRoots(
        IEnumerable<TransportKind> transports, SerializerKind serializer, bool includeGame, DomainPackageCatalog catalog)
    {
        var roots = new List<PackageReferenceSpec>
        {
            Unity("Lakona.Rpc.Core", catalog.LakonaRpcCore),
            Unity("Lakona.Rpc.Client", catalog.LakonaRpcClient, manuallyInstalled: true)
        };
        foreach (var transport in transports.Distinct())
            roots.Add(Unity(GetTransportPackage(transport), GetTransportVersion(transport, catalog), manuallyInstalled: true));
        roots.Add(Unity(GetSerializerPackage(serializer), GetSerializerVersion(serializer, catalog), manuallyInstalled: true));

        if (includeGame)
        {
            roots.Add(Unity("Lakona.Game.Client", catalog.LakonaGameClient));
            roots.Add(Unity("Lakona.Game.Abstractions", catalog.LakonaGameAbstractions));
            roots.Add(Unity("Microsoft.Extensions.Logging.Console", catalog.MicrosoftExtensionsLoggingConsole));
        }
        // Game contracts use MemoryPack even when the connection uses JSON.
        if (includeGame || serializer == SerializerKind.MemoryPack)
        {
            roots.Add(Unity("MemoryPack", catalog.MemoryPack));
            roots.Add(Unity("MemoryPack.Generator", catalog.MemoryPack));
        }
        if (includeGame && serializer != SerializerKind.Json)
            roots.Add(Unity("System.Text.Json", catalog.SystemTextJson));
        return roots;
    }

    private static IReadOnlyList<PackageReferenceSpec> CreateUnityClientPlan(LakonaProjectSpec spec, DomainPackageCatalog catalog)
    {
        var roots = UnityRoots([spec.Transport], spec.Serializer, includeGame: true, catalog);
        if (spec.UnityPackages is null) return roots;
        var manual = roots.Where(static item => item.ManuallyInstalled)
            .Select(static item => item.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return spec.UnityPackages.Select(item => Unity(item.Id, item.Version, manual.Contains(item.Id))).ToArray();
    }

    private static IReadOnlyList<PackageReferenceSpec> CreateManagedClientPlan(LakonaProjectSpec spec, DomainPackageCatalog catalog)
    {
        var references = new List<PackageReferenceSpec>
        {
            Sdk(GetTransportPackage(spec.Transport), GetTransportVersion(spec.Transport, catalog)),
            Sdk(GetSerializerPackage(spec.Serializer), GetSerializerVersion(spec.Serializer, catalog)),
            Sdk("Lakona.Game.Client", catalog.LakonaGameClient),
            Sdk("Microsoft.Extensions.Logging.Console", catalog.MicrosoftExtensionsLoggingConsole)
        };

        return references;
    }

    private static IReadOnlyList<PackageReferenceSpec> CreateConsoleClientPlan(LakonaProjectSpec spec, DomainPackageCatalog catalog)
    {
        return
        [
            Sdk(GetTransportPackage(spec.Transport), GetTransportVersion(spec.Transport, catalog)),
            Sdk(GetSerializerPackage(spec.Serializer), GetSerializerVersion(spec.Serializer, catalog)),
            Sdk("Lakona.Game.Client", catalog.LakonaGameClient),
            Sdk("Lakona.Game.LoadTesting", catalog.LakonaGameLoadTesting),
            Sdk("Microsoft.Extensions.Logging.Console", catalog.MicrosoftExtensionsLoggingConsole)
        ];
    }

    private static string GetTransportPackage(TransportKind transport) => transport switch
    {
        TransportKind.Tcp => "Lakona.Rpc.Transport.Tcp",
        TransportKind.WebSocket => "Lakona.Rpc.Transport.WebSocket",
        TransportKind.Kcp => "Lakona.Rpc.Transport.Kcp",
        _ => throw new ArgumentOutOfRangeException(nameof(transport), transport, null)
    };

    private static string GetTransportVersion(TransportKind transport, DomainPackageCatalog catalog) => transport switch
    {
        TransportKind.Tcp => catalog.LakonaRpcTransportTcp,
        TransportKind.WebSocket => catalog.LakonaRpcTransportWebSocket,
        TransportKind.Kcp => catalog.LakonaRpcTransportKcp,
        _ => throw new ArgumentOutOfRangeException(nameof(transport), transport, null)
    };

    private static string GetSerializerPackage(SerializerKind serializer) => serializer switch
    {
        SerializerKind.Json => "Lakona.Rpc.Serializer.Json",
        SerializerKind.MemoryPack => "Lakona.Rpc.Serializer.MemoryPack",
        _ => throw new ArgumentOutOfRangeException(nameof(serializer), serializer, null)
    };

    private static string GetSerializerVersion(SerializerKind serializer, DomainPackageCatalog catalog) => serializer switch
    {
        SerializerKind.Json => catalog.LakonaRpcSerializerJson,
        SerializerKind.MemoryPack => catalog.LakonaRpcSerializerMemoryPack,
        _ => throw new ArgumentOutOfRangeException(nameof(serializer), serializer, null)
    };

    private static string GetMembershipPackage(MembershipProviderKind provider) => provider switch
    {
        MembershipProviderKind.Postgres => "Lakona.Game.Clustering.Postgres",
        MembershipProviderKind.Redis => "Lakona.Game.Clustering.Redis",
        MembershipProviderKind.MySql => "Lakona.Game.Clustering.MySql",
        _ => throw new ArgumentOutOfRangeException(nameof(provider), provider, null)
    };

    private static string GetMembershipVersion(MembershipProviderKind provider, DomainPackageCatalog catalog) => provider switch
    {
        MembershipProviderKind.Postgres => catalog.LakonaGameClusteringPostgres,
        MembershipProviderKind.Redis => catalog.LakonaGameClusteringRedis,
        MembershipProviderKind.MySql => catalog.LakonaGameClusteringMySql,
        _ => throw new ArgumentOutOfRangeException(nameof(provider), provider, null)
    };

    private static PackageReferenceSpec Sdk(
        string id,
        string version,
        string? privateAssets = null,
        string? includeAssets = null,
        string? outputItemType = null) =>
        new(id, version, PrivateAssets: privateAssets, IncludeAssets: includeAssets, OutputItemType: outputItemType);

    private static PackageReferenceSpec Unity(string id, string version, bool manuallyInstalled = false) =>
        new(id, version, manuallyInstalled);
}
