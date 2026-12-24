using Lakona.ProjectSystem.Generation.Domain;
using Lakona.ProjectSystem.Generation.Planning;
using Lakona.ProjectSystem.Generation.Rendering.Common;
using Lakona.ProjectSystem.Generation.Rendering.Client;

namespace Lakona.ProjectSystem.Generation.Rendering.Server;

internal sealed class ServerAppRenderer : IPlanContributor
{
    public void AddFiles(LakonaProjectSpec spec, GenerationPlanBuilder builder)
    {
        builder.AddFile("Server/Server.slnx", RenderSolution());
        builder.AddFile("Server/BuildTag.props", RenderBuildTagProps());
        builder.AddFile("Server/App/Server.App.csproj", RenderProject(spec));
        builder.AddFile("Server/App/Program.cs", RenderProgram(spec));
        builder.AddFile("Server/App/appsettings.json", RenderAppSettings(spec));
        builder.AddFile("Server/App/Game/GameWorldActor.cs", RenderGameWorldActor());
        builder.AddFile("Server/App/Game/GameWorldMessages.cs", RenderGameWorldMessages());
    }

    private static string RenderSolution()
    {
        return """
        <Solution>
          <Folder Name="/Solution Items/">
            <File Path="BuildTag.props" />
          </Folder>
          <Project Path="../Shared/Shared.csproj" />
          <Project Path="App/Server.App.csproj" />
          <Project Path="Hotfix/Server.Hotfix.csproj" />
        </Solution>
        """;
    }

    private static string RenderProject(LakonaProjectSpec spec)
    {
        var arguments = spec.ServerRunArguments;
        var runArguments = arguments.Length == 0
            ? string.Empty
            : $"\n    <RunArguments>{string.Join(' ', arguments)}</RunArguments>";
        var packageReferences = PackageReferenceRenderer.RenderSdkPackageReferences(
            DependencyPlanner.Create(ProjectTarget.ServerApp, spec).PackageReferences);

        return $$"""
        <Project Sdk="Microsoft.NET.Sdk">
          <Import Project="..\BuildTag.props" />

          <PropertyGroup>
            <OutputType>Exe</OutputType>{{runArguments}}
            <TargetFramework>net10.0</TargetFramework>
            <ImplicitUsings>enable</ImplicitUsings>
            <Nullable>enable</Nullable>
            <RootNamespace>Server.App</RootNamespace>
            <AssemblyName>Server.App</AssemblyName>
            <BuildInParallel>false</BuildInParallel>
            <LakonaProjectRole>ServerApp</LakonaProjectRole>
          </PropertyGroup>

          <ItemGroup>
            <ProjectReference Include="..\..\Shared\Shared.csproj" TargetFramework="net10.0">
              <SetTargetFramework>TargetFramework=net10.0</SetTargetFramework>
            </ProjectReference>
          </ItemGroup>

          <ItemGroup>
        {{packageReferences}}
          </ItemGroup>

          <ItemGroup>
            <None Update="appsettings.json" CopyToOutputDirectory="PreserveNewest" />
          </ItemGroup>

          <ItemGroup>
            <AssemblyAttribute Include="System.Reflection.AssemblyMetadataAttribute">
              <_Parameter1>LakonaBuildTag</_Parameter1>
              <_Parameter2>$(LakonaBuildTag)</_Parameter2>
            </AssemblyAttribute>
            <AssemblyAttribute Include="System.Runtime.CompilerServices.InternalsVisibleToAttribute">
              <_Parameter1>Server.Hotfix</_Parameter1>
            </AssemblyAttribute>
          </ItemGroup>
        </Project>
        """;
    }

    private static string RenderBuildTagProps()
    {
        return """
        <Project>
          <PropertyGroup>
            <LakonaBuildTag>Dev1</LakonaBuildTag>
          </PropertyGroup>
        </Project>
        """;
    }

