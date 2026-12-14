using System.Buffers;
using Microsoft.Extensions.Logging;
using Lakona.Rpc.Client;
using Lakona.Rpc.Core;
using Lakona.Rpc.Server;
using Lakona.Rpc.Serializer.Json;
using Lakona.Rpc.Transport.Loopback;
using Lakona.Rpc.Transport.Tcp;
using System.Text.Json;

namespace Lakona.Rpc.Tests;

public sealed class RpcRequestLoggingTests
{
    private static readonly RpcMethod<string, string> EchoMethod = new(1, 1);
    private static readonly RpcNotificationMethod<string> NotifyMethod = new(2, 2);

    private sealed record RespStatus(int StatusCode);
    private sealed record StageStartReply(RespStatus RespStatus);

    private sealed record Login(string Name, string Password, Dictionary<string, string> Metadata);

    [Theory]
    [InlineData(false, false, true)]
    [InlineData(true, false, true)]
    [InlineData(false, true, true)]
    [InlineData(true, true, false)]
    public async Task Payloads_require_endpoint_opt_in_and_trace(bool clientEnabled, bool serverEnabled, bool trace)
    {
        var logs = new CategoryRecordingLoggerProvider();
        var level = trace ? LogLevel.Trace : LogLevel.Information;
        using var factory = LoggerFactory.Create(b => b.AddProvider(logs)
            .AddFilter("Lakona.Rpc.Client.Request", level)
            .AddFilter("Lakona.Rpc.Server.Request", level));
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var ct = deadline.Token;
        var listener = new TcpConnectionAcceptor(0);
        var address = new Uri(listener.ListenAddress);
        var serializer = new JsonRpcSerializer();
        var options = new RpcPayloadLoggingOptions { IncludePayload = true, RedactedMembers = ["Email"] };
        var builder = RpcServerHostBuilder.Create().UseSerializer(serializer)
            .UseAcceptor(_ => new ValueTask<IRpcConnectionAcceptor>(listener)).UseLoggerFactory(factory);
        if (serverEnabled) builder.PayloadLogging = options;
        var login = new Login("alice", "credential-value", new() { ["eMAil"] = "private-address" });
        builder.ServiceRegistry.RegisterSingleton(77, new object()).Register<Login, Login>(1, (_, request, _) => new(request));
        builder.ServiceRegistry.RegisterRaw(77, 2, async (_, notifications, payload, token) =>
        {
            await notifications.SendAsync(77, 3, login, cancellationToken: token);
            return RpcRawResult.Ok(payload);
        });

        var run = builder.RunAsync(ct).AsTask();
        try
        {
            var clientOptions = new RpcClientOptions(new TcpTransport(address.Host, address.Port), serializer) { LoggerFactory = factory };
            if (clientEnabled) clientOptions.PayloadLogging = options;
            await using var client = new RpcClientRuntime(clientOptions);
            var notified = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            client.RegisterNotificationHandler(new RpcNotificationMethod<Login>(77, 3), _ => { notified.TrySetResult(); });
            await client.StartAsync(ct);
            var reply = await client.CallAsync(new RpcMethod<Login, Login>(77, 1), login, ct);
            Assert.Equal(login.Password, reply.Password);
            using var raw = await client.CallRawAsync(77, 2, writer => writer.Write(new byte[] { 1 }), null, ct);
            await notified.Task.WaitAsync(ct);
        }
        finally
        {
            deadline.Cancel();
            await run;
        }

        AssertEndpoint("Lakona.Rpc.Client.Request", clientEnabled);
        AssertEndpoint("Lakona.Rpc.Server.Request", serverEnabled);
        void AssertEndpoint(string category, bool enabled)
        {
            if (trace) Assert.Contains(logs.Entries, entry => entry.Category == category);
            var events = logs.Entries.Where(entry => entry.Category == category + ".Payload").ToArray();
            Assert.Equal(enabled && trace ? 3 : 0, events.Length); // request, response, notification
            Assert.All(events, entry =>
            {
                var snapshot = Assert.IsType<string>(entry.Payload);
                Assert.Contains("alice", snapshot);
                Assert.Contains("[redacted]", snapshot);
                Assert.DoesNotContain("credential-value", snapshot);
                Assert.DoesNotContain("private-address", snapshot);
            });
        }
    }

