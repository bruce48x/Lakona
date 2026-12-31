using Lakona.ProjectSystem.Generation.Domain;
using Lakona.ProjectSystem.Generation.Planning;
using Lakona.ProjectSystem.Generation.Rendering.Server;
using Xunit;

namespace Lakona.ProjectSystem.Tests.Rendering;

public sealed class HotfixRendererTests
{
    [Fact]
    public void AddFiles_EmitsServerAuthoritativeArenaSlice()
    {
        var plan = Render();

        var service = AssertPath(plan, "Server/Hotfix/Game/GameService.cs").Content;
        Assert.Contains("[HotfixService(typeof(IGameService))]", service, StringComparison.Ordinal);
        Assert.Contains("Name must contain 1 to 20 characters", service, StringComparison.Ordinal);
        Assert.Contains("static behavior => behavior.LoginAsync", service, StringComparison.Ordinal);
        Assert.Contains("static behavior => behavior.SubmitInputAsync", service, StringComparison.Ordinal);
        Assert.DoesNotContain("GetWorldAsync", service, StringComparison.Ordinal);
        Assert.Contains("StartSessionAsync", service, StringComparison.Ordinal);
        Assert.Contains("static behavior => behavior.AttachSessionAsync", service, StringComparison.Ordinal);
        Assert.DoesNotContain("CancellationToken", service, StringComparison.Ordinal);

        var behavior = AssertPath(plan, "Server/Hotfix/Game/GameWorldBehavior.cs").Content;
        Assert.Contains("[HotfixBehaviorOf(typeof(GameWorldActor))]", behavior, StringComparison.Ordinal);
        Assert.Contains("internal sealed partial class GameWorldBehavior", behavior, StringComparison.Ordinal);
        Assert.Contains("That name is already in use.", behavior, StringComparison.Ordinal);
        Assert.Contains("This connection is already logged in.", behavior, StringComparison.Ordinal);
        Assert.Contains("player.IsOnline = false", behavior, StringComparison.Ordinal);
        Assert.Contains("MonsterSpawnIntervalSeconds", behavior, StringComparison.Ordinal);
        Assert.Contains("UpdateMonsters", behavior, StringComparison.Ordinal);
        Assert.Contains("UpdateBullets", behavior, StringComparison.Ordinal);
        Assert.Contains("DamagePlayer", behavior, StringComparison.Ordinal);
        Assert.Contains("var halfScore = (victim.Score + 1) / 2", behavior, StringComparison.Ordinal);
        Assert.Contains("attacker.Score += halfScore", behavior, StringComparison.Ordinal);
        Assert.Contains("RespawnAtSeconds", behavior, StringComparison.Ordinal);
        Assert.Contains("Where(static player => player.IsOnline)", behavior, StringComparison.Ordinal);
        Assert.Contains("static (GameWorldBehavior behavior) => behavior.OnTimerAsync", behavior, StringComparison.Ordinal);
        Assert.DoesNotContain("self.Tick % 2", behavior, StringComparison.Ordinal);
        Assert.DoesNotContain("IGameCallback? Callback", behavior, StringComparison.Ordinal);

        Assert.Contains("[ActorTimer]", behavior, StringComparison.Ordinal);
        Assert.Contains("OnWorldUpdated", behavior, StringComparison.Ordinal);
        Assert.Contains("ForSession<IGameCallback>", behavior, StringComparison.Ordinal);
        Assert.DoesNotContain(plan.Files, file => file.RelativePath.EndsWith("/GameWorldTimer.cs", StringComparison.Ordinal));
        var rules = AssertPath(plan, "Server/Hotfix/Game/GameRules.cs").Content;
        Assert.Contains("MonsterSpawnIntervalSeconds = 3f", rules, StringComparison.Ordinal);
        Assert.Contains("RespawnDelaySeconds = 5f", rules, StringComparison.Ordinal);
        Assert.Contains("MonsterKillScore = 10", rules, StringComparison.Ordinal);
        Assert.Contains("MaxMonsters = 50", rules, StringComparison.Ordinal);
        Assert.Contains("MonsterSpeed = 1.25f", rules, StringComparison.Ordinal);

        var lifecycle = AssertPath(plan, "Server/Hotfix/Game/GameSessionLifecycle.cs").Content;
        Assert.Contains("SessionDisconnectedAsync", lifecycle, StringComparison.Ordinal);
        Assert.Contains("public GameSessionLifecycle(ActorAccess actors)", lifecycle, StringComparison.Ordinal);
        Assert.DoesNotContain("call.Services", lifecycle, StringComparison.Ordinal);
        Assert.Contains("static behavior => behavior.DisconnectAsync", lifecycle, StringComparison.Ordinal);
        Assert.Contains("SessionExpiredAsync", lifecycle, StringComparison.Ordinal);
        Assert.DoesNotContain("CancellationToken", lifecycle, StringComparison.Ordinal);

        var startup = AssertPath(plan, "Server/Hotfix/HotfixStartup.cs").Content;
        Assert.Contains("actors.RegisterStartup<GameWorldActor, string>", startup, StringComparison.Ordinal);
        Assert.DoesNotContain("HotfixConfigureServices", startup, StringComparison.Ordinal);

        var project = AssertPath(plan, "Server/Hotfix/Server.Hotfix.csproj").Content;
        Assert.Contains("""<Import Project="..\BuildTag.props" />""", project, StringComparison.Ordinal);
        Assert.Contains("<LakonaProjectRole>Hotfix</LakonaProjectRole>", project, StringComparison.Ordinal);
        var targets = AssertPath(plan, "Server/Hotfix/Lakona.Hotfix.targets").Content;
        Assert.Contains("Lakona.Hotfix.targets", project);
        Assert.Contains("ReferenceCopyLocalPaths", targets);
        Assert.Contains("LakonaHotfixReload", targets);
        Assert.Contains("SkipCopyHotfixOutput", targets);
        Assert.Contains("LakonaBuildTag", targets);
        Assert.DoesNotContain("App\\bin", targets);
        Assert.DoesNotContain("LakonaHotfixProject", project, StringComparison.Ordinal);
        Assert.DoesNotContain("LakonaHotfixGenerateStableRpcServices", project, StringComparison.Ordinal);
        Assert.DoesNotContain("<CompilerVisibleProperty", project, StringComparison.Ordinal);
        Assert.DoesNotContain("Chat", string.Join('\n', plan.Files.Select(file => file.RelativePath)), StringComparison.Ordinal);
    }

    private static GenerationPlan Render()
    {
        var spec = new ProjectSpecTestFactory().Create(new ProjectSpecTestOptions("MyGame", ".", ClientEngine.Unity, TransportKind.Kcp, SerializerKind.MemoryPack, NuGetForUnitySource.OpenUpm, DeploymentProfile.None));
        var builder = new GenerationPlanBuilder("Root");
        new HotfixRenderer().AddFiles(spec, builder);
        return builder.Build();
    }

    private static GeneratedFile AssertPath(GenerationPlan plan, string relativePath) =>
        Assert.Single(plan.Files, file => file.RelativePath == relativePath);
}
