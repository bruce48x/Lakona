using Lakona.ProjectSystem;
using Lakona.Game.Server.Configuration;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace Lakona.ProjectSystem.Tests;

public sealed class LakonaProjectInspectorTests
{
    [Fact]
    public void Inspect_WebPagesDoNotShadowRenamedCSharpClients()
    {
        using var project = TestProject.Create();
        project.Write("docs/index.html", "<html></html>");
        project.Write("docs/main.js", "");
        project.Write("Player/Client.csproj", "<Project />");
        var inspection = new LakonaProjectInspector().Inspect(project.RootPath);
        Assert.Equal(LakonaProjectClient.Console, inspection.Client);
        Assert.Equal(Path.Combine(project.RootPath, "Player"), inspection.ClientPath);
    }

    [Fact]
    public void Inspect_RecognizesUnityProjectWithoutWritingProjectData()
    {
        using var project = TestProject.Create();
        project.Write("Client/ProjectSettings/ProjectVersion.txt", "m_EditorVersion: 6000.3.3f1\n");
        var before = project.Snapshot();

        var result = new LakonaProjectInspector().Inspect(project.RootPath);

        Assert.Equal(LakonaProjectStatus.Ready, result.Status);
        Assert.Equal(LakonaProjectClient.Unity, result.Client);
        Assert.Equal("6000.3.3f1", result.ClientVersion);
        Assert.Equal("0.25.19", result.LakonaVersion);
        Assert.Equal("Release1", result.BuildTag);
        Assert.Equal(before, project.Snapshot());
        Assert.False(Directory.Exists(Path.Combine(project.RootPath, ".lakona")));
    }

    [Fact]
    public void Inspect_PrefersCanonicalClientDirectoryOverOtherClientMarkers()
    {
        using var project = TestProject.Create();
        project.Write(
            "Client/ProjectSettings/ProjectVersion.txt",
            "m_EditorVersion: 2022.3.61t8\n" +
            "m_TuanjieEditorVersion: 1.6.7\n");
        project.Write("OtherClient/ProjectSettings/ProjectVersion.txt", "m_EditorVersion: 6000.3.3f1\n");

        var result = new LakonaProjectInspector().Inspect(project.RootPath);

        Assert.Equal(LakonaProjectStatus.Ready, result.Status);
        Assert.Equal(LakonaProjectClient.Tuanjie, result.Client);
        Assert.Equal("1.6.7", result.ClientVersion);
        Assert.Equal(Path.Combine(project.RootPath, "Client"), result.ClientPath);
        Assert.Equal(Path.Combine(project.RootPath, "Server"), result.ServerPath);
    }

    [Fact]
    public void Inspect_FallsBackToTopLevelDirectoriesForEveryProjectPart()
    {
        using var project = TestProject.Create();
        Directory.Move(
            Path.Combine(project.RootPath, "Shared"),
            Path.Combine(project.RootPath, "Contracts"));
        Directory.Move(
            Path.Combine(project.RootPath, "Server"),
            Path.Combine(project.RootPath, "Backend"));
        project.Write(
            "TuanjieClient/ProjectSettings/ProjectVersion.txt",
            "m_EditorVersion: 2022.3.61t8\n" +
            "m_TuanjieEditorVersion: 1.6.7\n");

        var result = new LakonaProjectInspector().Inspect(project.RootPath);

        Assert.Empty(result.Diagnostics);
        Assert.Equal(LakonaProjectStatus.Ready, result.Status);
        Assert.Equal(LakonaProjectClient.Tuanjie, result.Client);
        Assert.Equal("1.6.7", result.ClientVersion);
        Assert.Equal(Path.Combine(project.RootPath, "Backend"), result.ServerPath);
        Assert.Equal(Path.Combine(project.RootPath, "TuanjieClient"), result.ClientPath);
    }

    [Fact]
    public void Inspect_RecognizesGodotProject()
    {
        using var project = TestProject.Create();
        project.Write("Client/Client.csproj", "<Project />\n");
        project.Write(
            "Client/project.godot",
            "config_version=5\nconfig/features=PackedStringArray(\"4.6\", \"C#\")\n");

        var result = new LakonaProjectInspector().Inspect(project.RootPath);

        Assert.Equal(LakonaProjectStatus.Ready, result.Status);
        Assert.Equal(LakonaProjectClient.Godot, result.Client);
        Assert.Equal("4.6", result.ClientVersion);
    }

