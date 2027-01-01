using Xunit;
using YamlDotNet.RepresentationModel;

namespace Lakona.RepositoryGuards.Tests;

public sealed class MembershipProviderValidationRepositoryTests
{
    private const string RequiredEnvironmentVariable = "LAKONA_REQUIRE_MEMBERSHIP_PROVIDER_TESTS";

    [Fact]
    public void DailyValidation_RunsTheCompleteProcessFixtureOnceOutsideMatrices()
    {
        var workflows = Path.Combine(RepositoryRoot.Find(), ".github", "workflows");
        var commands = new List<string>();
        foreach (var file in Directory.EnumerateFiles(workflows)
                     .Where(path => Path.GetExtension(path) is ".yml" or ".yaml"))
        {
            using var reader = File.OpenText(file);
            var yaml = new YamlStream();
            yaml.Load(reader);
            var jobs = (YamlMappingNode)Assert.Single(yaml.Documents).RootNode["jobs"];
            foreach (var job in jobs.Children.Values.Cast<YamlMappingNode>())
            {
                if (!job.Children.TryGetValue("steps", out var steps)) continue;
                foreach (var step in ((YamlSequenceNode)steps).Children.Cast<YamlMappingNode>())
                {
                    if (!step.Children.TryGetValue("run", out var run)) continue;
                    foreach (var command in run.ToString().Split('\n'))
                    {
                        if (!command.Contains("test-actor-shutdown-processes.ps1", StringComparison.Ordinal)) continue;
                        Assert.Equal("daily-validation.yml", Path.GetFileName(file));
                        Assert.False(job.Children.ContainsKey("strategy"));
                        Assert.False(step.Children.ContainsKey("continue-on-error"));
                        commands.Add(command);
                    }
                }
            }
        }

        Assert.Contains("-Scenario all", Assert.Single(commands), StringComparison.Ordinal);
    }

    [Fact]
    public void DailyValidation_RunsEveryMembershipProviderAgainstTheSharedContract()
    {
        var root = RepositoryRoot.Find();
        var workflow = File.ReadAllText(Path.Combine(root, ".github", "workflows", "daily-validation.yml"));
        var regularWorkflow = File.ReadAllText(Path.Combine(root, ".github", "workflows", "publish-nuget.yml"));

        AssertProvider(root, workflow, "InMemory", "InMemory", "InMemoryMembershipTableTests", null, null);
        AssertProvider(root, workflow, "Postgres", "PostgreSQL", "PostgresMembershipTableTests", "postgres", "LAKONA_TEST_POSTGRES_CONNECTION");
        AssertProvider(root, workflow, "Redis", "Redis", "RedisMembershipTableTests", "redis", "LAKONA_TEST_REDIS_CONNECTION");
        AssertProvider(root, workflow, "MySql", "MySQL", "MySqlMembershipTableTests", "mysql", "LAKONA_TEST_MYSQL_CONNECTION");
        Assert.Equal(3, workflow.Split(RequiredEnvironmentVariable, StringSplitOptions.None).Length - 1);
        Assert.DoesNotContain(RequiredEnvironmentVariable, regularWorkflow, StringComparison.Ordinal);
        Assert.Contains("-Suite MembershipPermissions -ArtifactsPath artifacts/test", workflow, StringComparison.Ordinal);
        Assert.Contains("LAKONA_TEST_MEMBERSHIP_PERMISSIONS: true", workflow, StringComparison.Ordinal);
        Assert.DoesNotContain("LAKONA_TEST_MEMBERSHIP_PERMISSIONS", regularWorkflow, StringComparison.Ordinal);
    }

    [Fact]
    public void GodotValidation_GeneratesThePostgresMembershipConfiguration()
    {
        var root = RepositoryRoot.Find();
        var validationScript = File.ReadAllText(Path.Combine(
            root,
            "scripts",
            "game",
            "ci",
            "verify-lakona-tool-godot.ps1"));

        // Check the arguments of the scaffold invocation, allowing line wrapping and either quote style.
        Assert.Matches(
            """-ArgumentList\s+@\(\s*['"]new['"]\s*,[^)]*['"]--membership-provider['"]\s*,\s*['"]postgres['"]\s*[,)]""",
            validationScript);
        Assert.DoesNotContain(
            "\"add\", $serverProject, \"package\", \"Lakona.Game.Clustering.Postgres\"",
            validationScript,
            StringComparison.Ordinal);
        Assert.DoesNotContain(
            "Generated Server.App Program.cs does not expose the expected service-registration block.",
            validationScript,
            StringComparison.Ordinal);
    }

    private static void AssertProvider(
        string root,
        string workflow,
        string category,
        string displayName,
        string testClass,
        string? service,
        string? connectionVariable)
    {
        var source = File.ReadAllText(Path.Combine(
            root,
            "tests",
            "Lakona.Game.Cluster.Tests",
            $"{testClass}.cs"));

        Assert.Contains($"class {testClass} : MembershipTableContractTests", source, StringComparison.Ordinal);
        Assert.Contains($"[Trait(\"Category\", \"{category}Integration\")]", source, StringComparison.Ordinal);
        Assert.Contains($"Run mandatory {displayName} Membership contract", workflow, StringComparison.Ordinal);
        Assert.Contains($"-Suite {category} -ArtifactsPath", workflow, StringComparison.Ordinal);

        if (service is not null)
        {
            Assert.Contains($"      {service}:", workflow, StringComparison.Ordinal);
        }

        if (connectionVariable is not null)
        {
            Assert.Contains($"-Suite {category} -ArtifactsPath artifacts/test -ContractResult $env:MEMBERSHIP_CONTRACT", workflow, StringComparison.Ordinal);
            Assert.Contains(connectionVariable, source, StringComparison.Ordinal);
            Assert.Contains($"          {connectionVariable}:", workflow, StringComparison.Ordinal);
        }
    }
}
