using Lakona.Rpc.Core;
using Lakona.Rpc.Serializer.Json;
using Lakona.Rpc.Server;
using Lakona.Rpc.Transport.Loopback;

namespace Lakona.Rpc.Tests;

public sealed class RpcNotificationLifetimeTests
{
    private static readonly TimeSpan Guard = TimeSpan.FromSeconds(5);

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Session_joins_retained_channel_writes_before_cleanup(bool peerLeaves, bool raw)
    {
        var peer = new BlockedWriteTransport(RpcFrameType.Push);
        await using var session = TestRpcSession.Create(peer, new JsonRpcSerializer(), ownsTransport: true);
        var scope = session.GetOrAddScopedService(1, _ => new Scope());
        var channel = new RpcNotificationChannel(session);
        var disconnected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        session.Disconnected += _ => disconnected.TrySetResult();
        using var stop = new CancellationTokenSource();
        using var publisher = new CancellationTokenSource();
        var running = session.RunAsync(stop.Token).AsTask();
        var sending = raw
            ? channel.SendRawAsync<int>(1, 2, "123"u8.ToArray(), null, publisher.Token).AsTask()
            : channel.SendAsync(1, 2, 123).AsTask();
        try
        {
            await peer.WriteStarted.Task.WaitAsync(Guard);
            var queued = channel.SendRawAsync(1, 3, new byte[] { 1 }).AsTask();
            if (peerLeaves) peer.Enqueue(TransportFrame.Empty);
            else stop.Cancel();
            await peer.WriteCanceled.Task.WaitAsync(Guard);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => queued.WaitAsync(Guard));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => channel.SendAsync(1, 2, 456).AsTask());
            Assert.False(publisher.IsCancellationRequested);
            Assert.False(sending.IsCompleted);
            Assert.False(scope.Disposed);
            Assert.False(disconnected.Task.IsCompleted);
            Assert.False(running.IsCompleted);
            Assert.Equal(0, peer.Disposals);
        }
        finally { peer.ReleaseWrite.TrySetResult(); }

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => sending.WaitAsync(Guard));
        Assert.True(await peer.WriteReturned.Task.WaitAsync(Guard));
        await running.WaitAsync(Guard);
        Assert.True(scope.Disposed);
        Assert.True(disconnected.Task.IsCompleted);
        await session.DisposeAsync();
        Assert.Equal(1, peer.Disposals);
    }

    [Fact]
    public async Task Caller_cancellation_only_removes_its_own_notification_under_real_backpressure()
    {
        LoopbackTransport.CreatePair(out var client, out var transport, queueCapacity: 1);
        await using var remote = client;
        await remote.ConnectAsync();
        await using var session = TestRpcSession.Create(transport, new JsonRpcSerializer(), ownsTransport: true);
        await session.StartAsync();
        var channel = new RpcNotificationChannel(session);
        await channel.SendAsync(1, 2, 42);
        using var caller = new CancellationTokenSource();
        var cancelled = channel.SendAsync(1, 2, 43, cancellationToken: caller.Token).AsTask();
        Assert.False(cancelled.IsCompleted);
        caller.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelled.WaitAsync(Guard));
        using var first = await remote.ReceiveFrameAsync().AsTask().WaitAsync(Guard);
        Assert.Equal(RpcFrameType.Push, RpcEnvelopeCodec.PeekFrameType(first.Span));
        await channel.SendAsync(1, 2, 44).AsTask().WaitAsync(Guard);
        var blocked = channel.SendRawAsync(1, 2, new byte[] { 1 }).AsTask();
        Assert.False(blocked.IsCompleted);
        await session.StopAsync().AsTask().WaitAsync(Guard);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => blocked.WaitAsync(Guard));
        Assert.True(transport.IsConnected);
    }

    [Fact]
    public async Task Abort_interrupts_the_transport_while_the_session_still_owns_the_write()
    {
        var peer = new BlockedWriteTransport(RpcFrameType.Push);
        await using var session = TestRpcSession.Create(peer, new JsonRpcSerializer(), ownsTransport: true);
        await session.StartAsync();
        var sending = session.SendNotificationAsync(1, 2, 123).AsTask();
        var completion = session.WaitForCompletionAsync().AsTask();
        try
        {
            await peer.WriteStarted.Task.WaitAsync(Guard);
            await session.AbortTransportAsync().AsTask().WaitAsync(Guard);
            await peer.WriteCanceled.Task.WaitAsync(Guard);
            Assert.Equal(1, peer.Disposals);
            Assert.False(completion.IsCompleted);
            Assert.False(sending.IsCompleted);
        }
        finally { peer.ReleaseWrite.TrySetResult(); }
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => sending.WaitAsync(Guard));
        Assert.True(await peer.WriteReturned.Task.WaitAsync(Guard));
        await completion.WaitAsync(Guard);
        await session.DisposeAsync();
        Assert.Equal(1, peer.Disposals);
    }

    [Fact]
    public async Task Reconnecting_after_peer_close_uses_new_request_and_notification_state()
    {
        var peer = new BlockedWriteTransport(RpcFrameType.KeepAlivePing);
        var registry = new RpcServiceRegistry();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        registry.Register(1, 1, (_, request, _) =>
        {
            entered.TrySetResult();
            return new(RpcServerResponse.Encode(request.RequestId, RpcStatus.Ok, ReadOnlyMemory<byte>.Empty));
        });
        await using var session = TestRpcSession.Create(peer, new JsonRpcSerializer(), true, registry);
        await session.StartAsync();
        var retired = new RpcNotificationChannel(session);
        peer.Enqueue(TransportFrame.Empty);
        await session.WaitForCompletionAsync().AsTask().WaitAsync(Guard);
        await session.StartAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => retired.SendAsync(1, 2, 1).AsTask());
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => retired.SendRawAsync(1, 2, new byte[] { 1 }).AsTask());
        await new RpcNotificationChannel(session).SendAsync(1, 2, 2);
        peer.Enqueue(Request());
        await entered.Task.WaitAsync(Guard);
    }

    [Fact]
    public async Task Synchronous_publisher_inside_a_request_is_released_by_session_cancellation()
    {
        var peer = new BlockedWriteTransport(RpcFrameType.Push);
        var registry = new RpcServiceRegistry();
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        registry.Register(1, 1, (session, request, _) =>
        {
            try { PublishSynchronously(new RpcNotificationChannel(session)); }
            catch (OperationCanceledException) { cancelled.TrySetResult(); throw; }
            return new(RpcServerResponse.Encode(request.RequestId, RpcStatus.Ok, ReadOnlyMemory<byte>.Empty));
        });
        await using var session = TestRpcSession.Create(peer, new JsonRpcSerializer(), true, registry);
        using var stop = new CancellationTokenSource();
        var running = session.RunAsync(stop.Token).AsTask();
        peer.Enqueue(Request());
        try
        {
            await peer.WriteStarted.Task.WaitAsync(Guard);
            stop.Cancel();
            await peer.WriteCanceled.Task.WaitAsync(Guard);
            Assert.False(running.IsCompleted);
        }
        finally { peer.ReleaseWrite.TrySetResult(); }
        await cancelled.Task.WaitAsync(Guard);
        await running.WaitAsync(Guard);
        Assert.Equal(0, peer.Disposals);
    }

    private static void PublishSynchronously(RpcNotificationChannel channel) =>
        channel.SendAsync(1, 2, 42).AsTask().GetAwaiter().GetResult();

    private static TransportFrame Request() => RpcEnvelopeCodec.EncodeRequest(new RpcRequestEnvelope
    {
        RequestId = 1, ServiceId = 1, MethodId = 1
    });

    private sealed class Scope : IDisposable
    {
        public bool Disposed { get; private set; }
        public void Dispose() => Disposed = true;
    }
}