    [Fact]
    public void Inspect_RecognizesConsoleProject()
    {
        using var project = TestProject.Create();
        project.Write("Client/Client.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\" />\n");

        var result = new LakonaProjectInspector().Inspect(project.RootPath);

        Assert.Equal(LakonaProjectStatus.Ready, result.Status);
        Assert.Equal(LakonaProjectClient.Console, result.Client);
        Assert.Null(result.ClientVersion);
    }

    [Fact]
    public void Inspect_ReturnsIncompleteWhenARequiredProjectFileIsMissing()
    {
        using var project = TestProject.Create();
        File.Delete(Path.Combine(project.RootPath, "Server", "Hotfix", "Server.Hotfix.csproj"));
        project.Write("Client/Client.csproj", "<Project />\n");

        var result = new LakonaProjectInspector().Inspect(project.RootPath);

        Assert.Equal(LakonaProjectStatus.Incomplete, result.Status);
        Assert.Contains(result.Diagnostics, diagnostic =>
            diagnostic.Code == "missing-project-file" &&
            diagnostic.Message.Contains("Server/Hotfix/Server.Hotfix.csproj", StringComparison.Ordinal));
    }

    [Fact]
    public void Inspect_DoesNotResolveDocumentTypeDeclarations()
    {
        using var project = TestProject.Create();
        project.Write("Client/Client.csproj", "<Project />\n");
        project.Write(
            "Server/App/Server.App.csproj",
            "<!DOCTYPE Project [<!ENTITY probe SYSTEM \"file:///does-not-exist\">]><Project>&probe;</Project>");

        var result = new LakonaProjectInspector().Inspect(project.RootPath);

        Assert.Null(result.LakonaVersion);
        Assert.Equal(LakonaProjectStatus.Incomplete, result.Status);
        Assert.Contains(result.Diagnostics, diagnostic => diagnostic.Code == "server-project-unreadable");
    }

    [Fact]
    public void Inspect_RejectsOversizedClientMetadata()
    {
        using var project = TestProject.Create();
        project.Write(
            "Client/ProjectSettings/ProjectVersion.txt",
            "m_EditorVersion: 6000.3.3f1\n" + new string('x', 64 * 1024));

        var result = new LakonaProjectInspector().Inspect(project.RootPath);

        Assert.Equal(LakonaProjectStatus.Incomplete, result.Status);
        Assert.Equal(LakonaProjectClient.Unknown, result.Client);
        Assert.Contains(result.Diagnostics, diagnostic => diagnostic.Code == "client-version-unreadable");
    }

