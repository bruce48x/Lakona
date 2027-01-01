using Lakona.VersionGuard.PackageVersions;
using Lakona.VersionGuard.ProjectSystemConsumers;
using Lakona.VersionGuard;
using Xunit;

namespace Lakona.RepositoryGuards.Tests.PackageVersions;

public sealed class PackageVersionGraphFixtureTests
{
    [Fact]
    public void PackageProjectReader_LoadsPackableProjectsAndEdges()
    {
        using var fixture = new TemporaryDirectory();
        fixture.WriteFile("src/A/A.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <PackageId>A</PackageId>
                <Version>1.0.0</Version>
              </PropertyGroup>
              <ItemGroup>
                <ProjectReference Include="..\B\B.csproj" />
              </ItemGroup>
            </Project>
            """);
        fixture.WriteFile("src/B/B.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <PackageId>B</PackageId>
                <Version>2.0.0</Version>
              </PropertyGroup>
            </Project>
            """);

        var projects = PackageProjectReader.Read(ReadProjects(fixture.Root));

        var a = Assert.Single(projects, project => project.PackageId == "A");
        Assert.Equal("1.0.0", a.Version);
        Assert.Contains(a.ProjectReferences, reference => reference.EndsWith("src/B/B.csproj", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(projects, project => project.PackageId == "B" && project.Version == "2.0.0");
    }

    [Fact]
    public void PackageProjectReader_NormalizesMsBuildBackslashPathsOnAllPlatforms()
    {
        using var fixture = new TemporaryDirectory();
        fixture.WriteFile("src/A/A.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <PackageId>A</PackageId>
                <Version>1.0.0</Version>
              </PropertyGroup>
              <ItemGroup>
                <ProjectReference Include="..\B\B.csproj" />
                <Compile Include="..\Shared.cs" Link="Shared.cs" />
              </ItemGroup>
              <Target Name="GenerateVersions">
                <XmlPeek
                  XmlInputPath="$(MSBuildProjectDirectory)\..\B\B.csproj"
                  Query="/Project/PropertyGroup/Version/text()" />
              </Target>
            </Project>
            """);
        fixture.WriteFile("src/B/B.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <PackageId>B</PackageId>
                <Version>1.0.0</Version>
              </PropertyGroup>
            </Project>
            """);
        fixture.WriteFile("src/Shared.cs", "internal static class SharedMarker { }");

        var projects = PackageProjectReader.Read(ReadProjects(fixture.Root));

        var a = Assert.Single(projects, project => project.PackageId == "A");
        var expectedB = PackageProjectReader.NormalizePath(Path.Combine(fixture.Root, "src", "B", "B.csproj"));
        var expectedShared = PackageProjectReader.NormalizePath(Path.Combine(fixture.Root, "src", "Shared.cs"));
        Assert.Contains(expectedB, a.ProjectReferences);
        Assert.Contains(expectedB, a.VersionSourceReferences);
        Assert.Contains(expectedShared, a.PackedInputPaths);
    }

    [Fact]
    public void PackageProjectReader_IgnoresNonPackableProjects()
    {
        using var fixture = new TemporaryDirectory();
        fixture.WriteFile("src/A/A.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <PackageId>A</PackageId>
                <Version>1.0.0</Version>
                <IsPackable>false</IsPackable>
              </PropertyGroup>
            </Project>
            """);

        var projects = PackageProjectReader.Read(ReadProjects(fixture.Root));

        Assert.Empty(projects);
    }

    [Fact]
    public void PackageVersionGuard_RequiresDirectConsumerBumpWhenDependencyVersionChanges()
    {
        var baseProjects = new[]
        {
            Project("src/A/A.csproj", "A", "1.0.0", "src/B/B.csproj"),
            Project("src/B/B.csproj", "B", "1.0.0")
        };
        var headProjects = new[]
        {
            Project("src/A/A.csproj", "A", "1.0.0", "src/B/B.csproj"),
            Project("src/B/B.csproj", "B", "1.1.0")
        };

        var result = PackageVersionGuard.Evaluate(baseProjects, headProjects, changedPaths: ["src/B/B.csproj"]);

        Assert.Contains(result.Failures, failure => failure.PackageId == "A" && failure.Reason.Contains("A -> B", StringComparison.Ordinal));
    }

    [Fact]
    public void PackageVersionGuard_PropagatesTransitivelyThroughConsumers()
    {
        var baseProjects = new[]
        {
            Project("src/A/A.csproj", "A", "1.0.0", "src/B/B.csproj"),
            Project("src/B/B.csproj", "B", "1.0.0", "src/C/C.csproj"),
            Project("src/C/C.csproj", "C", "1.0.0")
        };
        var headProjects = new[]
        {
            Project("src/A/A.csproj", "A", "1.0.0", "src/B/B.csproj"),
            Project("src/B/B.csproj", "B", "1.1.0", "src/C/C.csproj"),
            Project("src/C/C.csproj", "C", "1.1.0")
        };

        var result = PackageVersionGuard.Evaluate(baseProjects, headProjects, changedPaths: ["src/C/C.csproj"]);

        Assert.Contains(result.Failures, failure => failure.PackageId == "A" && failure.Reason.Contains("A -> B -> C", StringComparison.Ordinal));
        Assert.DoesNotContain(result.Failures, failure => failure.PackageId == "B");
    }

    [Fact]
    public void PackageVersionGuard_VisitsEachConsumerOnceEvenWhenTheGraphContainsACycle()
    {
        var projects = new[]
        {
            Project("src/A/A.csproj", "A", "1.0.0", "src/B/B.csproj"),
            Project("src/B/B.csproj", "B", "1.0.0", "src/A/A.csproj"),
            Project("src/C/C.csproj", "C", "1.0.0", "src/A/A.csproj", "src/B/B.csproj")
        };
        var result = PackageVersionGuard.Evaluate(projects, projects, ["src/A/A.cs"]);
        Assert.Equal(["A", "B", "C"], result.Failures.Select(failure => failure.PackageId));
    }

    [Fact]
    public void PackageVersionGuard_MultipleRootsMeetAtAnAlreadyBumpedDiamond()
    {
        var a = Project("src/A/A.csproj", "A", "1.0.0");
        var b = Project("src/B/B.csproj", "B", "1.0.0");
        var left = Project("src/Left/Left.csproj", "Left", "1.0.0", a.ProjectPath)
            with { VersionSourceReferences = [a.ProjectPath] };
        var right = Project("src/Right/Right.csproj", "Right", "1.0.0", a.ProjectPath, b.ProjectPath);
        var middle = Project("src/Middle/Middle.csproj", "Middle", "1.0.0", left.ProjectPath, right.ProjectPath);
        var leaf = Project("src/Leaf/Leaf.csproj", "Leaf", "1.0.0", versionSources: [middle.ProjectPath]);
        var baseline = new[] { a, b, left, right, middle, leaf };
        var candidate = new[] { a, b, left, right, middle with { Version = "1.1.0" }, leaf };
        var graph = PackageGraph.Create(candidate);

        Assert.Equal([left.ProjectPath, right.ProjectPath], graph.ConsumersOf(a.ProjectPath));
        var visits = graph.PropagateFrom([a.ProjectPath, b.ProjectPath, a.ProjectPath]).ToArray();
        Assert.Equal(candidate.Select(project => project.ProjectPath), visits.Select(visit => visit.Path));
        Assert.Equal(a.ProjectPath, visits[^1].Root);
        var result = PackageVersionGuard.Evaluate(baseline, candidate, ["src/A/A.cs", "src/B/B.cs"]);
        Assert.Equal(["A", "B", "Leaf", "Left", "Right"], result.Failures.Select(item => item.PackageId));
        var failure = Assert.Single(result.Failures, item => item.PackageId == "Leaf");
        Assert.Contains("Leaf -> Middle -> Left -> A", failure.Reason, StringComparison.Ordinal);
        Assert.DoesNotContain("cycle", failure.Reason, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void PackageVersionGuard_UsesTheCurrentRangeEvenWhenOtherVersionsAlreadyChanged()
    {
        var a = Project("src/A/A.csproj", "A", "1.0.0");
        var b = Project("src/B/B.csproj", "B", "1.0.0");
        var middle = Project("src/M/M.csproj", "M", "1.0.0", a.ProjectPath, b.ProjectPath);
        var leaf = Project("src/C/C.csproj", "C", "1.0.0", middle.ProjectPath);
        var baseline = new[] { a, b, middle, leaf };
        var candidate = new[] { a with { Version = "1.0.1" }, b, middle with { Version = "1.0.1" }, leaf };

        Assert.Empty(PackageVersionGuard.Evaluate(baseline, candidate, []).Failures);
        var result = PackageVersionGuard.Evaluate(baseline, candidate, ["src/B/B.cs"]);
        Assert.Equal(["B", "C"], result.Failures.Select(item => item.PackageId));
        Assert.Contains("C -> M -> B", result.Failures[1].Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void PackageVersionGuard_VisitsASelfReferenceOnceAndDiagnosesTheCycle()
    {
        var project = Project("src/A/A.csproj", "A", "1.0.0", versionSources: ["src/A/A.csproj"]);
        var graph = PackageGraph.Create([project]);
        Assert.Single(graph.PropagateFrom([project.ProjectPath]));
        var result = PackageVersionGuard.Evaluate([project], [project], ["src/A/A.cs"]);
        Assert.Contains("cycle: A -> A", Assert.Single(result.Failures).Reason, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void PackageVersionGuard_ExplainsVersionSourceCyclesOnlyOnExistingFailures()
    {
        var a = Project("src/A/A.csproj", "A", "1.0.0", versionSources: ["src/B/B.csproj"]);
        var b = Project("src/B/B.csproj", "B", "1.0.0", versionSources: [a.ProjectPath]);
        var c = Project("src/C/C.csproj", "C", "1.0.0", b.ProjectPath);
        var baseline = new[] { a, b, c };
        var result = PackageVersionGuard.Evaluate(baseline, baseline, ["src/A/A.cs"]);
        Assert.Equal(["A", "B", "C"], result.Failures.Select(item => item.PackageId));
        Assert.Contains("cycle: A -> B -> A", result.Failures[0].Reason, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("cycle: B -> A -> B", result.Failures[1].Reason, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("C -> B -> A", result.Failures[2].Reason, StringComparison.Ordinal);
        Assert.DoesNotContain("cycle", result.Failures[2].Reason, StringComparison.OrdinalIgnoreCase);

        var bumped = baseline.Select(project => project with { Version = "1.0.1" }).ToArray();
        Assert.Empty(PackageVersionGuard.Evaluate(baseline, bumped, ["src/A/A.cs"]).Failures);
        Assert.Empty(PackageVersionGuard.Evaluate(baseline, baseline, []).Failures);
    }

    [Fact]
    public void PackageVersionGuard_UsesVersionSourceEdges()
    {
        var baseProjects = new[]
        {
            Project("src/Tool/Tool.csproj", "Tool", "1.0.0", versionSources: ["src/Runtime/Runtime.csproj"]),
            Project("src/Runtime/Runtime.csproj", "Runtime", "1.0.0")
        };
        var headProjects = new[]
        {
            Project("src/Tool/Tool.csproj", "Tool", "1.0.0", versionSources: ["src/Runtime/Runtime.csproj"]),
            Project("src/Runtime/Runtime.csproj", "Runtime", "1.1.0")
        };

        var result = PackageVersionGuard.Evaluate(baseProjects, headProjects, changedPaths: ["src/Runtime/Runtime.csproj"]);

        Assert.Contains(result.Failures, failure => failure.PackageId == "Tool" && failure.Reason.Contains("Tool -> Runtime", StringComparison.Ordinal));
    }

    [Fact]
    public void PackageVersionGuard_TreatsDirectoryBuildPropsAsAllPackagesChanged()
    {
        var baseProjects = new[]
        {
            Project("src/A/A.csproj", "A", "1.0.0"),
            Project("src/B/B.csproj", "B", "1.0.0")
        };
        var headProjects = new[]
        {
            Project("src/A/A.csproj", "A", "1.0.0"),
            Project("src/B/B.csproj", "B", "1.1.0")
        };

        var result = PackageVersionGuard.Evaluate(baseProjects, headProjects, changedPaths: [PackageProjectReader.NormalizePath("Directory.Build.props")]);

        Assert.Contains(result.Failures, failure => failure.PackageId == "A");
        Assert.DoesNotContain(result.Failures, failure => failure.PackageId == "B");
    }

    [Fact]
    public void PackageVersionGuard_DoesNotTreatNestedDirectoryBuildPropsAsRepositoryLevelInput()
    {
        var baseProjects = new[]
        {
            Project("src/A/A.csproj", "A", "1.0.0"),
            Project("src/B/B.csproj", "B", "1.0.0")
        };
        var headProjects = new[]
        {
            Project("src/A/A.csproj", "A", "1.0.0"),
            Project("src/B/B.csproj", "B", "1.0.0")
        };

        var result = PackageVersionGuard.Evaluate(
            baseProjects,
            headProjects,
            changedPaths: [PackageProjectReader.NormalizePath("samples/Game.Unity.MMO/Shared/Directory.Build.props")]);

        Assert.Empty(result.Failures);
    }

    [Fact]
    public void PackageVersionGuard_DoesNotRequireBumpWhenDependencyUnchanged()
    {
        var baseProjects = new[]
        {
            Project("src/A/A.csproj", "A", "1.0.0", "src/B/B.csproj"),
            Project("src/B/B.csproj", "B", "1.0.0")
        };
        var headProjects = new[]
        {
            Project("src/A/A.csproj", "A", "1.0.0", "src/B/B.csproj"),
            Project("src/B/B.csproj", "B", "1.0.0")
        };

        var result = PackageVersionGuard.Evaluate(
            baseProjects,
            headProjects,
            changedPaths: [PackageProjectReader.NormalizePath("src/Unrelated/Unrelated.cs")]);

        Assert.Empty(result.Failures);
    }

    [Fact]
    public void PackageVersionGuard_RequiresBumpWhenLinkedPackedInputChanges()
    {
        var sharedPath = PackageProjectReader.NormalizePath("src/Shared.cs");
        var baseProjects = new[]
        {
            ProjectWithPackedInputs("src/A/A.csproj", "A", "1.0.0", sharedPath)
        };
        var headProjects = new[]
        {
            ProjectWithPackedInputs("src/A/A.csproj", "A", "1.0.0", sharedPath)
        };

        var result = PackageVersionGuard.Evaluate(baseProjects, headProjects, changedPaths: [sharedPath]);

        Assert.Contains(result.Failures, failure => failure.PackageId == "A");
    }

    [Fact]
    public void PackageVersionGuard_DoesNotApplyProjectSystemConsumerPolicy()
    {
        var baseProjects = new[]
        {
            Project("src/Lakona.Tool/Lakona.Tool.csproj", "Lakona.Tool", "1.0.0"),
            Project("src/A/A.csproj", "A", "1.0.0")
        };
        var headProjects = new[]
        {
            Project("src/Lakona.Tool/Lakona.Tool.csproj", "Lakona.Tool", "1.0.0"),
            Project("src/A/A.csproj", "A", "1.1.0")
        };

        var result = PackageVersionGuard.Evaluate(baseProjects, headProjects, changedPaths: [PackageProjectReader.NormalizePath("src/A/A.cs")]);

        Assert.DoesNotContain(result.Failures, failure => failure.PackageId == "Lakona.Tool");
    }

    [Fact]
    public void PackageProjectReader_IgnoresSuppressedProjectReferences()
    {
        using var fixture = new TemporaryDirectory();
        fixture.WriteFile("src/A/A.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <PackageId>A</PackageId>
                <Version>1.0.0</Version>
              </PropertyGroup>
              <ItemGroup>
                <ProjectReference Include="..\B\B.csproj" PrivateAssets="all" ReferenceOutputAssembly="false" />
              </ItemGroup>
            </Project>
            """);
        fixture.WriteFile("src/B/B.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <PackageId>B</PackageId>
                <Version>1.0.0</Version>
              </PropertyGroup>
            </Project>
            """);

        var projects = PackageProjectReader.Read(ReadProjects(fixture.Root));

        var a = Assert.Single(projects, project => project.PackageId == "A");
        Assert.Empty(a.ProjectReferences);
    }

    [Fact]
    public void PackageInputProject_RequiresOwningPackageVersionBumpWhenInternalAssemblyChanges()
    {
        using var fixture = new TemporaryDirectory();
        fixture.WriteFile("src/A/A.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <PackageId>A</PackageId>
                <Version>1.0.0</Version>
              </PropertyGroup>
              <ItemGroup>
                <PackageInputProject Include="..\B\B.csproj" />
              </ItemGroup>
            </Project>
            """);
        fixture.WriteFile("src/B/B.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <IsPackable>false</IsPackable>
              </PropertyGroup>
            </Project>
            """);

        var projects = PackageProjectReader.Read(ReadProjects(fixture.Root));
        var changedSource = PackageProjectReader.NormalizePath(Path.Combine(
            fixture.Root,
            "src",
            "B",
            "Contract.cs"));

        var result = PackageVersionGuard.Evaluate(projects, projects, [changedSource]);

        Assert.Contains(result.Failures, failure => failure.PackageId == "A");
    }

    [Fact]
    public void GitChangeSetReader_KeepsEarlierPackageChangesVisibleWhenHeadBumpsTool()
    {
        using var fixture = TemporaryGitRepository.Create(TestContext.Current.CancellationToken);
        fixture.WriteFile("Lakona.slnx", "");
        fixture.WriteFile("src/Lakona.Tool/Lakona.Tool.csproj", ToolProject("0.1.0"));
        fixture.WriteFile("src/A/A.csproj", PackageProject("A", "1.0.0"));
        fixture.WriteFile("src/A/A.cs", "internal sealed class A { }");
        var initial = fixture.Commit("Initial package state", TestContext.Current.CancellationToken);

        fixture.WriteFile("src/Lakona.Tool/Lakona.Tool.csproj", ToolProject("0.2.0"));
        fixture.Commit("Bump tool to 0.2.0", TestContext.Current.CancellationToken);

        fixture.WriteFile("src/Lakona.Tool/Lakona.Tool.csproj", ToolProject("0.2.0") + "\n<!-- Packaging note -->");
        fixture.Commit("Edit tool project without changing its version", TestContext.Current.CancellationToken);

        fixture.WriteFile("src/A/A.cs", "internal sealed class A { public int Value => 1; }");
        fixture.WriteFile("src/Lakona.Tool/Lakona.Tool.csproj", ToolProject("0.3.0"));
        fixture.Commit("Bump tool to 0.3.0", TestContext.Current.CancellationToken);

        var reader = new GitChangeSetReader(fixture.Reader, GuardRange.Development);
        var changeSet = reader.Read("src/A/A.csproj");

        Assert.Equal(initial, changeSet.BaseCommit);
        Assert.Empty(reader.Read("src/Lakona.Tool/Lakona.Tool.csproj").ChangedPaths);
        Assert.Equal(fixture.Head, changeSet.Candidate.Name);
        Assert.Contains(changeSet.ChangedPaths, path => path.EndsWith("src/A/A.cs", StringComparison.Ordinal));
        Assert.Contains(changeSet.ChangedPaths, path => path.EndsWith("src/Lakona.Tool/Lakona.Tool.csproj", StringComparison.Ordinal));
    }

    [Fact]
    public void GitChangeSetReader_UsesTheInitialProjectVersionWhenItHasNeverChanged()
    {
        using var fixture = TemporaryGitRepository.Create(TestContext.Current.CancellationToken);
        fixture.WriteFile("Lakona.slnx", "");
        fixture.WriteFile("src/Lakona.Tool/Lakona.Tool.csproj", ToolProject("0.1.0"));
        fixture.WriteFile("src/A/A.csproj", PackageProject("A", "1.0.0"));
        fixture.WriteFile("src/A/A.cs", "internal sealed class A { }");
        var initialCommit = fixture.Commit("Initial package state", TestContext.Current.CancellationToken);

        fixture.WriteFile("src/A/A.cs", "internal sealed class A { public int Value => 1; }");
        fixture.WriteFile("src/Lakona.Tool/Lakona.Tool.csproj", ToolProject("0.2.0"));
        fixture.Commit("Bump first tool anchor", TestContext.Current.CancellationToken);

        var changeSet = new GitChangeSetReader(fixture.Reader, GuardRange.Development).Read("src/A/A.csproj");

        Assert.Equal(initialCommit, changeSet.BaseCommit);
        Assert.Equal(fixture.Head, changeSet.Candidate.Name);
        Assert.Contains(changeSet.ChangedPaths, path => path.EndsWith("src/A/A.cs", StringComparison.Ordinal));
        Assert.Contains(changeSet.ChangedPaths, path => path.EndsWith("src/Lakona.Tool/Lakona.Tool.csproj", StringComparison.Ordinal));
    }

    [Fact]
    public void GitChangeSetReader_DoesNotMoveVersionBoundariesForSampleLocalBuildInputs()
    {
        using var fixture = TemporaryGitRepository.Create(TestContext.Current.CancellationToken);
        fixture.WriteFile("Lakona.slnx", "");
        fixture.WriteFile("src/Lakona.Tool/Lakona.Tool.csproj", ToolProject("0.1.0"));
        fixture.WriteFile("src/A/A.csproj", PackageProject("A", "1.0.0"));
        fixture.Commit("Initial package state", TestContext.Current.CancellationToken);

        fixture.WriteFile("src/Lakona.Tool/Lakona.Tool.csproj", ToolProject("0.2.0"));
        fixture.Commit("Bump tool to 0.2.0", TestContext.Current.CancellationToken);

        fixture.WriteFile("src/Lakona.Tool/Lakona.Tool.csproj", ToolProject("0.3.0"));
        var latestToolVersionCommit = fixture.Commit("Bump tool to 0.3.0", TestContext.Current.CancellationToken);

        fixture.WriteFile("samples/Game/Shared/Directory.Build.props", "<Project />");
        fixture.Commit("Add sample-local build props", TestContext.Current.CancellationToken);

        var reader = new GitChangeSetReader(fixture.Reader, GuardRange.Development);
        var changeSet = reader.Read("src/Lakona.Tool/Lakona.Tool.csproj");

        Assert.Equal(latestToolVersionCommit, changeSet.BaseCommit);
        Assert.Empty(PackageVersionGuard.Evaluate(PackageProjectReader.Read(reader.VersionBaseline),
            PackageProjectReader.Read(changeSet.Candidate), changeSet.ChangedPaths).Failures);
    }

    [Fact]
    public void GitChangeSetReader_UsesToolVersionAnchorForDirtyWorktree()
    {
        using var fixture = TemporaryGitRepository.Create(TestContext.Current.CancellationToken);
        fixture.WriteFile("Lakona.slnx", "");
        fixture.WriteFile("src/Lakona.Tool/Lakona.Tool.csproj", ToolProject("0.1.0"));
        fixture.WriteFile("src/A/A.csproj", PackageProject("A", "1.0.0"));
        fixture.WriteFile("src/A/A.cs", "internal sealed class A { }");
        fixture.Commit("Initial package state", TestContext.Current.CancellationToken);

        fixture.WriteFile("src/Lakona.Tool/Lakona.Tool.csproj", ToolProject("0.2.0"));
        var toolVersionCommit = fixture.Commit("Bump tool to 0.2.0", TestContext.Current.CancellationToken);

        fixture.WriteFile("src/A/A.cs", "internal sealed class A { public int Value => 1; }");
        fixture.Commit("Change package A after tool anchor", TestContext.Current.CancellationToken);
        fixture.WriteFile("src/A/Untracked.cs", "internal sealed class Untracked { }");

        var reader = new GitChangeSetReader(fixture.Reader, GuardRange.Development);
        var changeSet = reader.Read("src/Lakona.Tool/Lakona.Tool.csproj");

        Assert.Equal(toolVersionCommit, changeSet.BaseCommit);
        Assert.Equal("WORKTREE", changeSet.Candidate.Name);
        Assert.Contains(changeSet.ChangedPaths, path => path.EndsWith("src/A/A.cs", StringComparison.Ordinal));
        Assert.Contains(changeSet.ChangedPaths, path => path.EndsWith("src/A/Untracked.cs", StringComparison.Ordinal));
    }

    [Fact]
    public void ProjectSystemConsumerVersionGuard_RequiresToolBumpAfterLatestToolAnchor()
    {
        using var fixture = TemporaryGitRepository.Create(TestContext.Current.CancellationToken);
        fixture.WriteFile("Lakona.slnx", "");
        fixture.WriteFile("src/Lakona.Tool/Lakona.Tool.csproj", ToolProject("0.1.0"));
        fixture.WriteFile("src/A/A.csproj", PackageProject("A", "1.0.0"));
        fixture.WriteFile("src/Lakona.ProjectSystem/Lakona.ProjectSystem.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <IsPackable>false</IsPackable>
              </PropertyGroup>
              <Target Name="GenerateProjectPackageVersions">
                <XmlPeek XmlInputPath="$(MSBuildProjectDirectory)\..\A\A.csproj" Query="/Project/PropertyGroup/Version/text()" />
              </Target>
            </Project>
            """);
        fixture.WriteFile("src/A/A.cs", "internal sealed class A { }");
        fixture.Commit("Initial package state", TestContext.Current.CancellationToken);

        fixture.WriteFile("src/Lakona.Tool/Lakona.Tool.csproj", ToolProject("0.2.0"));
        var latestToolVersionCommit = fixture.Commit("Bump tool to 0.2.0", TestContext.Current.CancellationToken);

        fixture.WriteFile("src/A/A.csproj", PackageProject("A", "1.1.0"));
        fixture.WriteFile("src/A/A.cs", "internal sealed class A { public int Value => 1; }");
        fixture.Commit("Bump package A without tool", TestContext.Current.CancellationToken);

        var reader = new GitChangeSetReader(fixture.Reader, GuardRange.Development);
        var changeSet = reader.Read("src/Lakona.Tool/Lakona.Tool.csproj");
        var baseProjects = PackageProjectReader.Read(reader.VersionBaseline);
        var headProjects = PackageProjectReader.Read(changeSet.Candidate);
        var inputs = ProjectSystemReleaseInputs.Read(changeSet.Candidate);
        var baseToolVersion = Assert.Single(baseProjects, project => project.PackageId == "Lakona.Tool").Version;
        var headToolVersion = Assert.Single(headProjects, project => project.PackageId == "Lakona.Tool").Version;

        var result = ProjectSystemConsumerVersionGuard.Evaluate(
            "Lakona.Tool",
            fixture.Root,
            baseToolVersion,
            headToolVersion,
            changeSet.ChangedPaths,
            inputs);

        Assert.Equal(latestToolVersionCommit, changeSet.BaseCommit);
        Assert.False(result.Succeeded);
    }

    private static PackageProject Project(
        string path,
        string packageId,
        string version,
        params string[] references)
    {
        return new PackageProject(
            PackageProjectReader.NormalizePath(path),
            packageId,
            version,
            references.Select(PackageProjectReader.NormalizePath).ToArray(),
            [],
            []);
    }

    private static PackageProject Project(
        string path,
        string packageId,
        string version,
        IReadOnlyList<string> versionSources)
    {
        return new PackageProject(
            PackageProjectReader.NormalizePath(path),
            packageId,
            version,
            [],
            versionSources.Select(PackageProjectReader.NormalizePath).ToArray(),
            []);
    }

    private static PackageProject ProjectWithPackedInputs(
        string path,
        string packageId,
        string version,
        params string[] packedInputs)
    {
        return new PackageProject(
            PackageProjectReader.NormalizePath(path),
            packageId,
            version,
            [],
            [],
            packedInputs.Select(PackageProjectReader.NormalizePath).ToArray());
    }

    private static RepositorySnapshot ReadProjects(string root) =>
        RepositorySnapshot.WorkingTree(root, Directory.EnumerateFiles(root, "*.csproj", SearchOption.AllDirectories)
            .ToDictionary(path => Path.GetRelativePath(root, path).Replace('\\', '/'), path => System.Xml.Linq.XDocument.Load(path)));

    private static string ToolProject(string version) => PackageProject("Lakona.Tool", version);

    private static string PackageProject(string packageId, string version) => $$"""
        <Project Sdk="Microsoft.NET.Sdk">
          <PropertyGroup>
            <PackageId>{{packageId}}</PackageId>
            <Version>{{version}}</Version>
          </PropertyGroup>
        </Project>
        """;

}
