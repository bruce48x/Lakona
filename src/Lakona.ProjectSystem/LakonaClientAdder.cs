using System.Text.Json.Nodes;
using Lakona.Game.Web;
using System.Text.RegularExpressions;
using Lakona.ProjectSystem.Generation.Domain;
using Lakona.ProjectSystem.Generation.Execution;
using Lakona.ProjectSystem.Generation.Planning;
using Lakona.ProjectSystem.Generation.Rendering.Client;
using Lakona.ProjectSystem.Generation.Rendering.Shared;

namespace Lakona.ProjectSystem;

public sealed record LakonaClientAddRequest(
    string RootPath, string Name, LakonaClientEngine Engine,
    LakonaClientEngineVersion? Version = null,
    LakonaTransport? Transport = null, LakonaSerializer? Serializer = null,
    int? Port = null, bool AddEndpoint = false,
    LakonaNuGetForUnitySource NuGetSource = LakonaNuGetForUnitySource.Embedded,
    string? EditorPath = null, string? DotNetPath = null, bool Arena = false, string? Host = null);

public sealed class LakonaClientAddPlan
{
    internal LakonaClientAddPlan(LakonaClientAddRequest request, LakonaProjectInspection project)
    {
        Request = request;
        Files = new ClientFileTransaction(project.RootPath);
        Project = ClientProjectInputs.Bind(project, Files);
    }

    internal LakonaClientAddRequest Request { get; }
    internal LakonaProjectInspection Project { get; }
    internal ClientFileTransaction Files { get; }
    internal Dictionary<string, string> Changes => Files.Changes;
    internal LakonaProjectSpec Spec { get; set; } = null!;
    internal ClientEndpoint Endpoint { get; set; } = null!;
    public string ClientPath => Path.Combine(Project.RootPath, Request.Name);
    public IReadOnlyList<string> ChangesOutsideClient => Changes.Keys.Select(p => Path.GetRelativePath(Project.RootPath, p)).ToArray();
    public string Connection => Endpoint.ToString();
    public string? ListenerPolicy { get; internal set; }
    public string? Notice { get; internal set; }

    internal void Warn(string message) => Notice = Notice == null ? message : Notice + Environment.NewLine + message;

    public override string ToString() => string.Join(Environment.NewLine,
        new[] { $"+ {ClientPath}", $"Shared = {Project.SharedPath}", $"Server = {Project.ServerPath}", Connection }
        .Concat(Request.Engine == LakonaClientEngine.Web ? ["+ lakona.js, lakona.d.ts"] : Array.Empty<string>())
        .Concat(ListenerPolicy == null ? [] : new[] { ListenerPolicy })
        .Concat(Changes.Select(p => (Files.Inputs[p.Key] == null ? "+ " : "~ ") + Path.GetRelativePath(Project.RootPath, p.Key)))
        .Concat(Notice == null ? [] : new[] { Notice }));

    internal string? Read(string path) => Files.Read(path);
}