    [Fact]
    public void Inspect_ReturnsNotFoundForMissingDirectory()
    {
        var result = new LakonaProjectInspector().Inspect(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N")));

        Assert.Equal(LakonaProjectStatus.NotFound, result.Status);
        Assert.False(result.IsRecognized);
    }

    [Fact]
    public async Task AddClient_ReusesEndpointAndRenamedSharedWithoutChangingCurrentFiles()
    {
        using var project = TestProject.Create();
        project.Write("Player/Client.csproj", "<Project/>");
        project.Write("docs/index.html", "<html/>");
        project.Write("docs/main.js", "");
        project.Write("Server/App/appsettings.json", """
            {"Lakona":{"Endpoints":[{"Transport":"tcp","Serializer":"memorypack","Port":31500,"Host":"localhost"}]}}
            """);
        Directory.Move(Path.Combine(project.RootPath, "Shared"), Path.Combine(project.RootPath, "Contracts"));
        var before = project.Snapshot();
        var adder = new LakonaClientAdder();
        var plan = adder.Plan(new(project.RootPath, "GodotProject", LakonaClientEngine.Godot));
        Assert.Empty(plan.ChangesOutsideClient);
        Assert.Equal(before, project.Snapshot());
        await adder.AddAsync(plan, TestContext.Current.CancellationToken);
        var result = new LakonaProjectInspector().Inspect(project.RootPath);
        Assert.Equal(2, result.Clients.Count);
        Assert.Contains(result.Clients, c => c.Engine == LakonaProjectClient.Console && c.Name == "Player");
        Assert.Contains(result.Clients, c => c.Engine == LakonaProjectClient.Godot && c.Path == plan.ClientPath);
        Assert.Equal(Path.Combine(project.RootPath, "GodotProject"), plan.ClientPath);
        Assert.Contains(@"..\Contracts\Shared.csproj", File.ReadAllText(Path.Combine(plan.ClientPath, "Client.csproj")));
        var connection = File.ReadAllText(Path.Combine(plan.ClientPath, "LakonaConnection.cs"));
        Assert.Contains("new TcpTransport(\"localhost\", 31500)", connection);
        Assert.Contains("new MemoryPackRpcSerializer()", connection);
        Assert.DoesNotContain("Login", connection);
        Assert.All(before, file => Assert.Contains(file, project.Snapshot()));
        Assert.Throws<IOException>(() => adder.Plan(new(project.RootPath, "godotproject", LakonaClientEngine.Console)));
    }

    [Fact]
    public async Task AddClient_WebToNativeRequiresExplicitServerChangeAndReusesNewRegistration()
    {
        using var project = TestProject.Create();
        project.Write("Client/index.html", "");
        project.Write("Client/main.js", "new LakonaGameClient()");
        project.Write("Server/App/appsettings.json", """
            {"Lakona":{"Endpoints":[{"Transport":"websocket","Serializer":"web-json-v1","Port":20000,
                "RpcServices":["OnlyGame"],"ExcludeRpcServices":["Admin"],"Path":"/ws","ReliablePush":true}]}}
            """);
        var spec = new global::Lakona.ProjectSystem.Generation.Domain.ProjectSpecFactory().Create(new("Web", null, LakonaClientEngine.Web,
            Transport: LakonaTransport.WebSocket, Serializer: LakonaSerializer.Json));
        var host = new global::Lakona.ProjectSystem.Generation.Planning.GenerationPlanBuilder(project.RootPath);
        new global::Lakona.ProjectSystem.Generation.Rendering.Server.ServerAppRenderer().AddFiles(spec, host);
        foreach (var file in host.Build().Files.Where(f => f.RelativePath.EndsWith(".csproj") || f.RelativePath.EndsWith("Program.cs")))
            project.Write(file.RelativePath, file.Content);
        var adder = new LakonaClientAdder();
        var request = new LakonaClientAddRequest(project.RootPath, "UnityProject", LakonaClientEngine.Unity);
        var snapshot = project.Snapshot();
        var preview = adder.Plan(request);
        Assert.Equal(2, preview.ChangesOutsideClient.Count);
        Assert.Contains("Pending", preview.Notice);
        Assert.Equal(snapshot, project.Snapshot());
        var add = adder.Plan(request with { Engine = LakonaClientEngine.Console, Name = "Probe", AddEndpoint = true });
        await adder.AddAsync(add, TestContext.Current.CancellationToken);
        var app = Path.Combine(project.RootPath, "Server", "App");
        var json = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(Path.Combine(app, "appsettings.json")))!;
        var listeners = json["Lakona"]!["Endpoints"]!.AsArray();
        Assert.Equal(2, listeners.Count);
        Assert.Equal("web-json-v1", (string?)listeners[0]!["Serializer"]);
        Assert.Equal("tcp", (string?)listeners[1]!["Transport"]);
        Assert.Equal("OnlyGame", (string?)listeners[1]!["RpcServices"]![0]);
        Assert.Equal("Admin", (string?)listeners[1]!["ExcludeRpcServices"]![0]);
        Assert.True((bool)listeners[1]!["ReliablePush"]!);
        Assert.Contains("RegisterEndpointTransport(\"tcp\"", File.ReadAllText(Path.Combine(app, "Program.cs")));
        var reuse = adder.Plan(request with { AddEndpoint = true });
        Assert.DoesNotContain(reuse.ChangesOutsideClient, p => p.StartsWith("Server"));
        Assert.Contains("20001", reuse.Connection);
        Assert.Null(reuse.Notice);
        var inspection = new LakonaProjectInspector().Inspect(project.RootPath);
        Assert.Equal(LakonaProjectClient.Web, inspection.Client);
        Assert.Equal(2, inspection.Clients.Count);
    }

