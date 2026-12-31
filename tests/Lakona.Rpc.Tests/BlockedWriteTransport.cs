using System.Threading.Channels;
using Lakona.Rpc.Core;

namespace Lakona.Rpc.Tests;

internal sealed class BlockedWriteTransport(RpcFrameType blockedType) : ITransport
{
    private readonly Channel<TransportFrame> _incoming = Channel.CreateUnbounded<TransportFrame>();
    private int _pingsSinceBlocked;
    public TaskCompletionSource WriteStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource WriteCanceled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource ReleaseWrite { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource<bool> WriteReturned { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public bool BlockSynchronously { get; init; }
    public bool ReturnWriteError { get; init; }
    public bool ThrowOnWriteCancellation { get; init; }
    public int PingsSinceBlocked => Volatile.Read(ref _pingsSinceBlocked);
    public int Disposals { get; private set; }
    public bool IsConnected { get; private set; } = true;
    public ValueTask ConnectAsync(CancellationToken ct = default) => default;
    public void Enqueue(TransportFrame frame) => _incoming.Writer.TryWrite(frame);
    public ValueTask<TransportFrame> ReceiveFrameAsync(CancellationToken ct = default) => _incoming.Reader.ReadAsync(ct);

    public async ValueTask SendFrameAsync(ReadOnlyMemory<byte> frame, CancellationToken ct = default)
    {
        var type = RpcEnvelopeCodec.PeekFrameType(frame.Span);
        if (type == RpcFrameType.KeepAlivePing)
        {
            // An early probe can precede the application write on a busy test machine.
            if (blockedType != type && !WriteStarted.Task.IsCompleted)
            {
                var ping = RpcEnvelopeCodec.DecodeKeepAlivePing(frame.Span);
                Enqueue(RpcEnvelopeCodec.EncodeKeepAlivePong(new RpcKeepAlivePongEnvelope
                {
                    TimestampTicksUtc = ping.TimestampTicksUtc
                }));
                return;
            }
            Interlocked.Increment(ref _pingsSinceBlocked);
        }

        if (type != blockedType || !WriteStarted.TrySetResult()) return;
        using var canceled = ct.Register(() =>
        {
            WriteCanceled.TrySetResult();
            if (ThrowOnWriteCancellation) throw new IOException("Injected write cancellation failure.");
        });
        var original = frame.ToArray();
        // The transport still owns its borrow after cancellation until it returns.
        if (BlockSynchronously) ReleaseWrite.Task.GetAwaiter().GetResult();
        else await ReleaseWrite.Task;
        WriteReturned.TrySetResult(frame.Span.SequenceEqual(original));
        if (ReturnWriteError) throw new IOException("Injected late write failure.");
        ct.ThrowIfCancellationRequested();
    }

    public ValueTask DisposeAsync()
    {
        Disposals++;
        IsConnected = false;
        _incoming.Writer.TryComplete();
        while (_incoming.Reader.TryRead(out var frame)) frame.Dispose();
        return default;
    }
}