    internal static string RenderProgram(LakonaProjectSpec spec, LakonaProjectSpec? additional = null)
    {
        var secondSerializer = additional != null && SerializerName(additional) != SerializerName(spec);
        static string TransportUsing(LakonaProjectSpec spec) => spec.Transport switch
        {
            TransportKind.Tcp => "using Lakona.Rpc.Transport.Tcp;",
            TransportKind.WebSocket => "using Lakona.Rpc.Transport.WebSocket;",
            TransportKind.Kcp => "using Lakona.Rpc.Transport.Kcp;",
            _ => throw new ArgumentOutOfRangeException(nameof(spec), spec.Transport, null)
        };
        static string SerializerUsing(LakonaProjectSpec spec) => spec.Serializer switch
        {
            SerializerKind.Json => "using Lakona.Rpc.Serializer.Json;",
            SerializerKind.MemoryPack => "using Lakona.Rpc.Serializer.MemoryPack;",
            _ => throw new ArgumentOutOfRangeException(nameof(spec), spec.Serializer, null)
        };
        var membershipUsing = spec.MembershipProvider switch
        {
            MembershipProviderKind.Memory => null,
            MembershipProviderKind.Postgres => "using Lakona.Game.Clustering.Postgres;",
            MembershipProviderKind.Redis => "using Lakona.Game.Clustering.Redis;",
            MembershipProviderKind.MySql => "using Lakona.Game.Clustering.MySql;",
            _ => throw new ArgumentOutOfRangeException(nameof(spec), spec.MembershipProvider, null)
        };
        var membershipRegistration = spec.MembershipProvider switch
        {
            MembershipProviderKind.Memory => null,
            MembershipProviderKind.Postgres =>
                ".AddServices(static (services, configuration) => services.AddLakonaPostgresClustering(configuration))",
            MembershipProviderKind.Redis =>
                ".AddServices(static (services, configuration) => services.AddLakonaRedisClustering(configuration))",
            MembershipProviderKind.MySql =>
                ".AddServices(static (services, configuration) => services.AddLakonaMySqlClustering(configuration))",
            _ => throw new ArgumentOutOfRangeException(nameof(spec), spec.MembershipProvider, null)
        };
        static string TransportRegistration(LakonaProjectSpec spec) => spec.Transport switch
        {
            TransportKind.Tcp => """
                .RegisterEndpointTransport("tcp", static endpoint =>
                    new TcpConnectionAcceptor(endpoint.Port, endpoint.Host))
            """,
            TransportKind.Kcp => """
                .RegisterEndpointTransport("kcp", static endpoint =>
                    new KcpConnectionAcceptor(endpoint.Port, endpoint.Host))
            """,
            TransportKind.WebSocket => """
                .RegisterEndpointTransport("websocket", static async (endpoint, cancellationToken) =>
                    await WsConnectionAcceptor.CreateAsync(
                        endpoint.Port,
                        string.IsNullOrWhiteSpace(endpoint.Path) ? endpoint.GetDefaultPath() : endpoint.Path,
                        endpoint.Host,
                        cancellationToken).ConfigureAwait(false))
            """,
            _ => throw new ArgumentOutOfRangeException(nameof(spec), spec.Transport, null)
        };
        static string Serializer(LakonaProjectSpec spec) => spec.Serializer switch
        {
            SerializerKind.Json when spec.ClientEngine == ClientEngine.Web =>
                "new JsonRpcSerializer(Lakona.Game.Web.WebAssets.JsonOptions())",
            SerializerKind.Json => "new JsonRpcSerializer()",
            SerializerKind.MemoryPack => "new MemoryPackRpcSerializer()",
            _ => throw new ArgumentOutOfRangeException(nameof(spec), spec.Serializer, null)
        };
        static string Registration(LakonaProjectSpec target) =>
            $"    .RegisterEndpointSerializer(\"{SerializerName(target)}\", static () => {Serializer(target)})";
        var transportUsing = TransportUsing(spec);
        var serializerUsing = SerializerUsing(spec);
        var transportRegistration = TransportRegistration(spec);
        var serializerRegistration = Registration(spec);
        if (additional != null && additional.Transport != spec.Transport)
        {
            transportUsing += "\n" + TransportUsing(additional);
            transportRegistration += "\n" + TransportRegistration(additional);
        }
        if (secondSerializer)
        {
            if (additional!.Serializer != spec.Serializer) serializerUsing += "\n" + SerializerUsing(additional);
            serializerRegistration += "\n" + Registration(additional);
        }
        var web = spec.ClientEngine == ClientEngine.Web || additional?.ClientEngine == ClientEngine.Web;
        return $$"""
        using Lakona.Game.Server.Hosting;
        {{(membershipUsing is null ? "" : membershipUsing + "\n")}}{{serializerUsing}}
        {{transportUsing}}
        using Microsoft.Extensions.Logging;

        {{(web ? WebClientRenderer.PreviewStartup : "")}}return await LakonaGameServer.RunAsync(args, static server => server
            {{(membershipRegistration is null ? "" : membershipRegistration + "\n    ")}}.ConfigureLogging(static logging => logging.AddSimpleConsole(options =>
            {
                options.SingleLine = true;
                options.TimestampFormat = "HH:mm:ss ";
            }))
        {{transportRegistration}}
        {{serializerRegistration}});
        """;
    }

