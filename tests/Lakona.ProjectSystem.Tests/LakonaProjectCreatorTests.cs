using Lakona.ProjectSystem;
using Lakona.ProjectSystem.Generation.Execution;
using Lakona.ProjectSystem.Generation.Domain;
using Lakona.ProjectSystem.Generation.Planning;
using Xunit;

namespace Lakona.ProjectSystem.Tests;

public sealed partial class LakonaProjectCreatorTests
{
    [Fact]
    public async Task Web_UsesPlainBrowserAssetsAndOnlyTheWebAppReferencesTheGenerator()
    {
        var outputRoot = CreateTempRoot();
        try
        {
            var creator = new LakonaProjectCreator(new GitUnavailableRunner());
            UseLocalWebGenerator(outputRoot);
            var web = new LakonaProjectCreationRequest("Browser", outputRoot, LakonaClientEngine.Web,
                Transport: LakonaTransport.WebSocket, Serializer: LakonaSerializer.Json);
            Assert.Throws<ArgumentException>(() => new ProjectSpecFactory().Create(
                web with { Serializer = LakonaSerializer.MemoryPack }));
            var project = await creator.CreateAsync(web, TestContext.Current.CancellationToken);
            Assert.Equal(LakonaProjectClient.Web, new LakonaProjectInspector().Inspect(project.RootPath).Client);
            var client = Path.Combine(project.RootPath, "Client");
            Assert.Equal(["index.html", "lakona.d.ts", "lakona.js", "main.js", "style.css"], Directory.GetFiles(client).Select(path => Path.GetFileName(path)!).Order().ToArray());
            var server = Path.Combine("Server", "App", "Server.App.csproj");
            Assert.Contains("LoginAsync", File.ReadAllText(Path.Combine(client, "lakona.js")));
            Assert.Contains("LoginAsync", File.ReadAllText(Path.Combine(client, "lakona.d.ts")));
            Assert.False(Directory.Exists(Path.Combine(project.RootPath, "_artifacts")));
            Assert.Contains("Lakona.Game.Web", File.ReadAllText(Path.Combine(project.RootPath, server)));
            Assert.DoesNotContain("Lakona.Game.Web", File.ReadAllText(Path.Combine(project.RootPath, "Shared", "Shared.csproj")));
            var console = await creator.CreateAsync(web with { ProjectName = "Headless", ClientEngine = LakonaClientEngine.Console },
                TestContext.Current.CancellationToken);
            Assert.DoesNotContain("Lakona.Game.Web", File.ReadAllText(Path.Combine(console.RootPath, server)));
            Assert.False(File.Exists(Path.Combine(console.RootPath, "Server", "App", "WebPreview.cs")));
        }
        finally
        {
            Directory.Delete(outputRoot, recursive: true);
        }
    }

