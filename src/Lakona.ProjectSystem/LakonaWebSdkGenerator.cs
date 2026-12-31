using System.ComponentModel;
using System.Xml.Linq;
using Lakona.Game.Web;
using Lakona.ProjectSystem.Generation.Domain;
using Lakona.ProjectSystem.Packaging.Server;

namespace Lakona.ProjectSystem;

public sealed class LakonaWebSdkGenerator
{
    private static readonly string[] Assets = ["lakona.js", "lakona.d.ts"];

    public LakonaWebSdkPlan Plan(string rootPath, string? name = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(rootPath);
        var project = new LakonaProjectInspector().Inspect(Path.TrimEndingDirectorySeparator(rootPath));
        if (project.SharedPath == null || project.ServerPath == null)
            throw new InvalidOperationException("Run client generate from a Lakona project root.");
        var clients = project.Clients.Where(c => c.Engine == LakonaProjectClient.Web &&
            (name == null || c.Name.Equals(name, StringComparison.OrdinalIgnoreCase))).ToArray();
        if (clients.Length == 0 || (name != null && clients.Length != 1))
            throw new InvalidOperationException(name == null ? "No Web client found." : $"Choose a unique Web client with --name. Invalid selection: {name}");

        var root = project.RootPath;
        var files = new ClientFileTransaction(root);
        files.CheckRecovery();
        project = ClientProjectInputs.Bind(project, files);
        ClientProjectInputs.TrackWebSources(files, project.SharedPath!);
        var unconfirmed = new List<string>();
        var conflicts = new List<string>();
        foreach (var client in clients)
        {
            var directory = client.Path;
            files.CheckPath(directory);
            var created = Directory.GetCreationTimeUtc(directory);
            files.Recheck(() =>
            {
                if (!Directory.Exists(directory) || Directory.GetCreationTimeUtc(directory) != created)
                    throw new IOException($"Web directory changed after preview. Review again: {directory}");
            });
            var index = files.Read(Path.Combine(directory, "index.html"));
            var managed = index?.Split('\n').Any(line => line.Trim() == WebSdkFile.Marker) == true;
            foreach (var asset in Assets)
            {
                var path = Path.Combine(directory, asset);
                var content = files.Read(path, int.MaxValue);
                if (content == null) continue;
                if (files.IsPlainUtf8(path) && WebSdkFile.IsGenerated(asset, content)) managed = true;
                else conflicts.Add(path);
            }
            if (name == null && !managed && !LegacyImport("main.js") && !LegacyImport("lakona-connection.js"))
                unconfirmed.Add(directory);

            bool LegacyImport(string file)
            {
                var content = files.Read(Path.Combine(directory, file));
                if (content == null) return false;
                using var lines = new StringReader(content.TrimStart());
                return lines.ReadLine()?.TrimEnd(';', ' ') == "import { LakonaGameClient } from \"./lakona.js\"";
            }
        }
        var targets = clients.Select(c => c.Path).ToArray();
        files.Recheck(() =>
        {
            var current = new LakonaProjectInspector().Inspect(root);
            if (current.ServerPath != project.ServerPath ||
                targets.Any(path => !current.Clients.Any(c => c.Engine == LakonaProjectClient.Web && c.Path == path)))
                throw new IOException("Web project layout changed after preview. Review again.");
        });
        return new(project, files, targets, name != null, unconfirmed, conflicts);
    }

