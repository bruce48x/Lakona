using System.Buffers;
using System.Collections;
using System.Collections.Concurrent;
using System.Text.Json;
using Lakona.Rpc.Client;
using Lakona.Rpc.Core;
using Lakona.Rpc.Serializer.Json;
using Lakona.Rpc.Server;
using Lakona.Rpc.Transport.Tcp;
using Microsoft.Extensions.Logging;

namespace Lakona.Rpc.Tests;

public sealed partial class RpcRequestLoggingTests
{
    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Diagnostics_do_not_consume_requests_responses_or_notifications(bool include, bool trace)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var ct = deadline.Token;
        var logs = new CategoryRecordingLoggerProvider();
        using var factory = LoggerFactory.Create(logging =>
            logging.AddProvider(logs).SetMinimumLevel(trace ? LogLevel.Trace : LogLevel.Information));
        var options = new RpcPayloadLoggingOptions { IncludePayload = include };
        var codec = new CountingCodec();
        var request = codec.BatchOf(1, 2, 3);
        var reply = codec.BatchOf(11, 22, 33);
        var notice = codec.BatchOf(111, 222);
        var listener = new TcpConnectionAcceptor(0);
        var address = new Uri(listener.ListenAddress);
        var builder = RpcServerHostBuilder.Create().UseSerializer(codec)
            .UseAcceptor(_ => new ValueTask<IRpcConnectionAcceptor>(listener)).UseLoggerFactory(factory);
        builder.PayloadLogging = options;
        int[] received = [];
        builder.ServiceRegistry.RegisterSingleton(77, new object()).Register<Batch, Batch>(1, (_, argument, _) =>
        {
            received = argument.Values.ToArray();
            return new(reply);
        });
        builder.ServiceRegistry.RegisterRaw(77, 2, async (_, channel, payload, token) =>
        {
            await channel.SendAsync(77, 3, notice, cancellationToken: token);
            await channel.SendRawAsync<Batch>(77, 4, JsonSerializer.SerializeToUtf8Bytes(new Batch([9])), null, token);
            return RpcRawResult.Ok(payload);
        });
        var run = builder.RunAsync(ct).AsTask();
        try
        {
            await using var client = new RpcClientRuntime(new RpcClientOptions(new TcpTransport(address.Host, address.Port), codec)
            {
                LoggerFactory = factory, PayloadLogging = options
            });
            var typed = new TaskCompletionSource<int[]>(TaskCreationOptions.RunContinuationsAsynchronously);
            var encoded = new TaskCompletionSource<int[]>(TaskCreationOptions.RunContinuationsAsynchronously);
            client.RegisterNotificationHandler(new RpcNotificationMethod<Batch>(77, 3), batch => { typed.SetResult(batch.Values.ToArray()); });
            client.RegisterNotificationHandler(new RpcNotificationMethod<Batch>(77, 4), batch => { encoded.SetResult(batch.Values.ToArray()); });
            await client.StartAsync(ct);
            var result = await client.CallAsync(new RpcMethod<Batch, Batch>(77, 1), request, ct);
            Assert.Equal(new[] { 1, 2, 3 }, received);
            Assert.Equal(new[] { 11, 22, 33 }, result.Values.ToArray());
            using var raw = await client.CallRawAsync(77, 2, writer => writer.Write(new byte[] { 1 }), null, ct);
            Assert.Equal(new[] { 111, 222 }, await typed.Task.WaitAsync(ct));
            Assert.Equal(new[] { 9 }, await encoded.Task.WaitAsync(ct));
        }
        finally
        {
            await deadline.CancelAsync();
            await run;
        }

        Assert.Equal(3, codec.Encodes);
        Assert.Equal(4, codec.Decodes);
        Assert.Equal(7, codec.Sequences.Count);
        Assert.All(codec.Sequences, sequence => Assert.Equal(1, sequence.Reads));
        var snapshots = logs.Entries.Where(e => e.Payload is not null).ToArray();
        Assert.Equal(include && trace ? 7 : 0, snapshots.Length);
        Assert.All(snapshots, e => Assert.Contains("[sequence omitted]", Assert.IsType<string>(e.Payload)));
    }

    private sealed record Batch(IEnumerable<int> Values);

    private sealed class SingleUse(int[] values) : IEnumerable<int>
    {
        internal int Reads;
        public IEnumerator<int> GetEnumerator() =>
            ((IEnumerable<int>)(Interlocked.Increment(ref Reads) == 1 ? values : Array.Empty<int>())).GetEnumerator();
        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }

    private sealed class CountingCodec : IRpcSerializer
    {
        private readonly JsonRpcSerializer _inner = new();
        public readonly ConcurrentQueue<SingleUse> Sequences = new();
        public int Encodes;
        public int Decodes;
        public Batch BatchOf(params int[] items)
        {
            var sequence = new SingleUse(items);
            Sequences.Enqueue(sequence);
            return new(sequence);
        }

        public void Serialize<T>(IBufferWriter<byte> destination, T value)
        {
            Interlocked.Increment(ref Encodes);
            _inner.Serialize(destination, value);
        }

        public T Deserialize<T>(ReadOnlySpan<byte> payload)
        {
            Interlocked.Increment(ref Decodes);
            var value = _inner.Deserialize<T>(payload);
            return value is Batch batch ? (T)(object)BatchOf(batch.Values.ToArray()) : value;
        }

        public T Deserialize<T>(ReadOnlyMemory<byte> payload) => Deserialize<T>(payload.Span);
    }
}
