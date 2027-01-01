using System.Threading.Channels;
using Lakona.Rpc.Client;
using Lakona.Rpc.Core;
using Lakona.Rpc.Serializer.Json;
using Lakona.Rpc.Serializer.MemoryPack;
using Lakona.Rpc.Server;
using Lakona.Rpc.Transport.Loopback;
using MemoryPack;

namespace Lakona.Rpc.Tests;

public sealed class RpcTypedPayloadTests
{
    private static readonly TimeSpan Guard = TimeSpan.FromSeconds(5);

    [Fact]
    public async Task Trailing_bytes_fail_before_service_activation_or_client_completion()
    {
        var serializer = new MemoryPackRpcSerializer();
        var registry = new RpcServiceRegistry();
        var activations = 0;
        var calls = 0;
        var registration = registry.RegisterPerConnection(1, (_, _) => { activations++; return new object(); });
        registration.Register<int, long>(1, (_, value, _) =>
        {
            calls++;
            return new ValueTask<long>(value + (1L << 32));
        });
        LoopbackTransport.CreatePair(out var peer, out var wire);
        await using var server = new RpcSession(wire, serializer, registry, "test", ownsTransport: true);
        await using var client = new RpcClientRuntime(peer, serializer);
        await server.StartAsync();
        await client.StartAsync();
        var invalid = await Assert.ThrowsAsync<RpcException>(() =>
            client.CallAsync(new RpcMethod<long, long>(1, 1), (1L << 32) + 1).AsTask().WaitAsync(Guard));
        Assert.Equal(RpcStatus.BadRequest, invalid.Status);
        Assert.Equal(0, activations);
        Assert.Equal(0, calls);
        await Assert.ThrowsAsync<MemoryPackSerializationException>(() =>
            client.CallAsync(new RpcMethod<int, int>(1, 1), 1).AsTask().WaitAsync(Guard));
        Assert.Equal(1, calls);
        Assert.Equal((1L << 32) + 1, await client.CallAsync(new RpcMethod<int, long>(1, 1), 1).AsTask().WaitAsync(Guard));
        Assert.Equal(1, activations);
        Assert.Equal(2, calls);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Null_notifications_and_results_use_the_serializer_but_root_requests_require_a_value(bool binary)
    {
        IRpcSerializer serializer = binary ? new MemoryPackRpcSerializer() : new JsonRpcSerializer();
        var registry = new RpcServiceRegistry();
        var calls = 0;
        registry.RegisterSingleton(1, new object()).Register<string, string?>(1, (_, _, _) =>
        {
            calls++;
            return new ValueTask<string?>((string?)null);
        });
        LoopbackTransport.CreatePair(out var peer, out var wire);
        await using var server = new RpcSession(wire, serializer, registry, "test", ownsTransport: true);
        await using var client = new RpcClientRuntime(peer, serializer);
        var values = Channel.CreateUnbounded<string?>();
        var errors = new List<Exception>();
        client.NotificationHandlerException += failure => errors.Add(failure.Exception);
        client.RegisterNotificationHandler(new RpcNotificationMethod<string?>(1, 2), value =>
        {
            values.Writer.TryWrite(value);
            return default;
        });
        client.RegisterNotificationHandler(new RpcNotificationMethod<RpcVoid>(1, 3), _ =>
        {
            values.Writer.TryWrite("void");
            return default;
        });
        await server.StartAsync();
        await client.StartAsync();
        await server.SendNotificationAsync<string?>(1, 2, null);
        using var encoded = serializer.SerializeFrame<string?>(null);
        Assert.True(encoded.Length > 0);
        await server.SendRawNotificationAsync(1, 2, encoded.Memory);
        await server.SendNotificationAsync(1, 2, "next");
        await server.SendNotificationAsync<RpcVoid>(1, 3, null!);
        Assert.Null(await values.Reader.ReadAsync().AsTask().WaitAsync(Guard));
        Assert.Null(await values.Reader.ReadAsync().AsTask().WaitAsync(Guard));
        Assert.Equal("next", await values.Reader.ReadAsync().AsTask().WaitAsync(Guard));
        Assert.Equal("void", await values.Reader.ReadAsync().AsTask().WaitAsync(Guard));
        Assert.Empty(errors);
        var bad = await Assert.ThrowsAsync<RpcException>(() =>
            client.CallAsync(new RpcMethod<string?, string?>(1, 1), null).AsTask().WaitAsync(Guard));
        Assert.Equal(RpcStatus.BadRequest, bad.Status);
        var badEncoded = await Assert.ThrowsAsync<RpcException>(() =>
            client.CallRawAsync(1, 1, encoded.Memory).AsTask().WaitAsync(Guard));
        Assert.Equal(RpcStatus.BadRequest, badEncoded.Status);
        Assert.Equal(0, calls);
        Assert.Null(await client.CallAsync(new RpcMethod<string, string?>(1, 1), "ok").AsTask().WaitAsync(Guard));
        Assert.Equal(1, calls);
    }
}