public sealed class LakonaClientAdder
{
    public LakonaClientAddPlan Plan(LakonaClientAddRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.RootPath);
        var name = request.Name;
        if (string.IsNullOrWhiteSpace(name) || !Regex.IsMatch(name, @"\A[\p{L}\p{N}_][\p{L}\p{N}_ .-]{0,79}\z") ||
            name.EndsWith('.') || name.EndsWith(' ') ||
            Regex.IsMatch(name, @"^(con|prn|aux|nul|com[1-9]|lpt[1-9]|shared|server|_artifacts|bin|obj)(\.|$)", RegexOptions.IgnoreCase))
            throw new ArgumentException("Choose a single valid client directory name.");
        var project = new LakonaProjectInspector().Inspect(Path.TrimEndingDirectorySeparator(request.RootPath));
        if (!project.IsRecognized || project.ServerPath == null || project.SharedPath == null ||
            project.Diagnostics.Any(d => d.Code is "missing-project-file" or "server-project-unreadable"))
            throw new InvalidOperationException("Select an existing Lakona project with Shared and Server.");
        var plan = new LakonaClientAddPlan(request, project);
        EnsureFree(plan);
        project = plan.Project;
        var shared = project.SharedPath!;
        plan.Files.CheckRecovery();
        plan.Files.Recheck(() => EnsureFree(plan));
        if (request.Engine == LakonaClientEngine.Web)
            ClientProjectInputs.TrackWebSources(plan.Files, shared);
        if (project.LakonaVersion != new PackageCatalog().LakonaGameServer)
            plan.Notice = "Check SDK compatibility with this server version. Existing package versions will be retained.";
        plan.Endpoint = ClientEndpoint.Resolve(plan);
        if (request.Host != null)
        {
            if (Uri.CheckHostName(request.Host) == UriHostNameType.Unknown) throw new ArgumentException("Invalid --host.");
            plan.Endpoint = plan.Endpoint with { Host = request.Host };
        }
        if (request.Engine == LakonaClientEngine.Web && !plan.Changes.ContainsKey(Path.Combine(project.ServerPath!, "App", "WebPreview.cs")))
            plan.Warn($"Serve {name} over HTTP. Refresh the SDK with lakona-tool client generate.");
        var spec = new ProjectSpecFactory().Create(new(name, project.RootPath, request.Engine, request.Version,
            plan.Endpoint.Transport, plan.Endpoint.Serializer, request.NuGetSource, ClientEditorPath: request.EditorPath)
            { DotNetExecutablePath = request.DotNetPath });
        if (ClientEnginePolicy.IsUnityCompatible(spec.ClientEngine))
        {
            var package = Path.Combine(shared, "package.json");
            var asmdef = Path.Combine(shared, "Shared.asmdef");
            var id = ProjectLayout.Create(project.Name, null).UnityPackageId;
            if (plan.Read(package) is { } existing)
            {
                var packageName = JsonNode.Parse(existing)?["name"]?.GetValue<string>();
                if (packageName == null || !Regex.IsMatch(packageName, @"\A[a-z0-9._-]+\z"))
                    throw new InvalidOperationException($"Invalid package name in {package}");
                spec = spec with { SharedPackageName = packageName };
            }
            else
            {
                spec = spec with { Layout = spec.Layout with { UnityPackageId = id } };
                plan.Changes.Add(package, SharedProjectRenderer.RenderPackageJson(spec));
            }
            var definition = plan.Read(asmdef);
            if (definition == null)
            {
                ClientProjectInputs.RequireNoAssemblyDefinitions(plan.Files, shared);
                var content = SharedProjectRenderer.RenderAsmdef(spec);
                if (plan.Read(Path.Combine(shared, "Shared.csproj"))!.Contains("System.Text.Json", StringComparison.Ordinal))
                    content = content.Replace("\"MemoryPack.Core.dll\",", "\"MemoryPack.Core.dll\",\n    \"System.Text.Json.dll\",");
                plan.Changes.Add(asmdef, content);
            }
            else if (JsonNode.Parse(definition)?["name"]?.GetValue<string>() != "Shared")
                throw new InvalidOperationException($"Conflicting assembly definition: {asmdef}");
        }
        if (request.Arena)
        {
            if (plan.Endpoint.Host != "127.0.0.1" || plan.Endpoint.Route is not ("" or "/ws"))
                throw new ArgumentException("Arena needs the local starter endpoint. Use the minimal template.");
            var contracts = new GenerationPlanBuilder(project.RootPath);
            new SharedContractsRenderer().AddFiles(spec, contracts);
            foreach (var file in contracts.Build().Files)
            {
                var source = plan.Read(Path.Combine(shared, file.RelativePath["Shared/".Length..]));
                if (source?.ReplaceLineEndings("\n").Trim() != file.Content.ReplaceLineEndings("\n").Trim())
                    throw new InvalidOperationException("Arena requires the original starter contracts. Choose minimal.");
            }
        }
        plan.Spec = spec with { ServerPort = plan.Endpoint.Port, SharedDirectory = Path.GetFileName(shared) };
        return plan;
    }

    private static void EnsureFree(LakonaClientAddPlan plan)
    {
        if (Directory.EnumerateFileSystemEntries(plan.Project.RootPath).Any(path =>
            Path.GetFileName(path).Equals(plan.Request.Name, StringComparison.OrdinalIgnoreCase)))
            throw new IOException($"Client destination already exists: {plan.ClientPath}");
    }

    public async Task AddAsync(LakonaClientAddPlan plan, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(plan);
        cancellationToken.ThrowIfCancellationRequested();
        plan.Files.Validate();
        var spec = plan.Spec;
        var restorer = new UnityDependencyRestorer();
        UnityRestoreInputs? inputs = null;
        if (ClientEnginePolicy.IsUnityCompatible(spec.ClientEngine))
        {
            inputs = await restorer.PrepareAsync(spec, cancellationToken).ConfigureAwait(false);
            spec = spec with { ClientEditorVersion = inputs.Editor.Version, ClientEditorRevision = inputs.Editor.Revision,
                UnityPackages = inputs.Packages };
        }
        var root = plan.Project.RootPath;
        var stage = FilePublication.NewStage(root);
        var builder = new GenerationPlanBuilder(stage);
        AdditionalClientRenderer.Render(spec, builder, plan.Endpoint, plan.Request.Arena);
        var generation = builder.Build();
        var restored = inputs == null ? null : await restorer.RestoreAsync(generation, inputs, cancellationToken).ConfigureAwait(false);
        using (restored)
        {
            await new GenerationExecutor(new TransactionalOutputWriter()).ExecuteAsync(generation, restored?.RootPath, cancellationToken)
                .ConfigureAwait(false);
        }
        if (restored?.CleanupNotice != null) plan.Warn(restored.CleanupNotice);
        try
        {
            if (spec.ClientEngine == ClientEngine.Web)
            {
                plan.Files.Validate();
                await LakonaWebSdkGenerator.ExportAsync(root, plan.Project.SharedPath!, plan.Project.ServerPath!,
                    Path.Combine(stage, "Client"), spec.DotNetExecutablePath, cancellationToken).ConfigureAwait(false);
            }
            EnsureFree(plan);
            if (plan.Files.Publish(stage, cancellationToken, plan.ClientPath) is { } notice)
                plan.Warn(notice);
        }
        finally
        {
            if (FilePublication.Cleanup(stage) is { } notice) plan.Warn(notice);
        }
    }
}
