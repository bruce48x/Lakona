using System.Text.Json;
using System.Text.Json.Nodes;
using System.Xml.Linq;
using Lakona.ProjectSystem.Generation.Domain;
using Lakona.ProjectSystem.Generation.Planning;
using Lakona.ProjectSystem.Generation.Rendering.Client;
using Lakona.ProjectSystem.Generation.Rendering.Common;
using Lakona.ProjectSystem.Generation.Rendering.Server;

namespace Lakona.ProjectSystem;

internal sealed record ClientEndpoint(LakonaTransport Transport, LakonaSerializer Serializer,
    string Host, int Port, string Route, bool Web)
{
    public string Profile => Web ? "web-json-v1" : Serializer.ToString().ToLowerInvariant();
    public string Url => new UriBuilder("ws", Host, Port, Route).Uri.AbsoluteUri;
    public override string ToString() => $"{Transport} / {Profile}  {Host}:{Port}{Route}";

    public static ClientEndpoint Resolve(LakonaClientAddPlan plan)
    {
        var request = plan.Request;
        var web = request.Engine == LakonaClientEngine.Web;
        if (request.Port is < 1 or > 65535) throw new ArgumentException("Invalid port.");
        if (web && (request.Transport is not (null or LakonaTransport.WebSocket) ||
                    request.Serializer is not (null or LakonaSerializer.Json)))
            throw new ArgumentException("Web requires WebSocket and web-json-v1.");

        var app = Path.Combine(plan.Project.ServerPath!, "App");
        var path = Path.Combine(app, "appsettings.json");
        var settings = plan.Read(path);
        var root = ClientListenerSettings.Parse(settings);
        var options = root?["Lakona"];
        var endpoints = ClientListenerSettings.List(options?["Endpoints"], "Lakona:Endpoints");
        var used = endpoints.Select(node => ClientListenerSettings.Port(node?["Port"])).ToHashSet();
        var candidates = endpoints.Select(Parse).OfType<ClientEndpoint>().Where(e =>
            e.Web == web && (request.Port == null || request.Port == e.Port) &&
            (request.Transport == null || request.Transport == e.Transport) &&
            (request.Serializer == null || request.Serializer == e.Serializer)).ToArray();
        if (candidates.Length > 1)
            throw new InvalidOperationException("Select an endpoint with --port: " + string.Join(", ", candidates.Select(e => e.ToString())));
        if (candidates.Length == 1)
        {
            var selected = candidates[0];
            plan.ListenerPolicy = DescribePolicy(endpoints.Single(node => Parse(node) == selected)!);
            return selected;
        }

        var port = request.Port ?? 20001;
        if (request.Port == null)
            while (used.Contains(port) || port is 20080 or 20081) port++;
        if (port > 65535 || used.Contains(port))
            throw new ArgumentException("Port in use by an incompatible listener. Choose a different --port.");
        var occupied = endpoints.Select(node => (string?)node?["Transport"]).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var transport = request.Transport ?? (web || !occupied.Contains("websocket") ? LakonaTransport.WebSocket :
            !occupied.Contains("tcp") ? LakonaTransport.Tcp : LakonaTransport.Kcp);
        var target = new ClientEndpoint(transport, request.Serializer ?? LakonaSerializer.Json,
            "127.0.0.1", port, transport == LakonaTransport.WebSocket ? "/ws" : "", web);

        if (!request.AddEndpoint)
        {
            plan.Warn("Pending connection. No compatible listener. Configure the server manually or use --add-endpoint when adding the client.");
            return target;
        }

        if (occupied.Contains(transport.ToString()))
            throw new InvalidOperationException($"The server already uses {transport}. Only one listener per transport is supported. Configure a compatible endpoint manually.");
        if (endpoints.Count != 1 || Parse(endpoints[0]) is not { } original ||
            options?["Endpoints"] is not JsonArray || options["Cluster"] != null)
            throw ManualSetup(target);

        // Do not normalize away comments in hand-edited configuration.
        JsonNode.Parse(settings!);
        ExtendHost(plan, app, original, target);
        var added = endpoints[0]!.DeepClone().AsObject();
        added["Port"] = target.Port;
        added["Host"] = target.Host;
        added.Remove("AdvertisedHost");
        added["Transport"] = transport.ToString().ToLowerInvariant();
        added["Serializer"] = target.Profile;
        if (target.Route.Length != 0) added["Path"] = target.Route;
        else added.Remove("Path");
        endpoints.Add((JsonNode)added);
        plan.ListenerPolicy = DescribePolicy(added);
        plan.Changes[path] = root!.ToString().ReplaceLineEndings(settings!.Contains("\r\n") ? "\r\n" : "\n");
        plan.Warn("Restart the server to enable the new listener.");
        return target;
    }

    private static string DescribePolicy(JsonNode item) =>
        $"RpcServices {ClientListenerSettings.List(item["RpcServices"], "RpcServices").ToJsonString()}  " +
        $"ExcludeRpcServices {ClientListenerSettings.List(item["ExcludeRpcServices"], "ExcludeRpcServices").ToJsonString()}  " +
        $"ReliablePush {ClientListenerSettings.Enabled(item["ReliablePush"], "ReliablePush").ToString().ToLowerInvariant()}";

    private static ClientEndpoint? Parse(JsonNode? item)
    {
        if (item == null || ClientListenerSettings.Port(item["Port"]) == 0) return null;
        var profile = ((string?)item["Serializer"])?.ToLowerInvariant();
        var name = ((string?)item["Transport"])?.ToLowerInvariant();
        if (name is not ("websocket" or "tcp" or "kcp")) return null;
        var transport = Enum.Parse<LakonaTransport>(name, true);
        if (profile is not ("json" or "web-json-v1" or "memorypack")) return null;
        if (profile == "web-json-v1" && transport != LakonaTransport.WebSocket) return null;
        var host = (string?)item["AdvertisedHost"];
        if (string.IsNullOrWhiteSpace(host)) host = (string?)item["Host"];
        if (host is null or "" or "*" or "+" or "0.0.0.0" or "::") host = "127.0.0.1";
        var route = (string?)item["Path"];
        return new(transport, profile == "memorypack" ? LakonaSerializer.MemoryPack : LakonaSerializer.Json,
            host, ClientListenerSettings.Port(item["Port"]), transport != LakonaTransport.WebSocket ? "" :
                string.IsNullOrWhiteSpace(route) ? "/ws" : route, profile == "web-json-v1");
    }

    private static InvalidOperationException ManualSetup(ClientEndpoint target) =>
        new($"Cannot safely extend this host. Register {target}, its packages and Lakona:Endpoints manually.");

    private static void ExtendHost(LakonaClientAddPlan plan, string app, ClientEndpoint source, ClientEndpoint target)
    {
        LakonaProjectSpec Spec(ClientEndpoint endpoint) => new ProjectSpecFactory().Create(
            new(plan.Project.Name, null, endpoint.Web ? LakonaClientEngine.Web : LakonaClientEngine.Console,
                Transport: endpoint.Transport, Serializer: endpoint.Serializer));
        var original = Spec(source);
        var additional = Spec(target);
        var program = Path.Combine(app, "Program.cs");
        var existing = plan.Read(program);
        if (existing?.ReplaceLineEndings("\n").Trim() != ServerAppRenderer.RenderProgram(original).ReplaceLineEndings("\n").Trim())
            throw ManualSetup(target);
        var updated = ServerAppRenderer.RenderProgram(original, additional);
        if (updated != ServerAppRenderer.RenderProgram(original)) plan.Changes[program] = updated;

        var project = Path.Combine(app, "Server.App.csproj");
        var content = plan.Read(project)!;
        var host = new ServerAppProject(XDocument.Parse(content));
        host.RequireStandardHost();
        var missing = DependencyPlanner.Create(ProjectTarget.ServerApp, additional).PackageReferences
            .Where(p => p.Id == "Lakona.Game.Web" || p.Id.StartsWith("Lakona.Rpc.Transport.") ||
                p.Id.StartsWith("Lakona.Rpc.Serializer."))
            .Where(p => host.VersionOf(p.Id) == null).ToArray();
        if (missing.Length > 0)
        {
            var end = content.LastIndexOf("</Project>", StringComparison.Ordinal);
            if (end < 0 || !content.TrimEnd().EndsWith("</Project>", StringComparison.Ordinal) || plan.Project.LakonaVersion != new PackageCatalog().LakonaGameServer) throw ManualSetup(target);
            plan.Changes[project] = content.Insert(end,
                $"  <ItemGroup>\n{PackageReferenceRenderer.RenderSdkPackageReferences(missing)}\n  </ItemGroup>\n");
        }
        if (target.Web && !source.Web)
        {
            var preview = Path.Combine(app, "WebPreview.cs");
            if (plan.Read(preview) != null) throw ManualSetup(target);
            plan.Changes[preview] = WebClientRenderer.Read("WebPreview.cs.txt")
                .Replace("../../Client\"", $"../../{plan.Request.Name}\"");
        }
    }
}
