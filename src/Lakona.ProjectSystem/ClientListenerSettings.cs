using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Lakona.ProjectSystem;

internal static class ClientListenerSettings
{
    private sealed record Listener(string Name, string Host, int Port, bool Udp);

    internal static JsonNode? Parse(string? json) => json == null ? null : JsonNode.Parse(json,
        new JsonNodeOptions { PropertyNameCaseInsensitive = true },
        new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip });

    internal static JsonArray List(JsonNode? value, string name)
    {
        if (value == null) return [];
        if (value is JsonValue scalar && scalar.TryGetValue<string>(out var json)) value = Parse(json);
        return value as JsonArray ?? throw new InvalidOperationException($"Expected an array at {name}.");
    }

    internal static bool Enabled(JsonNode? value, string name)
    {
        if (value == null) return false;
        return bool.TryParse(value.ToString(), out var result) ? result :
            throw new InvalidOperationException($"Expected true or false at {name}.");
    }

    internal static int Port(JsonNode? value, int fallback = 0)
    {
        if (value == null) return fallback;
        if (int.TryParse(value.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var port) &&
            port is >= 1 and <= 65535) return port;
        throw new InvalidOperationException($"Invalid listener port: {value}");
    }

    internal static int SelectPort(JsonNode? options, JsonArray endpoints, LakonaTransport transport,
        int? requested, bool preview)
    {
        var listeners = new List<Listener>();
        foreach (var item in endpoints)
        {
            var name = (string?)item?["Transport"] ?? throw new InvalidOperationException("Missing endpoint transport.");
            listeners.Add(new(name, (string?)item?["Host"] ?? "*", Port(item?["Port"]),
                name.Equals("kcp", StringComparison.OrdinalIgnoreCase)));
        }
        foreach (var http in List(options?["Http"]?["Listeners"], "Http:Listeners"))
            listeners.Add(new("HTTP", (string?)http?["Host"] ?? "*", Port(http?["Port"]), false));
        var management = options?["Management"];
        if (Enabled(options?["Health"]?["Enabled"], "Health:Enabled") ||
            Enabled(management?["Admin"]?["Enabled"], "Management:Admin:Enabled"))
        {
            var http = management?["Http"];
            listeners.Add(new("Management:Http", (string?)http?["Host"] ?? "127.0.0.1", Port(http?["Port"], 20080), false));
        }
        if (preview) listeners.Add(new("WebPreview", "127.0.0.1", 20081, false));
        for (var port = requested ?? 20001; port <= 65535; port++)
        {
            var conflict = listeners.FirstOrDefault(l => l.Port == port && l.Udp == (transport == LakonaTransport.Kcp)
                && OverlapsLocal(l.Host));
            if (conflict == null) return port;
            if (requested.HasValue)
                throw new ArgumentException($"{transport} 127.0.0.1:{port} conflicts with {conflict.Name} {conflict.Host}:{port}.");
        }
        throw new ArgumentException("No listener port is available. Choose a different --port.");
    }

    private static bool OverlapsLocal(string host) =>
        host is "" or "*" or "+" or "0.0.0.0" or "::" ||
        host.Equals("localhost", StringComparison.OrdinalIgnoreCase) ||
        !IPAddress.TryParse(host, out var address) || IPAddress.IsLoopback(address);
}