    private static string RenderGameWorldActor()
    {
        return """
        using System;
        using System.Collections.Generic;
        using Lakona.Game.Server;
        using Lakona.Game.Server.Actors;
        using Lakona.Game.Server.Hotfix.Timers;

        namespace Server.App.Game
        {
            [NodeRole("game")]
            internal sealed class GameWorldActor : Actor<string>
            {
                internal readonly Dictionary<string, PlayerState> PlayersByName = new(StringComparer.OrdinalIgnoreCase);
                internal readonly Dictionary<string, PlayerState> PlayersByConnection = new(StringComparer.Ordinal);
                internal readonly List<MonsterState> Monsters = new();
                internal readonly List<BulletState> Bullets = new();
                internal long NextPlayerId = 1;
                internal long NextMonsterId = 1;
                internal long NextBulletId = 1;
                internal long Tick;
                internal float SimulationSeconds;
                internal float NextMonsterSpawnSeconds;
                internal TimerId SimulationTimerId;
            }

            internal sealed class PlayerState
            {
                internal long PlayerId;
                internal string Name = "";
                internal string ConnectionId = "";
                internal string SessionOwnerKey = "";
                internal string SessionId = "";
                internal float X;
                internal float Y;
                internal float DirectionX = 1f;
                internal float DirectionY;
                internal float InputX;
                internal float InputY;
                internal int Health;
                internal int Score;
                internal bool IsAlive = true;
                internal bool IsOnline;
                internal float NextShotSeconds;
                internal float RespawnAtSeconds;
            }

            internal sealed class MonsterState
            {
                internal long MonsterId;
                internal float X;
                internal float Y;
                internal int Health;
                internal float NextAttackSeconds;
            }

            internal sealed class BulletState
            {
                internal long BulletId;
                internal long OwnerPlayerId;
                internal float X;
                internal float Y;
                internal float DirectionX;
                internal float DirectionY;
                internal float RemainingSeconds;
            }
        }
        """;
    }

    private static string RenderGameWorldMessages()
    {
        return """
        using MemoryPack;

        namespace Server.App.Game
        {
            public static class GameWorldIds
            {
                public const string Global = "game-world/global";
            }

            [MemoryPackable(GenerateType.VersionTolerant)]
            public sealed partial class GameLoginRequest
            {
                [MemoryPackOrder(0)]
                public string ConnectionId { get; set; } = "";

                [MemoryPackOrder(1)]
                public string PlayerName { get; set; } = "";
            }

            [MemoryPackable(GenerateType.VersionTolerant)]
            public sealed partial class GameAttachSessionRequest
            {
                [MemoryPackOrder(0)]
                public string ConnectionId { get; set; } = "";

                [MemoryPackOrder(1)]
                public string OwnerKey { get; set; } = "";

                [MemoryPackOrder(2)]
                public string SessionId { get; set; } = "";
            }

            [MemoryPackable(GenerateType.VersionTolerant)]
            public sealed partial class GameInputRequest
            {
                [MemoryPackOrder(0)]
                public string ConnectionId { get; set; } = "";

                [MemoryPackOrder(1)]
                public float DirectionX { get; set; }

                [MemoryPackOrder(2)]
                public float DirectionY { get; set; }
            }

            [MemoryPackable(GenerateType.VersionTolerant)]
            public sealed partial class GameDisconnectRequest
            {
                [MemoryPackOrder(0)]
                public string ConnectionId { get; set; } = "";
            }

            [MemoryPackable(GenerateType.VersionTolerant)]
            public sealed partial class GameExpireSessionRequest
            {
                [MemoryPackOrder(0)]
                public string OwnerKey { get; set; } = "";

                [MemoryPackOrder(1)]
                public string SessionId { get; set; } = "";
            }
        }
        """;
    }

