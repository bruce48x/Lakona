using Lakona.ProjectSystem.Generation.Domain;

namespace Lakona.ProjectSystem.Generation.Rendering.Client;

internal static class ClientTransportTemplates
{
    // A recovery attempt must create a new transport without reading scene fields.
    public static (string Capture, string Factory) ArenaTransport(TransportKind transport)
    {
        const string endpoint = "var (host, port) = (_serverHost, _serverPort);";
        return transport switch
        {
            TransportKind.Tcp => (endpoint, "() => new TcpTransport(host, port)"),
            TransportKind.Kcp => (endpoint, "() => new KcpTransport(host, port)"),
            TransportKind.WebSocket => ("var url = $\"ws://{_serverHost}:{_serverPort}{NormalizePath(_serverPath)}\";", "() => new WsTransport(url)"),
            _ => throw new ArgumentOutOfRangeException(nameof(transport), transport, null)
        };
    }

    public static string PathHelper(TransportKind transport) => transport == TransportKind.WebSocket
        ? """
          private static string NormalizePath(string path) => string.IsNullOrWhiteSpace(path) ? "" : path.StartsWith("/", StringComparison.Ordinal) ? path : "/" + path;
          """
        : string.Empty;
}