    public async Task<IReadOnlyList<string>> GenerateAsync(string rootPath, string? name = null,
        string? dotNetPath = null, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return await ExecuteAsync(Plan(rootPath, name), false, dotNetPath, cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<string>> ExecuteAsync(LakonaWebSdkPlan plan, bool overwrite = false,
        string? dotNetPath = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(plan);
        cancellationToken.ThrowIfCancellationRequested();
        plan.Authorize(overwrite);
        var project = plan.Project;
        var root = project.RootPath;
        var files = plan.Files.Fork();
        files.Validate();
        var stage = Directory.CreateDirectory(FilePublication.NewStage(root)).FullName;
        try
        {
            await ExportAsync(root, project.SharedPath!, project.ServerPath!, stage, dotNetPath, cancellationToken)
                .ConfigureAwait(false);
            foreach (var asset in Assets)
            {
                var content = await File.ReadAllTextAsync(Path.Combine(stage, asset), cancellationToken).ConfigureAwait(false);
                foreach (var directory in plan.Targets)
                {
                    var path = Path.Combine(directory, asset);
                    if (files.Inputs[path] != content) files.Changes.Add(path, content);
                }
            }
            plan.CleanupNotice = files.Publish(stage, cancellationToken);
            return plan.Targets;
        }
        finally
        {
            var cleanup = FilePublication.Cleanup(stage);
            plan.CleanupNotice ??= cleanup;
        }
    }

    // Build only Shared and the Web analyzer. Server.App may have no Web endpoint
    // yet, may be running, or may contain unrelated application build errors.
    internal static async Task ExportAsync(string root, string shared, string server, string output,
        string? dotNetPath, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var work = Directory.CreateDirectory(Path.Combine(root, $".web-sdk-{Guid.NewGuid():N}")).FullName;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromMinutes(3));
        try
        {
            var version = WebPackageVersion(Path.Combine(server, "App", "Server.App.csproj"));
            var reference = Path.GetRelativePath(work, Path.Combine(shared, "Shared.csproj"));
            var project = ExportProject(reference, version);
            await File.WriteAllTextAsync(Path.Combine(work, "Export.csproj"), project, token).ConfigureAwait(false);
            await File.WriteAllTextAsync(Path.Combine(work, "Program.cs"),
                "Lakona.Game.Web.WebAssets.WriteTo(args[0]);", token).ConfigureAwait(false);

            var runner = new DotNetCommandRunner(dotNetPath);
            async Task Run(params string[] args)
            {
                timeout.Token.ThrowIfCancellationRequested();
                var result = await runner.RunAsync(work, args, timeout.Token).ConfigureAwait(false);
                if (result.ExitCode != 0)
                    throw new LakonaProjectCreationException(
                        $"Web SDK generation failed (dotnet {args[0]}): {result.StandardOutput.Trim()} {result.StandardError.Trim()}");
            }
            await Run("build", "Export.csproj", "--configuration", "Debug", "--output", "compiled", "--verbosity", "quiet")
                .ConfigureAwait(false);
            await Run(Path.Combine(work, "compiled", "Export.dll"), output).ConfigureAwait(false);
            foreach (var asset in Assets)
            {
                var path = Path.Combine(output, asset);
                if (!File.Exists(path) || new FileInfo(path).Length == 0)
                    throw new LakonaProjectCreationException($"Web SDK generation did not produce {asset}.");
                // Old analyzers do not include a receipt. Only adopt their output
                // here, where we own the private, initially empty destination.
                var content = await File.ReadAllTextAsync(path, token).ConfigureAwait(false);
                if (!WebSdkFile.IsGenerated(asset, content))
                    await File.WriteAllTextAsync(path, WebSdkFile.Generated(asset, content), token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new LakonaProjectCreationException("Web SDK generation timed out after 3 minutes.");
        }
        catch (Exception ex) when (ex is Win32Exception or IOException or UnauthorizedAccessException or System.Xml.XmlException)
        {
            throw new LakonaProjectCreationException($"Could not generate Web SDK: {ex.Message}", ex);
        }
        finally
        {
            Directory.Delete(work, recursive: true);
        }
    }

    private static string WebPackageVersion(string project)
    {
        var reference = XDocument.Load(project).Descendants("PackageReference").FirstOrDefault(element =>
            string.Equals((string?)element.Attribute("Include"), "Lakona.Game.Web", StringComparison.OrdinalIgnoreCase));
        if (reference == null) return new PackageCatalog().LakonaGameWeb;
        var version = ((string?)reference.Attribute("Version") ?? reference.Element("Version")?.Value)?.Trim();
        if (string.IsNullOrEmpty(version) || version.Contains("$(", StringComparison.Ordinal))
            throw new LakonaProjectCreationException("Web SDK generation requires a literal Lakona.Game.Web package version.");
        return version;
    }

    // LakonaProjectRole activates the Web generator. The temporary exporter
    // has no server binders, so exclude the transitive C# RPC generator here only.
    private static string ExportProject(string sharedProject, string version) => $$"""
        <Project Sdk="Microsoft.NET.Sdk">
          <PropertyGroup>
            <TargetFramework>net10.0</TargetFramework>
            <OutputType>Exe</OutputType>
            <UseAppHost>false</UseAppHost>
            <LakonaProjectRole>ServerApp</LakonaProjectRole>
            <NuGetAudit>false</NuGetAudit>
          </PropertyGroup>
          <ItemGroup>
            <ProjectReference Include="{{System.Security.SecurityElement.Escape(sharedProject)}}" />
            <PackageReference Include="Lakona.Game.Web" Version="{{System.Security.SecurityElement.Escape(version)}}" PrivateAssets="all" />
          </ItemGroup>
          <Target Name="KeepWebGenerator" BeforeTargets="CoreCompile">
            <ItemGroup>
              <Analyzer Remove="@(Analyzer)" Condition="'%(Analyzer.Filename)' == 'Lakona.Rpc.Analyzers'" />
            </ItemGroup>
          </Target>
        </Project>
        """;
}