    [Fact]
    public async Task CreateAsync_GeneratesCompleteConsoleProjectThroughSharedFacade()
    {
        var outputRoot = CreateTempRoot();
        try
        {
            var request = new LakonaProjectCreationRequest(
                "SharedFacadeGame",
                outputRoot,
                LakonaClientEngine.Console,
                Transport: LakonaTransport.WebSocket,
                Serializer: LakonaSerializer.Json,
                DeploymentProfile: LakonaDeploymentProfile.Compose);

            var result = await new LakonaProjectCreator(new GitUnavailableRunner()).CreateAsync(
                request,
                TestContext.Current.CancellationToken);

            Assert.Equal(Path.Combine(outputRoot, "SharedFacadeGame"), result.RootPath);
            Assert.True(File.Exists(Path.Combine(result.RootPath, "Shared", "Shared.csproj")));
            Assert.True(File.Exists(Path.Combine(result.RootPath, "Server", "App", "Server.App.csproj")));
            Assert.True(File.Exists(Path.Combine(result.RootPath, "Server", "Hotfix", "Server.Hotfix.csproj")));
            Assert.True(File.Exists(Path.Combine(result.RootPath, "Client", "Client.csproj")));
            Assert.True(File.Exists(Path.Combine(result.RootPath, "docker-compose.cluster.yml")));
            AssertSkillPackMatchesRepository(result.RootPath);

            var clientProject = await File.ReadAllTextAsync(
                Path.Combine(result.RootPath, "Client", "Client.csproj"),
                TestContext.Current.CancellationToken);
            Assert.Contains("Lakona.Rpc.Transport.WebSocket", clientProject, StringComparison.Ordinal);
            Assert.Contains("Lakona.Rpc.Serializer.Json", clientProject, StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(outputRoot, recursive: true);
        }
    }

    [Fact]
    public async Task CreateAsync_RejectsNonEmptyTargetBeforeReplacingUserFiles()
    {
        var outputRoot = CreateTempRoot();
        var targetRoot = Path.Combine(outputRoot, "ExistingGame");
        Directory.CreateDirectory(targetRoot);
        var existingFile = Path.Combine(targetRoot, "keep.txt");
        await File.WriteAllTextAsync(existingFile, "user data", TestContext.Current.CancellationToken);

        try
        {
            await Assert.ThrowsAsync<LakonaProjectCreationException>(() =>
                new LakonaProjectCreator(new GitUnavailableRunner()).CreateAsync(
                    new LakonaProjectCreationRequest("ExistingGame", outputRoot, LakonaClientEngine.Console),
                    TestContext.Current.CancellationToken));

            Assert.Equal("user data", await File.ReadAllTextAsync(existingFile, TestContext.Current.CancellationToken));
        }
        finally
        {
            Directory.Delete(outputRoot, recursive: true);
        }
    }

    [Fact]
    public async Task CreateAsync_DoesNotCreateUnityTargetWhenDependencyRestoreFails()
    {
        var outputRoot = CreateTempRoot();
        try
        {
            var creator = new LakonaProjectCreator(new GitUnavailableRunner(), new FailingUnityDependencyRestorer());

            await Assert.ThrowsAsync<LakonaProjectCreationException>(() => creator.CreateAsync(
                new LakonaProjectCreationRequest("RestoreFailure", outputRoot, LakonaClientEngine.Unity),
                TestContext.Current.CancellationToken));

            Assert.False(Directory.Exists(Path.Combine(outputRoot, "RestoreFailure")));
        }
        finally
        {
            Directory.Delete(outputRoot, recursive: true);
        }
    }

    [Fact]
    public async Task CreateAsync_PublishesRestoredUnityPackagesInsideGeneratedProject()
    {
        var outputRoot = CreateTempRoot();
        try
        {
            var creator = new LakonaProjectCreator(new GitUnavailableRunner(), new SuccessfulUnityDependencyRestorer());
            var result = await creator.CreateAsync(
                new LakonaProjectCreationRequest("RestoredGame", outputRoot, LakonaClientEngine.Unity),
                TestContext.Current.CancellationToken);

            Assert.Equal("restored", await File.ReadAllTextAsync(
                Path.Combine(result.RootPath, "Client", "Assets", "Packages", "Example.1.0.0", "Example.dll"),
                TestContext.Current.CancellationToken));
        }
        finally
        {
            Directory.Delete(outputRoot, recursive: true);
        }
    }

    [Fact]
    public async Task CreateAsync_WritesTheActualUnityEditorVersionReturnedByRestore()
    {
        var outputRoot = CreateTempRoot();
        try
        {
            var creator = new LakonaProjectCreator(
                new GitUnavailableRunner(),
                new SuccessfulUnityDependencyRestorer(
                    "6000.3.13f1",
                    "8c4f11e4fb20"));
            var result = await creator.CreateAsync(
                new LakonaProjectCreationRequest(
                    "ActualVersionGame",
                    outputRoot,
                    LakonaClientEngine.Unity,
                    LakonaClientEngineVersion.Unity63),
                TestContext.Current.CancellationToken);

            var projectVersion = await File.ReadAllTextAsync(
                Path.Combine(result.RootPath, "Client", "ProjectSettings", "ProjectVersion.txt"),
                TestContext.Current.CancellationToken);
            Assert.Contains("m_EditorVersion: 6000.3.13f1", projectVersion, StringComparison.Ordinal);
            Assert.Contains(
                "m_EditorVersionWithRevision: 6000.3.13f1 (8c4f11e4fb20)",
                projectVersion,
                StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(outputRoot, recursive: true);
        }
    }

    [Fact]
    public async Task CreateAsync_ReportsEachProjectCreationStageInOrder()
    {
        var outputRoot = CreateTempRoot();
        try
        {
            var stages = new List<LakonaProjectCreationStage>();
            var progress = new RecordingProgress<LakonaProjectCreationProgress>(value => stages.Add(value.Stage));

            await new LakonaProjectCreator(new GitUnavailableRunner(), new SuccessfulUnityDependencyRestorer()).CreateAsync(
                new LakonaProjectCreationRequest("ProgressGame", outputRoot, LakonaClientEngine.Unity),
                progress,
                TestContext.Current.CancellationToken);

            Assert.Equal(
                [
                    LakonaProjectCreationStage.Preparing,
                    LakonaProjectCreationStage.RestoringClientDependencies,
                    LakonaProjectCreationStage.WritingProject,
                    LakonaProjectCreationStage.InitializingGit,
                    LakonaProjectCreationStage.Completed
                ],
                stages);
        }
        finally
        {
            Directory.Delete(outputRoot, recursive: true);
        }
    }

    [Fact]
    public async Task WebSdk_MissingDotNetDoesNotPublishOrPatchProjects()
    {
        var root = CreateTempRoot();
        var ct = TestContext.Current.CancellationToken;
        try
        {
            var missing = Path.Combine(root, "missing-dotnet");
            var creator = new LakonaProjectCreator(new GitUnavailableRunner());
            var web = new LakonaProjectCreationRequest("Browser", root, LakonaClientEngine.Web,
                Transport: LakonaTransport.WebSocket, Serializer: LakonaSerializer.Json) { DotNetExecutablePath = missing };
            await Assert.ThrowsAsync<LakonaProjectCreationException>(() => creator.CreateAsync(web, ct));
            Assert.Empty(Directory.GetFileSystemEntries(root));
            var console = await creator.CreateAsync(new LakonaProjectCreationRequest("Native", root, LakonaClientEngine.Console)
                { DotNetExecutablePath = missing }, ct);
            var app = Path.Combine(console.RootPath, "Server", "App");
            var program = File.ReadAllText(Path.Combine(app, "Program.cs"));
            var adder = new LakonaClientAdder();
            var plan = adder.Plan(new(console.RootPath, "Browser", LakonaClientEngine.Web, AddEndpoint: true, DotNetPath: missing));
            Assert.NotEmpty(plan.ChangesOutsideClient);
            await Assert.ThrowsAsync<LakonaProjectCreationException>(() => adder.AddAsync(plan, ct));
            Assert.False(Directory.Exists(plan.ClientPath));
            Assert.Equal(program, File.ReadAllText(Path.Combine(app, "Program.cs")));
            Assert.False(File.Exists(Path.Combine(app, "WebPreview.cs")));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public async Task WebSdk_AddAndGenerateUseSharedWithoutStartingOrChangingANativeHost()
    {
        var root = CreateTempRoot();
        var ct = TestContext.Current.CancellationToken;
        try
        {
            UseLocalWebGenerator(root);
            var creator = new LakonaProjectCreator(new GitUnavailableRunner());
            var project = await creator.CreateAsync(new("Game", root, LakonaClientEngine.Console), ct);
            var app = Path.Combine(project.RootPath, "Server", "App");
            var serverProject = Path.Combine(app, "Server.App.csproj");
            var original = File.ReadAllText(serverProject);
            File.WriteAllText(Path.Combine(app, "Program.cs"), "#error Do not build the server");
            var generator = new LakonaWebSdkGenerator();
            await Assert.ThrowsAsync<InvalidOperationException>(() => generator.GenerateAsync(project.RootPath, cancellationToken: ct));
            var adder = new LakonaClientAdder();
            var plan = adder.Plan(new(project.RootPath, "Browser", LakonaClientEngine.Web));
            Assert.Empty(plan.ChangesOutsideClient);
            Assert.False(Directory.Exists(plan.ClientPath));
            await adder.AddAsync(plan, ct);

            var js = Path.Combine(plan.ClientPath, "lakona.js");
            var types = Path.Combine(plan.ClientPath, "lakona.d.ts");
            var main = Path.Combine(plan.ClientPath, "main.js");
            File.WriteAllText(main, "// custom");
            Assert.Contains("LoginAsync", File.ReadAllText(js));
            Assert.Contains("LoginAsync", File.ReadAllText(types));
            Assert.Equal(original, File.ReadAllText(serverProject));
            var other = Directory.CreateDirectory(Path.Combine(project.RootPath, "Other")).FullName;
            File.WriteAllText(Path.Combine(other, "index.html"), "");
            File.Copy(Path.Combine(plan.ClientPath, "lakona-connection.js"), Path.Combine(other, "lakona-connection.js"));
            var protocol = Path.Combine(project.RootPath, "Shared", "Contracts", "Game", "GameProtocols.cs");
            File.WriteAllText(protocol, File.ReadAllText(protocol).Replace(" LoginAsync(", " JoinAsync("));
            await generator.GenerateAsync(project.RootPath, "Browser", cancellationToken: ct);
            Assert.Contains("JoinAsync", File.ReadAllText(js));
            Assert.Contains("JoinAsync", File.ReadAllText(types));
            Assert.False(File.Exists(Path.Combine(other, "lakona.js")));
            File.Delete(types);
            Assert.Equal(2, (await generator.GenerateAsync(project.RootPath, cancellationToken: ct)).Count);
            Assert.Equal(File.ReadAllText(types), File.ReadAllText(Path.Combine(other, "lakona.d.ts")));
            Assert.Equal(File.ReadAllText(js), File.ReadAllText(Path.Combine(other, "lakona.js")));
            Assert.Equal("// custom", File.ReadAllText(main));
            Assert.False(File.Exists(Path.Combine(project.RootPath, "Client", "lakona.js")));
            await Assert.ThrowsAsync<InvalidOperationException>(() => generator.GenerateAsync(project.RootPath, "Client", cancellationToken: ct));
            File.WriteAllText(protocol, "#error Broken contract");
            var before = File.ReadAllText(js);
            await Assert.ThrowsAsync<LakonaProjectCreationException>(() => generator.GenerateAsync(project.RootPath, cancellationToken: ct));
            Assert.Equal(before, File.ReadAllText(js));
            Assert.Empty(Directory.EnumerateDirectories(project.RootPath, ".web-sdk-*"));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    // Exercise the real compiler and generator without depending on publication
    // of the versions from this checkout or on a network connection.
    private static void UseLocalWebGenerator(string root)
    {
        var bin = System.Security.SecurityElement.Escape(AppContext.BaseDirectory);
        File.WriteAllText(Path.Combine(root, "NuGet.Config"), "<configuration><packageSources><clear/></packageSources></configuration>");
        File.WriteAllText(Path.Combine(root, "Directory.Build.targets"), $$"""
            <Project>
              <ItemGroup>
                <PackageReference Remove="@(PackageReference)" />
                <Reference Include="Lakona.Rpc.Core" HintPath="{{bin}}Lakona.Rpc.Core.dll" />
                <Reference Include="MemoryPack.Core" HintPath="{{bin}}MemoryPack.Core.dll" />
                <CompilerVisibleProperty Include="LakonaProjectRole" />
                <AssemblyMetadata Include="LakonaProjectRole" Value="$(LakonaProjectRole)" />
                <Analyzer Include="{{bin}}Lakona.Game.Web.dll" Condition="'$(LakonaProjectRole)' == 'ServerApp'" />
              </ItemGroup>
            </Project>
            """);
    }

    private static string CreateTempRoot()
    {
        var root = Path.Combine(Path.GetTempPath(), "Lakona.ProjectSystem.Creator.Tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        return root;
    }

    private static void AssertSkillPackMatchesRepository(string projectRoot)
    {
        var repositoryRoot = FindRepositoryRoot();
        var sourceRoot = Path.Combine(repositoryRoot, "skills");
        var generatedRoot = Path.Combine(projectRoot, ".agents", "skills");
        var expected = ReadRelativeFiles(sourceRoot);
        var actual = ReadRelativeFiles(generatedRoot);

        Assert.Equal(expected.Keys, actual.Keys);
        foreach (var path in expected.Keys)
        {
            Assert.Equal(NormalizeText(expected[path]), actual[path]);
        }
    }

    private static string NormalizeText(string content)
    {
        var normalized = content.Replace("\r\n", "\n", StringComparison.Ordinal).TrimStart('\uFEFF');
        return normalized.EndsWith('\n') ? normalized : normalized + "\n";
    }

    private static SortedDictionary<string, string> ReadRelativeFiles(string root)
    {
        var files = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var path in Directory.GetFiles(root, "*", SearchOption.AllDirectories))
        {
            files.Add(
                Path.GetRelativePath(root, path).Replace('\\', '/'),
                File.ReadAllText(path));
        }

        return files;
    }

    private static string FindRepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "CONTRIBUTING.md")))
        {
            directory = directory.Parent;
        }

        return directory?.FullName
            ?? throw new DirectoryNotFoundException("Could not find the Lakona repository root.");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PublishedProjectSurvivesGitFailureAndCancellation(bool cancel)
    {
        var root = CreateTempRoot();
        try
        {
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
            var stages = new List<LakonaProjectCreationStage>();
            var progress = new RecordingProgress<LakonaProjectCreationProgress>(p =>
            {
                stages.Add(p.Stage);
                if (cancel && p.Stage == LakonaProjectCreationStage.InitializingGit) stop.Cancel();
            });
            var result = await new LakonaProjectCreator(new GitFailure()).CreateAsync(
                new("Delivered", root, LakonaClientEngine.Console), progress, stop.Token);
            Assert.True(File.Exists(Path.Combine(result.RootPath, "Client", "Client.csproj")));
            Assert.Equal(cancel ? LakonaGitInitializationStatus.CanceledAfterPublication
                : LakonaGitInitializationStatus.InitializationFailed, result.GitStatus);
            Assert.NotNull(result.GitReason);
            Assert.Equal(LakonaProjectCreationStage.Completed, stages.Last());
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public async Task PublishedUnityProjectReportsCleanupFailure()
    {
        if (!OperatingSystem.IsWindows()) return;
        var root = CreateTempRoot();
        var restore = Path.Combine(root, "restore");
        Directory.CreateDirectory(restore);
        try
        {
            using var hold = File.Open(Path.Combine(restore, "restore.log"), FileMode.Create, FileAccess.Write, FileShare.Read);
            var creator = new LakonaProjectCreator(new GitUnavailableRunner(), new SuccessfulUnityDependencyRestorer(cleanup: restore));
            var result = await creator.CreateAsync(new("Delivered", root, LakonaClientEngine.Unity), TestContext.Current.CancellationToken);
            Assert.Contains(restore, result.CleanupNotice);
            Assert.True(File.Exists(Path.Combine(result.RootPath, "Client", "Assets", "Packages", "Example.1.0.0", "Example.dll")));
        }
        finally { Directory.Delete(root, true); }
    }

    [Theory]
    [InlineData("Rpc" + "StarterDemo")]
    [InlineData("Hotfix.Enabled")]
    public async Task ProjectNameInReadmeIsNotTemplateConfiguration(string name)
    {
        var root = CreateTempRoot();
        try
        {
            var result = await new LakonaProjectCreator(new GitUnavailableRunner()).CreateAsync(
                new(name, root, LakonaClientEngine.Console), TestContext.Current.CancellationToken);
            Assert.StartsWith("# " + name, File.ReadAllText(Path.Combine(result.RootPath, "README.md")));
        }
        finally { Directory.Delete(root, true); }
    }

    private sealed class GitFailure : IGitCommandRunner
    {
        public Task<GitCommandResult> RunAsync(string workingDirectory, string[] arguments, CancellationToken token) =>
            arguments is ["--version"] ? Task.FromResult(new GitCommandResult(0, "git", "")) : throw new IOException("Git I/O");
    }

    private sealed class GitUnavailableRunner : IGitCommandRunner
    {
        public Task<GitCommandResult> RunAsync(
            string workingDirectory,
            string[] arguments,
            CancellationToken cancellationToken)
        {
            throw new InvalidOperationException("Git is intentionally unavailable in this test.");
        }
    }

    private sealed class FailingUnityDependencyRestorer : IUnityDependencyRestorer
    {
        public Task<UnityRestoreInputs> PrepareAsync(
            LakonaProjectSpec spec,
            CancellationToken cancellationToken) =>
            throw new LakonaProjectCreationException("Editor restore failed.");

        public Task<RestoredUnityDependencies> RestoreAsync(
            GenerationPlan plan,
            UnityRestoreInputs inputs,
            CancellationToken cancellationToken) =>
            throw new InvalidOperationException("Restore must not run after editor resolution fails.");
    }

    private sealed class SuccessfulUnityDependencyRestorer(
        string? editorVersion = null,
        string? editorRevision = null,
        string? cleanup = null) : IUnityDependencyRestorer
    {
        public Task<UnityRestoreInputs> PrepareAsync(
            LakonaProjectSpec spec,
            CancellationToken cancellationToken) =>
            Task.FromResult(new UnityRestoreInputs(new UnityEditorInstallation(
                spec.ClientEditorPath ?? "Unity",
                editorVersion ?? "2022.3.62f3c1",
                editorRevision), []));

        public async Task<RestoredUnityDependencies> RestoreAsync(
            GenerationPlan plan,
            UnityRestoreInputs inputs,
            CancellationToken cancellationToken)
        {
            var root = cleanup == null ? Path.Combine(Path.GetTempPath(), "Lakona.ProjectSystem.Restore.Tests", Guid.NewGuid().ToString("N")) : Path.Combine(cleanup, "packages");
            var package = Path.Combine(root, "Example.1.0.0");
            Directory.CreateDirectory(package);
            await File.WriteAllTextAsync(Path.Combine(package, "Example.dll"), "restored", cancellationToken);
            return new RestoredUnityDependencies(root, cleanup);
        }
    }

    private sealed class RecordingProgress<T>(Action<T> report) : IProgress<T>
    {
        public void Report(T value) => report(value);
    }

}
