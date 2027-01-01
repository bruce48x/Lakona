using System.Net;
using System.Net.Sockets;
using Lakona.Rpc.Client;
using Lakona.Rpc.Core;
using Lakona.Rpc.Serializer.Json;
using Lakona.Rpc.Transport.Tcp;

namespace Lakona.Rpc.Tests;

public sealed class TcpWriteCancellationTests
{
    [Theory]
    [InlineData(false, "normal")]
    [InlineData(true, "normal")]
    [InlineData(false, "queued")]
    [InlineData(true, "queued")]
    [InlineData(false, "active-read-first")]
    [InlineData(true, "active-read-first")]
    [InlineData(false, "active-write-first")]
    [InlineData(true, "active-write-first")]
    public async Task Only_cancellation_of_an_active_write_ends_the_stream(bool accepted, string mode)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = deadline.Token;
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(ct);
        await using var pair = await Pair.Open(accepted, ct);
        var active = mode is "active-read-first" or "active-write-first";
        var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sender = new ObservedSender(pair.Sender, mode, stopped.Task, ct);
        await using var runtime = new RpcClientRuntime(sender, new JsonRpcSerializer(), RpcKeepAliveOptions.Disabled);
        runtime.SetDispatchSynchronizationContext(null);
        runtime.ConnectionStateChanged += change =>
        {
            if (change.CurrentState == RpcClientConnectionState.Stopped) stopped.TrySetResult();
        };
        var disconnected = new TaskCompletionSource<Exception?>(TaskCreationOptions.RunContinuationsAsynchronously);
        runtime.Disconnected += reason => disconnected.TrySetResult(reason);
        await runtime.StartAsync(ct);
        var payload = new byte[4 * 1024 * 1024];
        new Random(28).NextBytes(payload);
        var first = runtime.CallRawAsync(1, 1, payload, active ? cancellation.Token : ct).AsTask();

