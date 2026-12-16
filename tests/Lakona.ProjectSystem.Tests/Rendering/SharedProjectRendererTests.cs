using Lakona.ProjectSystem.Generation.Domain;
using Lakona.ProjectSystem.Generation.Planning;
using Lakona.ProjectSystem.Generation.Rendering.Shared;
using Xunit;

namespace Lakona.ProjectSystem.Tests.Rendering;

public sealed class SharedProjectRendererTests
{
    [Fact]
    public void AddFiles_UnityMemoryPack_EmitsArenaContracts()
    {
        var plan = Render(Spec(ClientEngine.Unity, SerializerKind.MemoryPack));

        var project = AssertPath(plan, "Shared/Shared.csproj").Content;
        Assert.Contains("<LakonaProjectRole>Shared</LakonaProjectRole>", project, StringComparison.Ordinal);
        Assert.Contains("<TargetFrameworks>netstandard2.1;net10.0</TargetFrameworks>", project, StringComparison.Ordinal);
        Assert.DoesNotContain("Lakona.Rpc.Serializer.MemoryPack", project, StringComparison.Ordinal);
        Assert.Contains("MemoryPack.Generator", project, StringComparison.Ordinal);

        var protocols = AssertPath(plan, "Shared/Contracts/Game/GameProtocols.cs").Content;
        Assert.Contains("interface IGameService", protocols, StringComparison.Ordinal);
        Assert.Contains("ValueTask<LoginReply> LoginAsync", protocols, StringComparison.Ordinal);
        Assert.Contains("ValueTask SubmitInputAsync", protocols, StringComparison.Ordinal);
        Assert.DoesNotContain("GetWorldAsync", protocols, StringComparison.Ordinal);
        Assert.Contains("void OnWorldUpdated", protocols, StringComparison.Ordinal);

        var messages = AssertPath(plan, "Shared/Contracts/Game/GameMessages.cs").Content;
        Assert.Contains("[MemoryPackable(GenerateType.VersionTolerant)]", messages, StringComparison.Ordinal);
        Assert.Contains("public long PlayerId", messages, StringComparison.Ordinal);
        Assert.Contains("public List<PlayerSnapshot> Players", messages, StringComparison.Ordinal);
        Assert.Contains("public List<MonsterSnapshot> Monsters", messages, StringComparison.Ordinal);
        Assert.Contains("public List<BulletSnapshot> Bullets", messages, StringComparison.Ordinal);
        Assert.Contains("public float DirectionX", messages, StringComparison.Ordinal);
        Assert.Contains("public float DirectionY", messages, StringComparison.Ordinal);
        Assert.DoesNotContain("WorldQuery", messages, StringComparison.Ordinal);
        Assert.DoesNotContain("Chat", messages, StringComparison.Ordinal);
        AssertPath(plan, "Shared/Contracts/RpcContractIds.cs");
    }

    [Fact]
    public void AddFiles_GodotJson_UsesGodotFrameworksAndMemoryPackForClusterActorContracts()
    {
        var plan = Render(Spec(ClientEngine.Godot, SerializerKind.Json));
        var project = AssertPath(plan, "Shared/Shared.csproj").Content;
        Assert.Contains("<LakonaProjectRole>Shared</LakonaProjectRole>", project, StringComparison.Ordinal);
        Assert.Contains("<TargetFrameworks>net8.0;net10.0</TargetFrameworks>", project, StringComparison.Ordinal);
        Assert.Contains("MemoryPack.Generator", project, StringComparison.Ordinal);
        Assert.Contains(
            "[MemoryPackable(GenerateType.VersionTolerant)]",
            AssertPath(plan, "Shared/Contracts/Game/GameMessages.cs").Content,
            StringComparison.Ordinal);
    }

    private static GenerationPlan Render(LakonaProjectSpec spec)
    {
        var builder = new GenerationPlanBuilder("Root");
        new SharedProjectRenderer().AddFiles(spec, builder);
        return builder.Build();
    }

    private static LakonaProjectSpec Spec(ClientEngine engine, SerializerKind serializer) =>
        new ProjectSpecTestFactory().Create(new ProjectSpecTestOptions("MyGame", ".", engine, TransportKind.Kcp, serializer, NuGetForUnitySource.OpenUpm, DeploymentProfile.None));

    private static GeneratedFile AssertPath(GenerationPlan plan, string relativePath) =>
        Assert.Single(plan.Files, file => file.RelativePath == relativePath);
}
