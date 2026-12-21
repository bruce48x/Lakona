using System.Net.WebSockets;
using Lakona.Rpc.Core;

namespace Lakona.Rpc.Transport.WebSocket;

public sealed class WsTransport : ITransport, IRpcScheduledTransport
{
    // The Unity player registers its bridge before scenes load. Never construct
    // ClientWebSocket (even speculatively) on a JavaScript-only platform.
    private static Func<Uri, ITransport>? _unityClientFactory;

    /// <summary>Called once by the bundled player plugin before any scene loads.</summary>
    [System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]
    public static void RegisterUnityClient(Func<Uri, ITransport> factory)
    {
        if (factory == null) throw new ArgumentNullException(nameof(factory));
        if (Interlocked.CompareExchange(ref _unityClientFactory, factory, null) != null)
            throw new InvalidOperationException("The Unity WebSocket client is already registered.");
    }

    private readonly ITransport _client;
    RpcClientScheduler IRpcScheduledTransport.Scheduler => RpcClientScheduler.For(_client);

    public WsTransport(string url) : this(ParseUrl(url)) { }

    public WsTransport(Uri uri)
    {
        if (uri is null) throw new ArgumentNullException(nameof(uri));
        _client = _unityClientFactory?.Invoke(uri) ?? new DotNetWsClient(uri);
    }

    private static Uri ParseUrl(string url)
    {
        if (string.IsNullOrWhiteSpace(url))
            throw new ArgumentException("WebSocket URL is required.", nameof(url));

        return new Uri(url, UriKind.Absolute);
    }

    public bool IsConnected => _client.IsConnected;
    public ValueTask ConnectAsync(CancellationToken ct = default) => _client.ConnectAsync(ct);
    public ValueTask SendFrameAsync(ReadOnlyMemory<byte> frame, CancellationToken ct = default) =>
        _client.SendFrameAsync(frame, ct);
    public ValueTask<TransportFrame> ReceiveFrameAsync(CancellationToken ct = default) =>
        _client.ReceiveFrameAsync(ct);
    public ValueTask DisposeAsync() => _client.DisposeAsync();
}

internal sealed class DotNetWsClient : ITransport
{
    private readonly Uri _uri;
    private readonly ClientWebSocket _webSocket = new();
    private readonly WsTransportFraming _framing;

    internal DotNetWsClient(Uri uri)
    {
        _uri = uri;
        _framing = new WsTransportFraming(_webSocket);
    }

    public bool IsConnected => !_framing.IsStopping && _webSocket.State == WebSocketState.Open;

    public async ValueTask ConnectAsync(CancellationToken ct = default)
    {
        if (_webSocket.State == WebSocketState.Open)
            return;

        await _webSocket.ConnectAsync(_uri, ct).ConfigureAwait(false);
    }

    public ValueTask SendFrameAsync(ReadOnlyMemory<byte> frame, CancellationToken ct = default)
    {
        return WsTransportFraming.SendFrameAsync(_webSocket, frame, ct);
    }

    public ValueTask<TransportFrame> ReceiveFrameAsync(CancellationToken ct = default)
    {
        return _framing.ReceiveFrameAsync(ct);
    }

    public ValueTask DisposeAsync()
    {
        return _framing.DisposeAsync();
    }
}
