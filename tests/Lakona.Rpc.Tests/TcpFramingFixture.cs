using Lakona.Rpc.Core;
using Lakona.Rpc.Transport.Tcp;

namespace Lakona.Rpc.Tests;

// Bind the public operations of the internal framer once. Tests control only
// its stream and observe completion without inspecting any lifecycle fields.
internal sealed class TcpFramingFixture : IAsyncDisposable
{
    private readonly IAsyncDisposable _framing;
    private readonly Func<ReadOnlyMemory<byte>, CancellationToken, ValueTask> _send;
    private readonly Func<CancellationToken, ValueTask<TransportFrame>> _receive;

    public TcpFramingFixture(Stream stream, int maxFrameSize)
    {
        var type = typeof(TcpTransport).Assembly.GetType("Lakona.Rpc.Transport.Tcp.TcpPipeFraming", throwOnError: true)!;
        _framing = (IAsyncDisposable)Activator.CreateInstance(type, stream, maxFrameSize)!;
        _send = type.GetMethod(nameof(TcpTransport.SendFrameAsync))!
            .CreateDelegate<Func<ReadOnlyMemory<byte>, CancellationToken, ValueTask>>(_framing);
        _receive = type.GetMethod(nameof(TcpTransport.ReceiveFrameAsync))!
            .CreateDelegate<Func<CancellationToken, ValueTask<TransportFrame>>>(_framing);
    }

    public Task SendAsync(ReadOnlyMemory<byte> payload) => _send(payload, CancellationToken.None).AsTask();
    public Task<TransportFrame> ReceiveAsync() => _receive(CancellationToken.None).AsTask();
    public ValueTask DisposeAsync() => _framing.DisposeAsync();
}
