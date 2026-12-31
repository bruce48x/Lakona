using System.Buffers;
using Lakona.Rpc.Core;
using Lakona.Rpc.Serializer.Json;
using Lakona.Rpc.Server;

namespace Lakona.Rpc.Tests;

public sealed class RpcAdmissionCancellationTests
{
    private static readonly TimeSpan Guard = TimeSpan.FromSeconds(5);

    [Theory]
    [InlineData(false, true, true)]
    [InlineData(false, false, true)]
    [InlineData(true, true, true)]
    [InlineData(true, false, true)]
    [InlineData(true, false, false)]
    public async Task A_late_gate_decision_cannot_enter_the_next_gate_or_business(
        bool typed, bool anotherGate, bool allow)
    {
        var transport = new BlockedWriteTransport(RpcFrameType.KeepAlivePing);
        var registry = new RpcServiceRegistry();
        var slow = new DelayedGate(allow);
        var later = new CountingGate();
        var activations = 0;
        var calls = 0;
        if (typed)
        {
            registry.RegisterPerConnection(1, (_, _) =>
            {
                Interlocked.Increment(ref activations);
                return new object();
            }).Register<int, int>(1, (_, _, _) => new ValueTask<int>(Interlocked.Increment(ref calls)));
        }
        else
        {
            registry.RegisterRaw(1, 1, (_, _, payload, _) =>
            {
                Interlocked.Increment(ref calls);
                return new(RpcRawResult.Ok(payload));
            });
        }

        using var stop = new CancellationTokenSource();
        await using var session = new RpcSession(transport, new JsonRpcSerializer(), registry, "late-gate", true,
            requestGates: anotherGate ? [slow, later] : [slow]);
        var running = session.RunAsync(stop.Token).AsTask();
        transport.Enqueue(Request());
        try
        {
            var token = await slow.Entered.Task.WaitAsync(Guard);
            stop.Cancel();
            Assert.True(token.IsCancellationRequested);
            Assert.False(running.IsCompleted);
        }
        finally { slow.Release.TrySetResult(); }

        await running.WaitAsync(Guard);
        Assert.Equal(0, later.Calls);
        Assert.Equal(0, activations);
        Assert.Equal(0, calls);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Cancellation_during_deserialization_or_activation_prevents_method_entry(
        bool inFactory, bool returnsValue)
    {
        using var stop = new CancellationTokenSource();
        var transport = new BlockedWriteTransport(RpcFrameType.KeepAlivePing);
        var registry = new RpcServiceRegistry();
        var calls = 0;
        var activations = 0;
        var service = registry.RegisterPerConnection(1, (_, _) =>
        {
            activations++;
            if (inFactory) stop.Cancel();
            return new object();
        });
        if (returnsValue)
            service.Register<int, int>(1, (_, _, _) => new ValueTask<int>(++calls));
        else
            service.Register<int>(1, (_, _, _) => { calls++; return default; });

        IRpcSerializer serializer = inFactory ? new JsonRpcSerializer() : new CancelOnDecode(stop);
        await using var session = new RpcSession(transport, serializer, registry, "cancel-entry", true);
        var running = session.RunAsync(stop.Token).AsTask();
        transport.Enqueue(Request());
        await running.WaitAsync(Guard);
        Assert.True(stop.IsCancellationRequested);
        Assert.Equal(inFactory ? 1 : 0, activations);
        Assert.Equal(0, calls);
    }

    private static TransportFrame Request() => RpcEnvelopeCodec.EncodeRequest(new RpcRequestEnvelope
    {
        RequestId = 1, ServiceId = 1, MethodId = 1, Payload = "42"u8.ToArray()
    });

    private sealed class DelayedGate(bool allow) : IRpcSessionRequestGate
    {
        public TaskCompletionSource<CancellationToken> Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async ValueTask<RpcSessionRequestGateResult> EvaluateAsync(
            RpcSessionRequestGateContext context, CancellationToken cancellationToken = default)
        {
            Entered.TrySetResult(cancellationToken);
            await Release.Task;
            return allow ? RpcSessionRequestGateResult.Allow : RpcSessionRequestGateResult.Deny("denied");
        }
    }

    private sealed class CountingGate : IRpcSessionRequestGate
    {
        public int Calls;
        public ValueTask<RpcSessionRequestGateResult> EvaluateAsync(
            RpcSessionRequestGateContext context, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref Calls);
            return new(RpcSessionRequestGateResult.Allow);
        }
    }

    private sealed class CancelOnDecode(CancellationTokenSource stop) : IRpcSerializer
    {
        private readonly IRpcSerializer _inner = new JsonRpcSerializer();
        public void Serialize<T>(IBufferWriter<byte> destination, T value) => _inner.Serialize(destination, value);
        public T Deserialize<T>(ReadOnlyMemory<byte> data) => Deserialize<T>(data.Span);
        public T Deserialize<T>(ReadOnlySpan<byte> data)
        {
            var value = _inner.Deserialize<T>(data);
            stop.Cancel();
            return value;
        }
    }
}
