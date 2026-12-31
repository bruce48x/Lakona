using Lakona.ProjectSystem;
using Lakona.Tool.Cli.Options;

namespace Lakona.Tool.Cli.Commands;

internal sealed class ClientCommand(ToolText text, ICliTerminal terminal)
{
    public async Task<int> RunAsync(string[] args, string root, CancellationToken cancellationToken = default)
    {
        if (args is ["list"])
        {
            var project = new LakonaProjectInspector().Inspect(root);
            if (project.SharedPath == null || project.ServerPath == null) throw new CliUsageException(text.RunFromProjectRoot);
            foreach (var client in project.Clients)
            {
                terminal.WriteLine($"{client.Name}\t{client.Engine} {client.Version}\t{client.Path}");
                foreach (var issue in client.Diagnostics) terminal.WriteLine($"  {issue.Message}");
            }
            return 0;
        }
        if (args is ["generate", ..])
        {
            if (args.Length != 1 && args is not [_, "--name", _] and not [_, "--name", _, "--overwrite"])
                throw new CliUsageException("lakona-tool client generate [--name <WebClient> [--overwrite]]");
            try
            {
                var generator = new LakonaWebSdkGenerator();
                var plan = generator.Plan(root, args.Length == 1 ? null : args[2]);
                var targets = await generator.ExecuteAsync(plan, overwrite: args.Length == 4,
                    cancellationToken: cancellationToken).ConfigureAwait(false);
                if (plan.CleanupNotice != null) terminal.WriteErrorLine(plan.CleanupNotice);
                foreach (var path in targets) terminal.WriteLine($"OK  {path}  (lakona.js, lakona.d.ts)");
                return 0;
            }
            catch (Exception ex) when (ex is LakonaProjectCreationException or InvalidOperationException or IOException or UnauthorizedAccessException or System.Xml.XmlException or InvalidDataException)
            {
                terminal.WriteErrorLine($"{text.ErrorPrefix}: {ex.Message}");
                return 1;
            }
        }
        if (args is not ["add", ..]) throw new CliUsageException("lakona-tool client list | client add | client generate");
        var forwarded = new List<string>();
        var dryRun = false;
        var addEndpoint = false;
        var arena = false;
        int? port = null;
        string? host = null;
        for (var i = 1; i < args.Length; i++)
        {
            var option = args[i];
            switch (option)
            {
                case "--dry-run": dryRun = true; break;
                case "--add-endpoint": addEndpoint = true; break;
                case "--host":
                    if (++i >= args.Length) throw new CliUsageException("--host <address>");
                    host = args[i];
                    break;
                case "--port":
                    if (++i >= args.Length || !int.TryParse(args[i], out var number))
                        throw new CliUsageException("--port 1..65535");
                    port = number;
                    break;
                case "--template":
                    if (++i >= args.Length || args[i] is not ("arena" or "minimal"))
                        throw new CliUsageException("--template minimal|arena");
                    arena = args[i] == "arena";
                    break;
                case "--output" or "--membership-provider" or "--deploy-profile":
                    throw new CliUsageException(text.UnexpectedArgument(option));
                default: forwarded.Add(option); break;
            }
        }

        var options = NewProjectOptionParser.Parse(forwarded.ToArray(), text);
        if (!options.HasExplicit(NewProjectOptionPresence.ClientEngine | NewProjectOptionPresence.Name))
            throw new CliUsageException("lakona-tool client add --client-engine <engine> --name <name>");
        var request = new LakonaClientAddRequest(root, options.ProjectName!, options.ClientEngine,
            options.ClientEngineVersion,
            options.HasExplicit(NewProjectOptionPresence.Transport) ? options.Transport : null,
            options.HasExplicit(NewProjectOptionPresence.Serializer) ? options.Serializer : null,
            port, addEndpoint, options.NuGetForUnitySource, Arena: arena, Host: host);
        try
        {
            var adder = new LakonaClientAdder();
            var plan = adder.Plan(request);
            terminal.WriteLine(plan.ToString());
            if (!dryRun)
            {
                var previousNotice = plan.Notice;
                await adder.AddAsync(plan, cancellationToken).ConfigureAwait(false);
                if (plan.Notice != null && plan.Notice != previousNotice) terminal.WriteErrorLine(plan.Notice);
                terminal.WriteLine($"OK  {plan.ClientPath}");
            }
            return 0;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or IOException or
            UnauthorizedAccessException or System.Text.Json.JsonException or System.Xml.XmlException or
            LakonaProjectCreationException or FormatException or InvalidCastException)
        {
            terminal.WriteErrorLine($"{text.ErrorPrefix}: {ex.Message}");
            return 1;
        }
    }
}
