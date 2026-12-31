using System.Buffers;
using Lakona.Rpc.Client;
using Lakona.Rpc.Core;
using Lakona.Rpc.Serializer.Json;
using Lakona.Rpc.Server;
using Lakona.Rpc.Transport.Tcp;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Lakona.Rpc.Tests;

public sealed class RpcLoggingIsolationTests
{
    [Theory]
    [InlineData("create")]
    [InlineData("enabled")]
    [InlineData("RPC request sent")]
    [InlineData("RPC request completed")]
    [InlineData("status=NotFound")]
    [InlineData("RPC notification received")]
    [InlineData("create payload", true)]
    [InlineData("RPC request completed", true)]
    public Task Client_logging_faults_preserve_delivery_and_results(string fault, bool payload = false) =>
        ExerciseAsync(false, fault, payload);

    [Theory]
    [InlineData("create host")]
    [InlineData("RPC server listening")]
    [InlineData("Server stopped.")]
    [InlineData("create")]
    [InlineData("enabled")]
    [InlineData("RPC request received")]
    [InlineData("RPC request completed")]
    [InlineData("status=NotFound")]
    [InlineData("RPC notification sent")]
    [InlineData("create payload", true)]
    [InlineData("RPC request completed", true)]
    public Task Server_logging_faults_preserve_the_connection_after_reply(string fault, bool payload = false) =>
        ExerciseAsync(true, fault, payload);

    private static async Task ExerciseAsync(bool server, string fault, bool payload)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var ct = deadline.Token;
        var category = fault switch
        {
            "create host" or "RPC server listening" or "Server stopped." => typeof(RpcServerHost).FullName!,
            _ => server ? "Lakona.Rpc.Server.Request" : "Lakona.Rpc.Client.Request"
        };
        using var factory = new FaultFactory(category + (payload ? ".Payload" : ""), fault);
        var logging = new RpcPayloadLoggingOptions { IncludePayload = payload };
        var listener = new TcpConnectionAcceptor(0);
        var address = new Uri(listener.ListenAddress);
        var serializer = new JsonRpcSerializer();
        var builder = RpcServerHostBuilder.Create().UseSerializer(serializer)
            .UseAcceptor(_ => new ValueTask<IRpcConnectionAcceptor>(listener));
        if (server) builder.UseLoggerFactory(factory);
        builder.PayloadLogging = logging;
        var calls = 0;
        builder.ServiceRegistry.RegisterSingleton(77, new object()).Register<int, int>(1, (_, input, _) =>
        {
            Interlocked.Increment(ref calls);
            return new(input + 1);
        });
        var notifications = 0;
        builder.ServiceRegistry.RegisterRaw(77, 2, async (_, channel, body, token) =>
        {
            Interlocked.Increment(ref notifications);
            await channel.SendAsync(77, 3, 42, cancellationToken: token);
            return RpcRawResult.Ok(body);
        });
        var run = builder.RunAsync(ct).AsTask();
        try
        {
            await using var client = new RpcClientRuntime(new RpcClientOptions(new TcpTransport(address.Host, address.Port), serializer)
            {
                LoggerFactory = server ? null : factory,
                PayloadLogging = logging
            });
            var notified = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
            client.RegisterNotificationHandler(new RpcNotificationMethod<int>(77, 3), value => { notified.SetResult(value); });
            await client.StartAsync(ct);
            var method = new RpcMethod<int, int>(77, 1);
            Assert.Equal(12, await client.CallAsync(method, 11, ct));
            Assert.Equal(1, Volatile.Read(ref calls));
            var missing = await Assert.ThrowsAsync<RpcException>(() =>
                client.CallAsync(new RpcMethod<int, int>(77, 99), 11, ct).AsTask());
            Assert.Equal(RpcStatus.NotFound, missing.Status);
            using var raw = await client.CallRawAsync(77, 2, writer => writer.Write(new byte[] { 7 }), null, ct);
            Assert.Equal(new byte[] { 7 }, raw.Memory.ToArray());
            Assert.Equal(42, await notified.Task.WaitAsync(ct));
            Assert.Equal(1, Volatile.Read(ref notifications));
            Assert.Equal(23, await client.CallAsync(method, 22, ct));
            Assert.Equal(2, Volatile.Read(ref calls));
        }
        finally
        {
            await deadline.CancelAsync();
            await run;
        }
        Assert.True(factory.Triggered, $"The requested log point was never reached: {fault}");
    }

    private sealed class FaultFactory(string target, string fault) : ILoggerFactory, ILogger
    {
        private int _triggered;
        public bool Triggered => Volatile.Read(ref _triggered) == 1;
        public void AddProvider(ILoggerProvider provider) { }
        public void Dispose() { }
        public ILogger CreateLogger(string categoryName)
        {
            if (categoryName != target) return NullLogger.Instance;
            if (fault is "create" or "create payload" or "create host") FailOnce();
            return this;
        }

        public bool IsEnabled(LogLevel level)
        {
            if (fault == "enabled") FailOnce();
            return true;
        }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public void Log<TState>(LogLevel level, EventId id, TState state, Exception? error, Func<TState, Exception?, string> formatter)
        {
            if (formatter(state, error).Contains(fault, StringComparison.Ordinal)) FailOnce();
        }

        private void FailOnce()
        {
            if (Interlocked.Exchange(ref _triggered, 1) == 0) throw new IOException("diagnostic sink unavailable");
        }
    }
}
