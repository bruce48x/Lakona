using System;
using System.Threading;
using System.Threading.Tasks;
using Lakona.Rpc.Client;
using Lakona.Rpc.Core;
using Lakona.Rpc.Transport.Tcp;
using UnityEngine;

namespace Rpc.Testing
{
    public class RpcConnectionTester : RpcConnectionTesterBase
    {
        [SerializeField] private RpcEndpointSettings _endpoint = RpcEndpointSettings.CreateTcp("127.0.0.1", 20000);

        protected override RpcEndpointSettings Endpoint => _endpoint;
        protected override string RuntimeTitle => "RpcCall.MemoryPack Runtime";
        protected override RpcTransportKind TransportKind => RpcTransportKind.Tcp;

        protected override RpcClientOptions CreateClientOptions()
        {
            return new RpcClientOptions(
                new SessionTcpTransport(_endpoint.Host, _endpoint.Port),
                new global::Lakona.Rpc.Serializer.MemoryPack.MemoryPackRpcSerializer());
        }

        private sealed class SessionTcpTransport : ITransport
        {
            private readonly TcpTransport _tcp;
            private readonly Lazy<Task> _close;

            public SessionTcpTransport(string host, int port)
            {
                _tcp = new TcpTransport(host, port);
                _close = new Lazy<Task>(() => _tcp.DisposeAsync().AsTask());
            }

            public bool IsConnected => _tcp.IsConnected;

            public ValueTask ConnectAsync(CancellationToken ct = default) => _tcp.ConnectAsync(ct);

            public ValueTask SendFrameAsync(ReadOnlyMemory<byte> frame, CancellationToken ct = default) =>
                _tcp.SendFrameAsync(frame, ct);

            public async ValueTask<TransportFrame> ReceiveFrameAsync(CancellationToken ct = default)
            {
                // ConnectAsync's linked token expires after the handshake. The receive loop uses
                // the connection lifetime. Close the socket to interrupt a pending Mono read.
                using var cancellation = ct.Register(() => { _ = _close.Value; });
                ct.ThrowIfCancellationRequested();
                return await _tcp.ReceiveFrameAsync(ct).ConfigureAwait(false);
            }

            public ValueTask DisposeAsync() => new ValueTask(_close.Value);
        }
    }
}
