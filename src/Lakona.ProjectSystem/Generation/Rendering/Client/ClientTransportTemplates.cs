using Lakona.ProjectSystem.Generation.Domain;

namespace Lakona.ProjectSystem.Generation.Rendering.Client;

internal static class ClientTransportTemplates
{
    public static string PathHelper(TransportKind transport) => transport == TransportKind.WebSocket
        ? """
          private static string NormalizePath(string path) => string.IsNullOrWhiteSpace(path) ? "" : path.StartsWith("/", StringComparison.Ordinal) ? path : "/" + path;
          """
        : string.Empty;
}