    [Theory]
    [InlineData("reply", true)]
    [InlineData("reply", false)]
    [InlineData("unregistered", true)]
    [InlineData("decline", true)]
    [InlineData("wrong type", true)]
    [InlineData("mapper failure", true)]
    public async Task StageStart_exception_policy_controls_typed_tcp_reply(string policy, bool failAfterAwait)
    {
        var original = new InvalidOperationException("Entry cost check failed.");
        var logs = new CategoryRecordingLoggerProvider();
        using var loggerFactory = LoggerFactory.Create(logging => logging.AddProvider(logs));
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var listener = new TcpConnectionAcceptor(0);
        var address = new Uri(listener.ListenAddress);
        var serializer = new JsonRpcSerializer();
        var builder = RpcServerHostBuilder.Create()
            .UseSerializer(serializer)
            .UseAcceptor(_ => new ValueTask<IRpcConnectionAcceptor>(listener))
            .UseLoggerFactory(loggerFactory);
        builder.ServiceRegistry.RegisterSingleton(7, new object(), "StageService")
            .Register<int, StageStartReply>(2, (_, _, _) => failAfterAwait ? FailAsync() : throw original, "StageStart");
        RpcServiceExceptionContext? failure = null;
        if (policy != "unregistered")
        {
            builder.UseServiceExceptionHandler(context =>
            {
                failure = context;
                return policy switch
                {
                    "reply" => new StageStartReply(new RespStatus(1000)),
                    "decline" => null,
                    "wrong type" => new RespStatus(1000),
                    _ => throw new InvalidOperationException("Mapper failed.")
                };
            });
        }

        var run = builder.RunAsync(deadline.Token).AsTask();
        try
        {
            await using var client = new RpcClientRuntime(new TcpTransport(address.Host, address.Port), serializer);
            await client.StartAsync(deadline.Token);
            var call = client.CallAsync(new RpcMethod<int, StageStartReply>(7, 2), 1, deadline.Token);
            uint requestId;
            if (policy == "reply")
            {
                StageStartReply reply = await call;
                Assert.Equal(1000, reply.RespStatus.StatusCode);
                requestId = Assert.IsType<RpcServiceExceptionContext>(failure).RequestId;
            }
            else
            {
                var error = await Assert.ThrowsAsync<RpcException>(() => call.AsTask());
                Assert.Equal(RpcStatus.InternalError, error.Status);
                requestId = error.RequestId;
            }
            if (policy != "unregistered")
            {
                Assert.NotNull(failure);
                Assert.Same(original, failure.Exception);
                Assert.Equal("StageService", failure.ServiceName);
                Assert.Equal("StageStart", failure.MethodName);
                Assert.Equal(typeof(StageStartReply), failure.ResponseType);
                Assert.Equal(requestId, failure.RequestId);
            }
            Assert.True(logs.Contains(entry => entry.Level == LogLevel.Error &&
                ReferenceEquals(entry.Exception, original) &&
                entry.Message.Contains($"StageService.StageStart requestId={requestId}", StringComparison.Ordinal)));
        }
        finally
        {
            deadline.Cancel();
            await run;
        }

        async ValueTask<StageStartReply> FailAsync()
        {
            await Task.Yield();
            throw original;
        }
    }