    private static string SerializerName(LakonaProjectSpec spec) =>
        spec.ClientEngine == ClientEngine.Web ? "web-json-v1" : ProjectOptionText.ToCliValue(spec.Serializer);

    private static string RenderAppSettings(LakonaProjectSpec spec)
    {
        var endpoint = new Dictionary<string, object?>
        {
            ["Transport"] = ProjectOptionText.ToCliValue(spec.Transport),
            ["Serializer"] = SerializerName(spec),
            ["Host"] = "127.0.0.1",
            ["Port"] = 20000,
            ["ReliablePush"] = false,
            ["RpcServices"] = new[] { "*" }
        };
        if (spec.Transport == TransportKind.WebSocket)
        {
            endpoint["Path"] = "/ws";
        }

        var lakonaSettings = new Dictionary<string, object?>
        {
            ["Logging"] = new Dictionary<string, object?>
            {
                ["Rpc"] = new Dictionary<string, object?> { ["IncludePayload"] = false },
                ["ClusterRpc"] = new Dictionary<string, object?> { ["IncludePayload"] = false }
            },
            ["Node"] = new Dictionary<string, object?>
            {
                ["Id"] = "dev-1",
                ["Roles"] = new[] { "game" }
            },
            ["Sessions"] = new Dictionary<string, object?>
            {
                ["ResumeWindowSeconds"] = 60
            },
            ["Hotfix"] = new Dictionary<string, object?>
            {
                ["DebugWatcher"] = "On"
            },
            ["Management"] = new Dictionary<string, object?>
            {
                ["Http"] = new Dictionary<string, object?>
                {
                    ["Host"] = "127.0.0.1",
                    ["Port"] = 20080
                },
                ["Admin"] = new Dictionary<string, object?>
                {
                    ["Enabled"] = true,
                    ["RequireLoopback"] = true
                }
            },
            ["Health"] = new Dictionary<string, object?>
            {
                ["Enabled"] = true,
                ["RequireLoopback"] = true
            },
            ["Endpoints"] = new[] { endpoint }
        };

        var settings = new Dictionary<string, object?>
        {
            ["Lakona"] = lakonaSettings,
            ["Logging"] = new Dictionary<string, object?>
            {
                ["LogLevel"] = new Dictionary<string, object?>
                {
                    ["Lakona.Game.Hotfix"] = "Information",
                    ["Lakona.Game.Rpc"] = "Information",
                    ["Lakona.Game.Cluster.Rpc"] = "Warning"
                }
            }
        };

        if (spec.MembershipProvider != MembershipProviderKind.Memory)
        {
            var provider = spec.MembershipProvider switch
            {
                MembershipProviderKind.Postgres => (Name: "Postgres", Connection: "LakonaClusterPostgres",
                    Value: "Host=127.0.0.1;Port=5432;Database=lakona_cluster;Username=lakona;Password=change-me"),
                MembershipProviderKind.Redis => (Name: "Redis", Connection: "LakonaClusterRedis",
                    Value: "127.0.0.1:6379,abortConnect=false"),
                MembershipProviderKind.MySql => (Name: "MySql", Connection: "LakonaClusterMySql",
                    Value: "Server=127.0.0.1;Port=3306;Database=lakona_cluster;User ID=lakona;Password=change-me"),
                _ => throw new ArgumentOutOfRangeException(nameof(spec), spec.MembershipProvider, null)
            };
            settings["ConnectionStrings"] = new Dictionary<string, object?>
            {
                [provider.Connection] = provider.Value
            };
            lakonaSettings["Cluster"] = new Dictionary<string, object?>
            {
                ["Endpoint"] = "tcp://127.0.0.1:21001",
                ["Membership"] = new Dictionary<string, object?>
                {
                    ["Provider"] = provider.Name,
                    ["ConnectionStringName"] = provider.Connection
                }
            };
        }

        return System.Text.Json.JsonSerializer.Serialize(settings, ServerAppJsonContext.Default.AppSettings);
    }
}