        // Wait for actual bytes, without allowing the peer to drain the receive window.
        await pair.WaitForBytes(ct);
        Assert.False(sender.FirstSendEnded.Task.IsCompleted);
        if (mode == "queued")
        {
            var queued = runtime.CallRawAsync(1, 2, new byte[] { 2 }, cancellation.Token).AsTask();
            cancellation.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => queued.WaitAsync(ct));
            Assert.False(sender.FirstSendEnded.Task.IsCompleted);
        }

        var following = runtime.CallRawAsync(1, 3, new byte[] { 3 }, ct).AsTask();
        if (active)
        {
            cancellation.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first.WaitAsync(ct));
            var writeFailure = await sender.FirstSendEnded.Task.WaitAsync(ct);
            Assert.False(sender.IsConnected);
            var reason = await disconnected.Task.WaitAsync(ct);
            var cause = Assert.IsAssignableFrom<OperationCanceledException>(writeFailure);
            Assert.Equal(RpcClientConnectionState.Stopped, runtime.ConnectionState);
            Assert.Same(reason, await Record.ExceptionAsync(() => following.WaitAsync(ct)));
            if (mode == "active-read-first")
            {
                Assert.Same(cause, Assert.IsAssignableFrom<IOException>(reason).InnerException);
                Assert.True(following.IsFaulted);
            }
            else
            {
                Assert.Same(cause, reason);
                Assert.True(following.IsCanceled);
            }
            ct.ThrowIfCancellationRequested();
            var closed = await Assert.ThrowsAnyAsync<IOException>(() => sender.SendFrameAsync(new byte[] { 4 }, ct).AsTask());
            Assert.Same(cause, closed.InnerException);
            await AssertOldStreamEnded(pair.Peer, payload, ct);
            return;
        }

        await CheckAndReply(pair.Peer, 1, payload, ct);
        await CheckAndReply(pair.Peer, 3, new byte[] { 3 }, ct);
        using var response1 = await first.WaitAsync(ct);
        using var response3 = await following.WaitAsync(ct);
        Assert.Equal(new byte[] { 1 }, response1.ToArray());
        Assert.Equal(new byte[] { 3 }, response3.ToArray());
        Assert.True(sender.IsConnected);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Pre_cancellation_preserves_the_stream_and_abort_joins_both_directions(bool accepted)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = deadline.Token;
        await using var pair = await Pair.Open(accepted, ct);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            pair.Sender.SendFrameAsync(new byte[] { 1 }, new CancellationToken(true)).AsTask());
        await pair.Sender.SendFrameAsync(new byte[] { 2 }, ct);
        using var received = await pair.Peer.ReceiveFrameAsync(ct);
        Assert.Equal(new byte[] { 2 }, received.ToArray());

        var read = pair.Sender.ReceiveFrameAsync().AsTask();
        var write = pair.Sender.SendFrameAsync(new byte[4 * 1024 * 1024]).AsTask();
        await pair.WaitForBytes(ct);
        Assert.False(write.IsCompleted);
        await pair.Sender.DisposeAsync().AsTask().WaitAsync(ct);
        Assert.False(pair.Sender.IsConnected);
        Assert.NotNull(await Record.ExceptionAsync(() => write.WaitAsync(ct)));
        Assert.NotNull(await Record.ExceptionAsync(() => read.WaitAsync(ct)));
        Assert.True(read.IsCompleted && write.IsCompleted);
    }

    private static async Task AssertOldStreamEnded(ITransport peer, byte[] payload, CancellationToken ct)
    {
        // A complete first request may already have escaped. A malformed or following one may not.
        try
        {
            using var frame = await peer.ReceiveFrameAsync(ct);
            using var request = RpcEnvelopeCodec.DecodeRequest(frame);
            Assert.Equal(1, request.MethodId);
            Assert.True(request.Payload.Span.SequenceEqual(payload));
            using var extra = await peer.ReceiveFrameAsync(ct);
            Assert.Fail("The terminated TCP stream delivered a later request.");
        }
        catch (IOException) { }
    }

    private static async Task CheckAndReply(ITransport peer, int method, byte[] expected, CancellationToken ct)
    {
        using var frame = await peer.ReceiveFrameAsync(ct);
        using var request = RpcEnvelopeCodec.DecodeRequest(frame);
        Assert.Equal(method, request.MethodId);
        Assert.True(request.Payload.Span.SequenceEqual(expected));
        using var response = RpcEnvelopeCodec.EncodeResponse(request.RequestId, RpcStatus.Ok, new byte[] { (byte)method });
        await peer.SendFrameAsync(response.Memory, ct);
    }

    private sealed record Pair(ITransport Sender, ITransport Peer, Socket ReceivingSocket) : IAsyncDisposable
    {
        public static async Task<Pair> Open(bool accepted, CancellationToken ct)
        {
            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Server.ReceiveBufferSize = 32 * 1024;
            listener.Start();
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            var accepting = listener.AcceptTcpClientAsync(ct);
            TcpClient raw;
            ITransport sender;
            if (accepted)
            {
                raw = new TcpClient { ReceiveBufferSize = 32 * 1024 };
                await raw.ConnectAsync(IPAddress.Loopback, port, ct);
                sender = new TcpServerTransport(await accepting);
                await sender.ConnectAsync(ct);
            }
            else
            {
                sender = new TcpTransport("127.0.0.1", port);
                await sender.ConnectAsync(ct);
                raw = await accepting;
            }
            var peer = new TcpServerTransport(raw);
            await peer.ConnectAsync(ct);
            return new Pair(sender, peer, raw.Client);
        }

        public async Task WaitForBytes(CancellationToken ct) =>
            Assert.Equal(1, await ReceivingSocket.ReceiveAsync(new byte[1], SocketFlags.Peek, ct));

        public async ValueTask DisposeAsync()
        {
            await Peer.DisposeAsync();
            await Sender.DisposeAsync();
        }
    }

    // Keep both socket operations real. Delay only the second failure report
    // until the runtime has latched its first terminal reason.
    private sealed class ObservedSender(ITransport transport, string mode, Task stopped, CancellationToken deadline) : ITransport
    {
        public TaskCompletionSource<Exception?> FirstSendEnded { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool IsConnected => transport.IsConnected;
        public ValueTask ConnectAsync(CancellationToken ct = default) => transport.ConnectAsync(ct);
        public ValueTask DisposeAsync() => transport.DisposeAsync();
        public async ValueTask<TransportFrame> ReceiveFrameAsync(CancellationToken ct = default)
        {
            try { return await transport.ReceiveFrameAsync(ct); }
            catch when (mode == "active-write-first")
            {
                await stopped.WaitAsync(deadline);
                throw;
            }
        }

        public async ValueTask SendFrameAsync(ReadOnlyMemory<byte> frame, CancellationToken ct = default)
        {
            try
            {
                await transport.SendFrameAsync(frame, ct);
                FirstSendEnded.TrySetResult(null);
            }
            catch (Exception error)
            {
                FirstSendEnded.TrySetResult(error);
                if (mode == "active-read-first") await stopped.WaitAsync(deadline);
                throw;
            }
        }
    }
}
