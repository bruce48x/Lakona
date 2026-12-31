using System;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Lakona.Rpc.Core;

namespace Lakona.Rpc.Transport.Tcp
{
    public sealed class TcpTransport : ITransport
    {
        private const int MaxFrameSize = RpcProtocolLimits.DefaultMaxTransportFrameSize;

        private readonly string _host;
        private readonly int _port;
        private TcpClient? _client;
        private TcpPipeFraming? _framing;

        public TcpTransport(string host, int port)
        {
            _host = host ?? throw new ArgumentNullException(nameof(host));
            _port = port;
        }

        public bool IsConnected => _framing?.IsOpen == true && _client?.Connected == true;

        public async ValueTask ConnectAsync(CancellationToken ct = default)
        {
            if (_framing is not null)
            {
                _framing.ThrowIfClosed();
                return;
            }

            var client = new TcpClient();
            try
            {
#if NET10_0_OR_GREATER || NET8_0_OR_GREATER
                await client.ConnectAsync(_host, _port, ct).ConfigureAwait(false);
#else
                using var registration = ct.Register(static state =>
                {
                    try
                    {
                        ((TcpClient)state!).Dispose();
                    }
                    catch
                    {
                    }
                }, client);

                try
                {
                    await client.ConnectAsync(_host, _port).ConfigureAwait(false);
                }
                catch (ObjectDisposedException) when (ct.IsCancellationRequested)
                {
                    throw new OperationCanceledException(ct);
                }
                catch (SocketException) when (ct.IsCancellationRequested)
                {
                    throw new OperationCanceledException(ct);
                }
#endif
                _framing = new TcpPipeFraming(client.GetStream(), MaxFrameSize);
                _client = client;
            }
            catch
            {
                client.Dispose();
                throw;
            }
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
            var framing = _framing;
            _framing = null;
            try
            {
                if (framing is not null)
                    await framing.DisposeAsync().ConfigureAwait(false);
            }
            finally
            {
                _client?.Dispose();
                _client = null;
            }
        }
    }
}
