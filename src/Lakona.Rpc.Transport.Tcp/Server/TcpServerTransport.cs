using System.Net;
using System.Net.Sockets;
using Lakona.Rpc.Core;

namespace Lakona.Rpc.Transport.Tcp
{
    /// <summary>
    ///     ITransport implementation that wraps an accepted TcpClient (server side).
    ///     Uses the same length-prefix framing (4-byte big-endian + payload) as the Unity TcpTransport.
    /// </summary>
    public sealed class TcpServerTransport : ITransport, IRemoteEndPointProvider
    {
        private const int MaxFrameSize = RpcProtocolLimits.DefaultMaxTransportFrameSize;

        private readonly TcpClient _client;
        private bool _disposed;
        private TcpPipeFraming? _framing;

        public TcpServerTransport(TcpClient client)
        {
            _client = client ?? throw new ArgumentNullException(nameof(client));
            RemoteEndPoint = client.Client.RemoteEndPoint;
        }

        public EndPoint? RemoteEndPoint { get; }

        public bool IsConnected => !_disposed && (_framing?.IsOpen ?? true) && _client.Connected;

        public ValueTask ConnectAsync(CancellationToken ct = default)
        {
            if (_disposed)
                throw new ObjectDisposedException(nameof(TcpServerTransport));
            if (_framing is not null)
                _framing.ThrowIfClosed();
            else
                _framing = new TcpPipeFraming(_client.GetStream(), MaxFrameSize);
            return default;
        }

        public async ValueTask SendFrameAsync(ReadOnlyMemory<byte> frame, CancellationToken ct = default)
        {
            var framing = _framing ?? throw new InvalidOperationException("Not connected.");

            await framing.SendFrameAsync(frame, ct).ConfigureAwait(false);
        }

        public async ValueTask<TransportFrame> ReceiveFrameAsync(CancellationToken ct = default)
        {
            var framing = _framing ?? throw new InvalidOperationException("Not connected.");

            return await framing.ReceiveFrameAsync(ct).ConfigureAwait(false);
        }

        public async ValueTask DisposeAsync()
        {
            if (_disposed)
                return;
            _disposed = true;
            var framing = _framing;
            _framing = null;
            try
            {
                if (framing is not null)
                    await framing.DisposeAsync().ConfigureAwait(false);
            }
            finally
            {
                _client.Dispose();
            }
        }
    }
}