    [Fact]
    public async Task AddClient_RefusesStalePlansCustomHostsAndEscapePaths()
    {
        using var project = TestProject.Create();
        project.Write("Client/Client.csproj", "<Project />");
        project.Write("Server/App/appsettings.json", """
            {"Lakona":{"Endpoints":[{"Transport":"tcp","Serializer":"json","Port":20000}]}}
            """);
        project.Write("Server/App/Program.cs", "CustomHost.Run();");
        var adder = new LakonaClientAdder();
        var request = new LakonaClientAddRequest(project.RootPath, "Page", LakonaClientEngine.Web);
        foreach (var name in new[] { "../x", "folder/a", @"folder\b", "Shared", "A.", "con" })
            Assert.Throws<ArgumentException>(() => adder.Plan(request with { Name = name }));
        Assert.Throws<InvalidOperationException>(() => adder.Plan(request with { AddEndpoint = true }));
        Assert.Throws<InvalidOperationException>(() => adder.Plan(request with { Arena = true }));
        var plan = adder.Plan(request);
        project.Write("Shared/Shared.csproj", "<Project><!--changed--></Project>");
        var snapshot = project.Snapshot();
        await Assert.ThrowsAsync<IOException>(() => adder.AddAsync(plan, TestContext.Current.CancellationToken));
        Assert.Equal(snapshot, project.Snapshot());
        Assert.Empty(Directory.GetDirectories(project.RootPath, ".client-add-*"));
    }

    [Fact]
    public async Task AddClient_BindsSelectedDirectoriesMissingFilesAndContractReferences()
    {
        using var project = TestProject.Create();
        project.Write("Client/Client.csproj", "<Project/>");
        var root = project.RootPath;
        Directory.Move(Path.Combine(root, "Shared"), Path.Combine(root, "Contracts"));
        var adder = new LakonaClientAdder();
        var request = new LakonaClientAddRequest(root, "NewPlayer", LakonaClientEngine.Console);
        var first = adder.Plan(request);
        Assert.Contains("Contracts", first.ToString());
        project.Write("Shared/Shared.csproj", "<Project/>");
        await Assert.ThrowsAsync<IOException>(() => adder.AddAsync(first, TestContext.Current.CancellationToken));
        Assert.Throws<InvalidOperationException>(() => adder.Plan(request));
        project.Write("Server/App/Server.App.csproj", """
            <Project><ItemGroup><ProjectReference Include="..\..\Contracts\Shared.csproj" /></ItemGroup></Project>
            """);
        var actual = adder.Plan(request);
        Assert.Equal(Path.Combine(root, "Contracts"), actual.Project.SharedPath);
        var unity = adder.Plan(request with { Engine = LakonaClientEngine.Unity });
        project.Write("Contracts/Existing.asmdef", "{}");
        await Assert.ThrowsAsync<IOException>(() => adder.AddAsync(unity, TestContext.Current.CancellationToken));
        Assert.False(Directory.Exists(actual.ClientPath));
        project.Write("Second/App/Server.App.csproj", "<Project/>");
        Assert.Throws<IOException>(actual.Files.Validate);
    }

