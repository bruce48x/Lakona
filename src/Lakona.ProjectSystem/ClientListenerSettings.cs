using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Lakona.ProjectSystem;

internal static class ClientListenerSettings
{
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
}