    [Fact]
    public async Task Server_successful_request_writes_trace_request_logs()
    {
        LoopbackTransport.CreatePair(out var clientTransport, out var serverTransport);
        var serializer = new JsonRpcSerializer();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var completionLogged = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var loggerProvider = new CategoryRecordingLoggerProvider(entry =>
        {
            if (entry.Message.Contains("RPC request completed", StringComparison.Ordinal))
                completionLogged.TrySetResult();
        });
        using var loggerFactory = LoggerFactory.Create(logging =>
        {
            logging.SetMinimumLevel(LogLevel.Trace);
            logging.AddProvider(loggerProvider);
        });
        var requestLogger = loggerFactory.CreateLogger("Lakona.Rpc.Server.Request");
        var registry = new RpcServiceRegistry();
        await using var server = new RpcSession(
            serverTransport,
            serializer,
            registry: registry,
            connectionId: "request-log-test",
            ownsTransport: true,
            requestLogger: requestLogger);
        registry.Register(1, 1, (_, req, ct) =>
        {
            var arg = serializer.Deserialize<string>(req.Payload.Memory);
            using var payload = serializer.SerializeFrame($"echo:{arg}");
            return new ValueTask<RpcServerResponse>(
                RpcServerResponse.Encode(
                    req.RequestId, RpcStatus.Ok, payload.ToArray()));
        });

        await server.StartAsync();
        await using var client = new RpcClientRuntime(clientTransport, serializer);
        await client.StartAsync(deadline.Token);

        var response = await client.CallAsync(EchoMethod, "ping", deadline.Token);

        Assert.Equal("echo:ping", response);
        // The client can receive the response before the server logs completion.
        await completionLogged.Task.WaitAsync(deadline.Token);
        Assert.Contains(loggerProvider.Entries, entry =>
            entry.Category == "Lakona.Rpc.Server.Request" &&
            entry.Level == LogLevel.Trace &&
            entry.Message.Contains("RPC request received", StringComparison.Ordinal) &&
            entry.Message.Contains("requestId=1", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(loggerProvider.Entries, entry =>
            entry.Category == "Lakona.Rpc.Server.Request" &&
            entry.Level == LogLevel.Trace &&
            entry.Message.Contains("RPC request completed", StringComparison.Ordinal) &&
            entry.Message.Contains("status=Ok", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task Server_not_found_writes_warning_request_log()
    {
        LoopbackTransport.CreatePair(out var clientTransport, out var serverTransport);
        var serializer = new JsonRpcSerializer();
        var loggerProvider = new CategoryRecordingLoggerProvider();
        using var loggerFactory = LoggerFactory.Create(logging =>
        {
            logging.SetMinimumLevel(LogLevel.Debug);
            logging.AddProvider(loggerProvider);
        });
        var server = new RpcSession(
            serverTransport,
            serializer,
            registry: new RpcServiceRegistry(),
            connectionId: Guid.NewGuid().ToString("N"),
            ownsTransport: false,
            requestLogger: loggerFactory.CreateLogger("Lakona.Rpc.Server.Request"));

        await server.StartAsync();
        await clientTransport.ConnectAsync();
        await clientTransport.SendFrameAsync(RpcEnvelopeCodec.EncodeRequest(new RpcRequestEnvelope
        {
            RequestId = 7,
            ServiceId = 99,
            MethodId = 99,
            Payload = ReadOnlyMemory<byte>.Empty
        }));

        using var response = await ReceiveResponseAsync(clientTransport);

        Assert.Equal(RpcStatus.NotFound, response.Status);
        await WaitForLogEntryAsync(loggerProvider, entry =>
            entry.Category == "Lakona.Rpc.Server.Request" &&
            entry.Level == LogLevel.Warning &&
            entry.Message.Contains("RPC request completed", StringComparison.Ordinal) &&
            entry.Message.Contains("status=NotFound", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(loggerProvider.Entries, entry =>
            entry.Category == "Lakona.Rpc.Server.Request" &&
            entry.Level == LogLevel.Warning &&
            entry.Message.Contains("RPC request completed", StringComparison.Ordinal) &&
            entry.Message.Contains("status=NotFound", StringComparison.OrdinalIgnoreCase));

        await server.StopAsync();
        await clientTransport.DisposeAsync();
    }

    [Fact]
    public async Task Typed_deserialization_failure_logs_only_controlled_metadata()
    {
        LoopbackTransport.CreatePair(out var clientTransport, out var serverTransport);
        var loggerProvider = new CategoryRecordingLoggerProvider();
        using var loggerFactory = LoggerFactory.Create(logging => logging.AddProvider(loggerProvider));
        var registry = new RpcServiceRegistry();
        var invoked = false;
        registry.RegisterSingleton(41, new object()).Register<PayloadProbeRequest>(
            7,
            (_, _, _) =>
            {
                invoked = true;
                return default;
            });
        await using var server = new RpcSession(
            serverTransport,
            new SensitiveDeserializeSerializer(),
            registry,
            "sensitive-payload-log",
            ownsTransport: false,
            requestLogger: loggerFactory.CreateLogger("Lakona.Rpc.Server.Request"));
        await server.StartAsync();
        await clientTransport.ConnectAsync();
        using var request = RpcEnvelopeCodec.EncodeRequest(new RpcRequestEnvelope
        {
            RequestId = 42,
            ServiceId = 41,
            MethodId = 7,
            Payload = new byte[] { 1, 2, 3 }
        });
        await clientTransport.SendFrameAsync(request.Memory);
        using var response = await ReceiveResponseAsync(clientTransport);

        Assert.Equal(RpcStatus.BadRequest, response.Status);
        Assert.False(invoked);
        Assert.Contains(loggerProvider.Entries, entry =>
            entry.Message.Contains("InvalidOperationException", StringComparison.Ordinal)
            && entry.Message.Contains("payloadBytes=3", StringComparison.Ordinal));
        Assert.DoesNotContain(loggerProvider.Entries, entry =>
            entry.Message.Contains("SENSITIVE_SENTINEL", StringComparison.Ordinal)
            || entry.Exception?.ToString().Contains("SENSITIVE_SENTINEL", StringComparison.Ordinal) == true);

        await clientTransport.DisposeAsync();
    }

    private static async Task WaitForLogEntryAsync(
        CategoryRecordingLoggerProvider loggerProvider,
        Func<CategoryRecordingLoggerProvider.LogEntry, bool> predicate)
    {
        var timeout = TimeSpan.FromSeconds(5);
        var startedAt = TimeProvider.System.GetTimestamp();
        while (!loggerProvider.Contains(predicate))
        {
            if (TimeProvider.System.GetElapsedTime(startedAt) >= timeout)
            {
                return;
            }

            await Task.Delay(10);
        }
    }

    [Fact]
    public async Task Server_notification_send_writes_trace_push_log()
    {
        LoopbackTransport.CreatePair(out var clientTransport, out var serverTransport);
        var registry = new RpcServiceRegistry();
        registry.RegisterNotificationName(2, 2, "ChatCallback.OnMessage");
        var serverSerializer = new DestinationTrackingRpcSerializer();
        var clientSerializer = new JsonRpcSerializer();
        var loggerProvider = new CategoryRecordingLoggerProvider();
        using var loggerFactory = LoggerFactory.Create(logging =>
        {
            logging.SetMinimumLevel(LogLevel.Trace);
            logging.AddProvider(loggerProvider);
        });
        var server = new RpcSession(
            serverTransport,
            serverSerializer,
            registry: registry,
            connectionId: Guid.NewGuid().ToString("N"),
            ownsTransport: false,
            requestLogger: loggerFactory.CreateLogger("Lakona.Rpc.Server.Request"));
        var client = new RpcClientRuntime(
            clientTransport,
            clientSerializer,
            loggerFactory: loggerFactory);
        client.RegisterNotificationHandler(new RpcNotificationMethod<string>(2, 2, "ChatCallback.OnMessage"), _ => default);

        await server.StartAsync();
        await client.StartAsync();
        await server.SendNotificationAsync(2, 2, "push");

        await Task.Delay(100);

        Assert.Contains(loggerProvider.Entries, entry =>
            entry.Category == "Lakona.Rpc.Server.Request" &&
            entry.Level == LogLevel.Trace &&
            entry.Message.Contains("RPC notification sent ChatCallback.OnMessage", StringComparison.Ordinal) &&
            entry.Message.Contains("serviceId=2 methodId=2", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(loggerProvider.Entries, entry =>
            entry.Category == "Lakona.Rpc.Client.Request" &&
            entry.Level == LogLevel.Trace &&
            entry.Message.Contains("RPC notification received ChatCallback.OnMessage", StringComparison.Ordinal));
        Assert.Equal(1, serverSerializer.EnvelopeWriteCount);

        await client.DisposeAsync();
        await server.StopAsync();
        await clientTransport.DisposeAsync();
    }

    [Fact]
    public async Task Client_notification_backlog_warns_without_dropping_or_disconnecting()
    {
        const int notificationCount = 257;
        using var watchdog = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var ct = watchdog.Token;
        var backlogLogged = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allReceived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        LoopbackTransport.CreatePair(out var clientTransport, out var serverTransport);
        await using var ownedClientTransport = clientTransport;
        await using var ownedServerTransport = serverTransport;
        var serializer = new JsonRpcSerializer();
        var loggerProvider = new CategoryRecordingLoggerProvider(entry =>
        {
            if (entry.Category == "Lakona.Rpc.Client.Request" && entry.Level == LogLevel.Warning
                && entry.Message.Contains("receive queue remains unbounded", StringComparison.Ordinal))
                backlogLogged.TrySetResult();
        });
        using var loggerFactory = LoggerFactory.Create(logging =>
        {
            logging.SetMinimumLevel(LogLevel.Warning);
            logging.AddProvider(loggerProvider);
        });
        await using var server = TestRpcSession.Create(serverTransport, serializer, ownsTransport: false);
        await using var client = new RpcClientRuntime(clientTransport, serializer, loggerFactory: loggerFactory);
        // Own dispatch explicitly instead of blocking a worker in xUnit's ambient
        // context. Pausing entry must not pause network reception or drop frames.
        var context = new ControlledNotificationContext();
        client.SetDispatchSynchronizationContext(context);
        int received = 0, disconnected = 0;
        var handled = new List<string>();
        client.Disconnected += _ => Interlocked.Increment(ref disconnected);
        client.SetNotificationReceiveMiddleware((_, enqueue, _) =>
        {
            enqueue();
            if (Interlocked.Increment(ref received) == notificationCount) allReceived.TrySetResult();
            return default;
        });
        client.RegisterNotificationHandler<string>(NotifyMethod, value =>
        {
            Assert.Same(context, SynchronizationContext.Current);
            handled.Add(value);
            return default;
        });

        await server.StartAsync();
        await client.StartAsync();
        for (var index = 0; index < notificationCount; index++)
            await server.SendNotificationAsync(2, 2, index.ToString());

        await allReceived.Task.WaitAsync(ct);
        await backlogLogged.Task.WaitAsync(ct);
        Assert.Empty(handled);
        Assert.True(loggerProvider.Contains(entry => entry.Category == "Lakona.Rpc.Client.Request"
            && entry.Message.Contains("no notification was dropped", StringComparison.Ordinal)));
        Assert.Equal(0, Volatile.Read(ref disconnected));

        for (var index = 0; index < notificationCount; index++)
            await context.RunNextAsync(ct);
        Assert.Equal(Enumerable.Range(0, notificationCount).Select(i => i.ToString()), handled);
        // Check that delivery resumes normally after draining the backlog.
        await server.SendNotificationAsync(2, 2, "after-backlog");
        await context.RunNextAsync(ct);
        Assert.Equal(notificationCount + 1, handled.Count);
        Assert.Equal("after-backlog", handled[^1]);
        Assert.Equal(0, Volatile.Read(ref disconnected));
    }

    private sealed class ControlledNotificationContext : SynchronizationContext
    {
        private readonly System.Threading.Channels.Channel<(SendOrPostCallback Callback, object? State)> _callbacks =
            System.Threading.Channels.Channel.CreateUnbounded<(SendOrPostCallback, object?)>();

        public override void Post(SendOrPostCallback callback, object? state) => _callbacks.Writer.TryWrite((callback, state));

        public async Task RunNextAsync(CancellationToken ct)
        {
            var work = await _callbacks.Reader.ReadAsync(ct).ConfigureAwait(false);
            var previous = Current;
            SetSynchronizationContext(this);
            try { work.Callback(work.State); }
            finally { SetSynchronizationContext(previous); }
        }
    }

    [Fact]
    public async Task Client_successful_request_writes_trace_request_logs()
    {
        LoopbackTransport.CreatePair(out var clientTransport, out var serverTransport);
        var serializer = new JsonRpcSerializer();
        var loggerProvider = new CategoryRecordingLoggerProvider();
        using var loggerFactory = LoggerFactory.Create(logging =>
        {
            logging.SetMinimumLevel(LogLevel.Trace);
            logging.AddProvider(loggerProvider);
        });
        var registry = new RpcServiceRegistry();
        var server = TestRpcSession.Create(serverTransport, serializer, ownsTransport: false, registry: registry);
        registry.Register(1, 1, (_, req, ct) =>
        {
            using var payload = serializer.SerializeFrame("ok");
            return new ValueTask<RpcServerResponse>(
                RpcServerResponse.Encode(
                    req.RequestId, RpcStatus.Ok, payload.ToArray()));
        });

        await server.StartAsync();
        var client = new RpcClientRuntime(clientTransport, serializer, loggerFactory: loggerFactory);
        await client.StartAsync();

        await client.CallAsync(EchoMethod, "world");

        Assert.Contains(loggerProvider.Entries, entry =>
            entry.Category == "Lakona.Rpc.Client.Request" &&
            entry.Level == LogLevel.Trace &&
            entry.Message.Contains("RPC request sent", StringComparison.Ordinal));
        Assert.Contains(loggerProvider.Entries, entry =>
            entry.Category == "Lakona.Rpc.Client.Request" &&
            entry.Level == LogLevel.Trace &&
            entry.Message.Contains("RPC request completed", StringComparison.Ordinal) &&
            entry.Message.Contains("status=Ok", StringComparison.OrdinalIgnoreCase));

        await client.DisposeAsync();
        await server.StopAsync();
        await clientTransport.DisposeAsync();
    }

    [Fact]
    public async Task Debug_minimum_level_suppresses_successful_request_trace_logs()
    {
        LoopbackTransport.CreatePair(out var clientTransport, out var serverTransport);
        var serializer = new JsonRpcSerializer();
        var loggerProvider = new CategoryRecordingLoggerProvider();
        using var loggerFactory = LoggerFactory.Create(logging =>
        {
            logging.SetMinimumLevel(LogLevel.Debug);
            logging.AddProvider(loggerProvider);
        });
        var registry = new RpcServiceRegistry();
        var server = new RpcSession(
            serverTransport,
            serializer,
            registry: registry,
            connectionId: "debug-filter-test",
            ownsTransport: false,
            requestLogger: loggerFactory.CreateLogger("Lakona.Rpc.Server.Request"));
        registry.Register(1, 1, (_, req, ct) =>
        {
            using var payload = serializer.SerializeFrame("ok");
            return new ValueTask<RpcServerResponse>(
                RpcServerResponse.Encode(
                    req.RequestId, RpcStatus.Ok, payload.ToArray()));
        });

        await server.StartAsync();
        var client = new RpcClientRuntime(
            clientTransport,
            serializer,
            loggerFactory: loggerFactory);
        await client.StartAsync();

        await client.CallAsync(EchoMethod, "filtered");

        Assert.DoesNotContain(loggerProvider.Entries, entry =>
            entry.Message.Contains("RPC request", StringComparison.Ordinal));

        await client.DisposeAsync();
        await server.StopAsync();
        await clientTransport.DisposeAsync();
    }

    private static async Task<RpcResponseFrame> ReceiveResponseAsync(ITransport transport)
    {
        using var frame = await transport.ReceiveFrameAsync();
        return RpcEnvelopeCodec.DecodeResponse(frame);
    }

    private sealed class CategoryRecordingLoggerProvider(Action<CategoryRecordingLoggerProvider.LogEntry>? onEntry = null) : ILoggerProvider
    {
        public List<LogEntry> Entries { get; } = [];

        public bool Contains(Func<LogEntry, bool> predicate)
        {
            lock (Entries)
            {
                return Entries.Any(predicate);
            }
        }

        public ILogger CreateLogger(string categoryName)
        {
            return new CategoryRecordingLogger(categoryName, Entries, onEntry);
        }

        public void Dispose()
        {
        }

        public sealed record LogEntry(string Category, LogLevel Level, string Message, Exception? Exception, object? Payload);

        private sealed class CategoryRecordingLogger(string category, List<LogEntry> entries, Action<LogEntry>? onEntry) : ILogger
        {
            public IDisposable BeginScope<TState>(TState state) where TState : notnull => NullScope.Instance;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(
                LogLevel logLevel,
                EventId eventId,
                TState state,
                Exception? exception,
                Func<TState, Exception?, string> formatter)
            {
                LogEntry entry;
                lock (entries)
                {
                    var fields = state as IEnumerable<KeyValuePair<string, object?>>;
                    var payload = fields?.FirstOrDefault(field => field.Key == "Payload").Value;
                    entry = new LogEntry(category, logLevel, formatter(state, exception), exception, payload);
                    entries.Add(entry);
                }
                onEntry?.Invoke(entry);
            }
        }

        private sealed class NullScope : IDisposable
        {
            public static NullScope Instance { get; } = new();

            public void Dispose()
            {
            }
        }
    }

    private sealed class PayloadProbeRequest;

    private sealed class SensitiveDeserializeSerializer : IRpcSerializer
    {
        public void Serialize<T>(System.Buffers.IBufferWriter<byte> destination, T value)
        {
            var bytes = JsonSerializer.SerializeToUtf8Bytes(value);
            bytes.CopyTo(destination.GetSpan(bytes.Length));
            destination.Advance(bytes.Length);
        }

        public T Deserialize<T>(ReadOnlySpan<byte> payload) =>
            throw new InvalidOperationException("SENSITIVE_SENTINEL");

        public T Deserialize<T>(ReadOnlyMemory<byte> payload) => Deserialize<T>(payload.Span);
    }
}