    [Theory]
    [InlineData("true", "localhost", 20002)]
    [InlineData("true", "*", 20002)]
    [InlineData("true", "0.0.0.0", 20002)]
    [InlineData("false", "localhost", 20001)]
    [InlineData("true", "192.0.2.11", 20001)]
    public void EndpointPreviewAgreesWithHostAndIncludesActiveBindings(string enabled, string address, int expected)
    {
        using var project = TestProject.Create();
        project.Write("Client/index.html", "");
        var json = $$$"""
            { "lakona": {
                "management":{"http":{"port":"20001","host":"{{{address}}}"},"admin":{"enabled":"{{{enabled}}}" } },
                "endpoints":[{"transport":"websocket","serializer":"web-json-v1","port":"20000","path":"/ws",
                    "rpcServices":["*"],"excludeRpcServices":["Admin"],"reliablePush":"true"}]
            } }
            """;
        project.Write("Server/App/appsettings.json", json);
        using var stream = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(json));
        var config = new ConfigurationBuilder().AddJsonStream(stream).Build();
        var runtime = LakonaGameRuntimeOptions.FromConfiguration(config);
        var bound = Assert.Single(runtime.Endpoints);
        var adder = new LakonaClientAdder();
        var request = new LakonaClientAddRequest(project.RootPath, "Browser", LakonaClientEngine.Web);
        var web = adder.Plan(request);
        Assert.Equal(bound.Port, web.Endpoint.Port);
        Assert.True(bound.ReliablePush);
        Assert.Contains("ReliablePush true", web.ListenerPolicy);
        Assert.Contains(Assert.Single(bound.RpcServices), web.ListenerPolicy);
        Assert.Contains(Assert.Single(bound.ExcludeRpcServices), web.ListenerPolicy);
        var native = request with { Engine = LakonaClientEngine.Console, Transport = LakonaTransport.Tcp };
        Assert.Equal(expected, adder.Plan(native).Endpoint.Port);
        Assert.Equal(20001, adder.Plan(native with { Transport = LakonaTransport.Kcp }).Endpoint.Port);
        if (expected == 20002)
        {
            var conflict = Assert.Throws<ArgumentException>(() => adder.Plan(native with { Port = 20001, AddEndpoint = true }));
            Assert.Contains("Management:Http", conflict.Message);
        }
    }

    [Theory]
    [InlineData("Condition=\"'$(TargetFramework)' == 'net8.0'\"")]
    [InlineData("ExcludeAssets=\"analyzers\"")]
    [InlineData("IncludeAssets=\"compile\"")]
    public void ExtensionRefusesConditionalOrIncompleteWebAssets(string attributes)
    {
        using var project = TestProject.Create();
        project.Write("Client/Client.csproj", "<Project/>");
        var spec = new global::Lakona.ProjectSystem.Generation.Domain.ProjectSpecFactory().Create(new("Game", null, LakonaClientEngine.Console));
        var host = new global::Lakona.ProjectSystem.Generation.Planning.GenerationPlanBuilder(project.RootPath);
        new global::Lakona.ProjectSystem.Generation.Rendering.Server.ServerAppRenderer().AddFiles(spec, host);
        foreach (var file in host.Build().Files)
            project.Write(file.RelativePath, file.Content);
        const string target = "Server/App/Server.App.csproj";
        var text = File.ReadAllText(Path.Combine(project.RootPath, target));
        var adder = new LakonaClientAdder();
        var request = new LakonaClientAddRequest(project.RootPath, "Page", LakonaClientEngine.Web, AddEndpoint: true);
        Assert.NotEmpty(adder.Plan(request).ChangesOutsideClient);
        project.Write(target, text.Replace("</Project>",
            $"<ItemGroup><PackageReference Include=\"Lakona.Game.Web\" Version=\"0.3.1\" {attributes} /></ItemGroup></Project>"));
        var before = project.Snapshot();
        var exception = Assert.Throws<InvalidOperationException>(() => adder.Plan(request));
        Assert.Contains("Lakona.Game.Web", exception.Message);
        Assert.Equal(before, project.Snapshot());
    }

    private sealed class TestProject : IDisposable
    {
        private TestProject(string rootPath)
        {
            RootPath = rootPath;
        }

        public string RootPath { get; }

        public static TestProject Create()
        {
            var project = new TestProject(Path.Combine(Path.GetTempPath(), "Lakona.ProjectSystem.Tests", Guid.NewGuid().ToString("N")));
            project.Write("Shared/Shared.csproj", "<Project />\n");
            project.Write("Server/Server.slnx", "<Solution />\n");
            project.Write(
                "Server/BuildTag.props",
                "<Project><PropertyGroup><LakonaBuildTag>Release1</LakonaBuildTag></PropertyGroup></Project>\n");
            project.Write(
                "Server/App/Server.App.csproj",
                "<Project><ItemGroup><PackageReference Include=\"Lakona.Game.Server\" Version=\"0.25.19\" /></ItemGroup></Project>\n");
            project.Write("Server/Hotfix/Server.Hotfix.csproj", "<Project />\n");
            return project;
        }

        public void Write(string relativePath, string content)
        {
            var path = Path.Combine(RootPath, relativePath.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, content);
        }

        public string[] Snapshot()
        {
            return Directory.GetFiles(RootPath, "*", SearchOption.AllDirectories)
                .Select(path => $"{Path.GetRelativePath(RootPath, path)}:{File.ReadAllText(path)}")
                .Order(StringComparer.Ordinal)
                .ToArray();
        }

        public void Dispose()
        {
            if (Directory.Exists(RootPath))
            {
                Directory.Delete(RootPath, recursive: true);
            }
        }
    }
}
