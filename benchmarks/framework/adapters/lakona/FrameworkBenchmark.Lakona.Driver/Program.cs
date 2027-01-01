using System.Collections.Concurrent;
using System.Diagnostics;
using System.Reflection;
using FrameworkBenchmark.Contracts;
using FrameworkBenchmark.Lakona.Contracts;
using FrameworkBenchmark.Lakona.Driver;
using FrameworkBenchmark.Lakona.Driver.Generated;
using Lakona.Game.Client;
using Lakona.Rpc.Client;
using Lakona.Rpc.Core;
using Lakona.Rpc.Serializer.MemoryPack;
using Lakona.Rpc.Transport.WebSocket;

return await DriverProgram.RunAsync(args);

internal static class DriverProgram
{
    public static async Task<int> RunAsync(string[] args)
    {
        try
        {
            var casePath = ReadOption(args, "--case");
            var resultPath = ReadOption(args, "--result");
            var command = BenchmarkJson.Read<CaseCommand>(casePath);
            if (command.Workload is not ("frontdoor.echo" or "cluster.direct" or "cluster.routed"))
            {
                throw new InvalidDataException($"Lakona driver does not support '{command.Workload}'.");
            }

            var endpoint = command.Endpoints.TryGetValue("client", out var value)
                ? value
                : throw new InvalidDataException("The case command does not contain the client endpoint.");
            CaseResult? result = null;
            await WithClientsAsync(
                command.ConnectionCount, command.Timing.StartupTimeoutMilliseconds,
                _ => new LakonaGameClient(new LakonaGameClientOptions(
                    new WsTransport(endpoint), new MemoryPackRpcSerializer())),
                (client, token) => client.ConnectAsync(token).AsTask(), async clients =>
            {
                var requestIds = new RequestIdSource();
                await RunWarmupAsync(clients, command, requestIds);
                var calls = clients.Select(client =>
                    new Func<EchoRequest, CancellationToken, ValueTask<EchoResponse>>((request, token) =>
                        SendAsync(client, command.Workload, request, token))).ToArray();
                result = await MeasureAsync(command, calls, requestIds);
            });
            BenchmarkJson.Write(resultPath, result!);
            return 0;
        }
        catch (Exception ex)
        {
            await Console.Error.WriteLineAsync(ex.ToString());
            return 2;
        }
    }

    internal static async Task WithClientsAsync<T>(
        int count,
        int startupMilliseconds,
        Func<int, T> create,
        Func<T, CancellationToken, Task> connect,
        Func<IReadOnlyList<T>, Task> measure) where T : IAsyncDisposable
    {
        var clients = new List<T>(count);
        var failures = new List<Exception>();
        try
        {
            for (var i = 0; i < count; i++) clients.Add(create(i));
            using (var deadline = new CancellationTokenSource(startupMilliseconds))
            {
                // Capture synchronous throws too. No disposal while another connect is in flight.
                var started = Task.WhenAll(clients.Select(async client => await connect(client, deadline.Token)));
                try { await started; }
                catch when (started.Exception is { } errors) { failures.AddRange(errors.InnerExceptions); }
                if (failures.Count == 0) deadline.Token.ThrowIfCancellationRequested();
            }
            if (failures.Count == 0) await measure(clients);
        }
        catch (Exception error) { failures.Add(error); }
        finally
        {
            foreach (var client in clients)
            {
                try { await client.DisposeAsync(); }
                catch (Exception error) { failures.Add(error); }
            }
        }

        if (failures.Count > 0) throw new AggregateException("Benchmark client lifecycle failed.", failures);
    }

    internal static async Task<CaseResult> MeasureAsync(
        CaseCommand command,
        IReadOnlyList<Func<EchoRequest, CancellationToken, ValueTask<EchoResponse>>> calls,
        RequestIdSource? requestIds = null)
    {
        requestIds ??= new RequestIdSource();
        var accumulator = new ResultAccumulator(command.Histogram);
        var end = Stopwatch.GetTimestamp() + ToStopwatchTicks(command.Timing.MeasurementMilliseconds);
        var drainEnd = end + ToStopwatchTicks(command.Timing.DrainTimeoutMilliseconds);
        await Task.WhenAll(calls.Select(call => RunMeasurementWorkerAsync(
            call, command, requestIds, accumulator, end, drainEnd)));
        return accumulator.CreateResult(command);
    }

    private static Task RunWarmupAsync(
        IReadOnlyList<LakonaGameClient> clients,
        CaseCommand command,
        RequestIdSource requestIds)
    {
        if (command.Timing.WarmupMilliseconds == 0)
        {
            return Task.CompletedTask;
        }

        var end = Stopwatch.GetTimestamp() + ToStopwatchTicks(command.Timing.WarmupMilliseconds);
        return Task.WhenAll(clients.Select(client => RunWarmupWorkerAsync(client, command, requestIds, end)));
    }

    private static async Task RunWarmupWorkerAsync(
        LakonaGameClient client,
        CaseCommand command,
        RequestIdSource requestIds,
        long end)
    {
        while (Stopwatch.GetTimestamp() < end)
        {
            var requestId = requestIds.Next();
            var payload = PayloadGenerator.Create(command.Seed, requestId, command.PayloadSize);
            var response = await CallAsync(
                (request, token) => SendAsync(client, command.Workload, request, token),
                command, requestId, payload, long.MaxValue);
            if (!IsValid(response, requestId, payload, ExpectedTerminalNode(command.Workload, requestId)))
            {
                throw new InvalidDataException("Lakona returned an invalid response during warm-up.");
            }
        }
    }

    private static async Task RunMeasurementWorkerAsync(
        Func<EchoRequest, CancellationToken, ValueTask<EchoResponse>> call,
        CaseCommand command,
        RequestIdSource requestIds,
        ResultAccumulator accumulator,
        long end,
        long drainEnd)
    {
        while (Stopwatch.GetTimestamp() < end)
        {
            var requestId = requestIds.Next();
            var payload = PayloadGenerator.Create(command.Seed, requestId, command.PayloadSize);
            accumulator.Started();
            var started = Stopwatch.GetTimestamp();
            try
            {
                var response = await CallAsync(call, command, requestId, payload, drainEnd);
                accumulator.Completed(ToMicroseconds(Stopwatch.GetTimestamp() - started));
                switch (EchoResponseClassifier.Classify(
                    response,
                    requestId,
                    payload,
                    ExpectedTerminalNode(command.Workload, requestId)))
                {
                    case EchoResponseOutcome.Corrupt: accumulator.Corrupt(); break;
                    case EchoResponseOutcome.Misrouted: accumulator.Misrouted(); break;
                    case EchoResponseOutcome.Succeeded: accumulator.Succeeded(); break;
                }
            }
            catch (DrainCanceledException)
            {
                accumulator.CanceledAtDrain();
                break;
            }
            catch (TimeoutException)
            {
                accumulator.TimedOut();
                break;
            }
            catch (RpcException)
            {
                accumulator.Completed(ToMicroseconds(Stopwatch.GetTimestamp() - started));
                accumulator.Rejected();
            }
            catch (Exception)
            {
                accumulator.Disconnected();
                break;
            }
        }
    }

    private static async Task<EchoResponse> CallAsync(
        Func<EchoRequest, CancellationToken, ValueTask<EchoResponse>> call,
        CaseCommand command,
        long requestId,
        byte[] payload,
        long drainEnd)
    {
        var request = new EchoRequest
        {
            RequestId = requestId,
            Payload = payload,
            TargetKey = BenchmarkRouting.TargetKey(requestId)
        };
        var requestEnd = Stopwatch.GetTimestamp() + ToStopwatchTicks(command.Timing.RequestTimeoutMilliseconds);
        var canceledAtDrain = drainEnd <= requestEnd;
        var deadline = Math.Min(requestEnd, drainEnd);
        using var timeout = new CancellationTokenSource();
        var remaining = Stopwatch.GetElapsedTime(Stopwatch.GetTimestamp(), deadline);
        if (remaining <= TimeSpan.Zero) timeout.Cancel();
        else timeout.CancelAfter(TimeSpan.FromMilliseconds(Math.Ceiling(remaining.TotalMilliseconds)));
        try
        {
            timeout.Token.ThrowIfCancellationRequested();
            var response = await call(request, timeout.Token);
            // Timer delivery and a cooperative transport are both best effort.
            if (Stopwatch.GetTimestamp() >= deadline || timeout.IsCancellationRequested)
                throw new OperationCanceledException(timeout.Token);
            return response;
        }
        catch (Exception ex) when ((ex is OperationCanceledException && timeout.IsCancellationRequested)
                                   || (ex is OperationCanceledException or RpcException && Stopwatch.GetTimestamp() >= deadline))
        {
            if (canceledAtDrain) throw new DrainCanceledException(ex);
            throw new TimeoutException("Lakona request timed out.", ex);
        }
    }

    private sealed class DrainCanceledException(Exception inner)
        : OperationCanceledException("Lakona drain deadline reached.", inner);

    private static ValueTask<EchoResponse> SendAsync(
        LakonaGameClient client, string workload, EchoRequest request, CancellationToken token)
    {
        var service = (EchoServiceClient)client.Api.Benchmark.Echo;
        return workload switch
        {
            "cluster.direct" => service.DirectAsync(request, token),
            "cluster.routed" => service.RoutedAsync(request, token),
            _ => service.EchoAsync(request, token)
        };
    }

    private static string ExpectedTerminalNode(string workload, long requestId) => workload switch
    {
        "cluster.direct" => "worker-1",
        "cluster.routed" => BenchmarkRouting.Owner(BenchmarkRouting.TargetKey(requestId)),
        _ => "frontdoor-1"
    };

    private static bool IsValid(EchoResponse response, long requestId, byte[] payload, string terminalNode) =>
        response.RequestId == requestId &&
        response.TerminalNode == terminalNode &&
        response.Payload.AsSpan().SequenceEqual(payload);

    private static long ToStopwatchTicks(int milliseconds) =>
        checked((long)(milliseconds * (Stopwatch.Frequency / 1000d)));

    private static long ToMicroseconds(long ticks) =>
        Math.Max(1, (long)Math.Ceiling(ticks * (1_000_000d / Stopwatch.Frequency)));

    private static string ReadOption(string[] args, string name)
    {
        var index = Array.IndexOf(args, name);
        return index >= 0 && index + 1 < args.Length
            ? args[index + 1]
            : throw new ArgumentException($"{name} <path> is required.");
    }

    internal sealed class RequestIdSource
    {
        private long current;

        public long Next() => Interlocked.Increment(ref current);
    }

    private sealed class ResultAccumulator
    {
        private readonly HistogramConfiguration configuration;
        private readonly ConcurrentDictionary<long, long> buckets = new();
        private long started;
        private long completed;
        private long succeeded;
        private long rejected;
        private long corrupt;
        private long misrouted;
        private long timedOut;
        private long disconnected;
        private long canceledAtDrain;
        private long maximum;
        private long overflowCount;

        public ResultAccumulator(HistogramConfiguration configuration)
        {
            this.configuration = configuration;
        }

        public void Started() => Interlocked.Increment(ref started);
        public void Succeeded() => Interlocked.Increment(ref succeeded);
        public void Rejected() => Interlocked.Increment(ref rejected);
        public void Corrupt() => Interlocked.Increment(ref corrupt);
        public void Misrouted() => Interlocked.Increment(ref misrouted);
        public void TimedOut() => Interlocked.Increment(ref timedOut);
        public void Disconnected() => Interlocked.Increment(ref disconnected);
        public void CanceledAtDrain() => Interlocked.Increment(ref canceledAtDrain);

        public void Completed(long microseconds)
        {
            var value = Math.Clamp(
                microseconds,
                configuration.LowestDiscernibleValue,
                configuration.HighestTrackableValue);
            var upperBound = HistogramBucketQuantizer.UpperBound(value, configuration.SignificantDigits);
            buckets.AddOrUpdate(upperBound, 1, static (_, count) => count + 1);
            Interlocked.Increment(ref completed);
            InterlockedExtensions.Max(ref maximum, microseconds);
            if (microseconds > configuration.HighestTrackableValue)
                Interlocked.Increment(ref overflowCount);
        }

        public CaseResult CreateResult(CaseCommand command)
        {
            var outcomes = new CaseOutcomeCounts(
                started,
                completed,
                succeeded,
                rejected,
                corrupt,
                misrouted,
                timedOut,
                disconnected,
                canceledAtDrain,
                null);
            var histogramBuckets = buckets
                .OrderBy(static pair => pair.Key)
                .Select(static pair => new HistogramBucket(pair.Key, pair.Value))
                .ToArray();
            var histogram = new LatencyHistogram(
                configuration.Unit,
                configuration.LowestDiscernibleValue,
                configuration.HighestTrackableValue,
                configuration.SignificantDigits,
                completed,
                maximum,
                histogramBuckets,
                overflowCount);
            return new CaseResult(
                BenchmarkSchemaVersions.V1,
                command.CaseId,
                command.Framework,
                command.Workload,
                succeeded / (command.Timing.MeasurementMilliseconds / 1000d),
                outcomes,
                histogram,
                new Dictionary<string, string>
                {
                    ["runtime"] = $".NET {Environment.Version}",
                    ["duplicateObservation"] = "not observable through the single-completion RPC API",
                    ["transport"] = "Lakona.Game WebSocket; handshake before warmup",
                    ["serializer"] = "MemoryPack 1.21.4",
                    ["clientLibrary"] = $"Lakona.Game.Client {typeof(LakonaGameClientOptions).Assembly.GetName().Version}",
                    ["frameworkRevision"] = typeof(DriverProgram).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>().FirstOrDefault(attribute => attribute.Key == "BenchmarkRevision")?.Value ?? "unrecorded",
                    ["routedPath"] = "ActorAccess.Route + native Actor Directory + TCP/MemoryPack actor dispatch",
                    ["connectionPolicy"] = "one persistent connection per outstanding slot"
                });
        }
    }

    private static class InterlockedExtensions
    {
        public static void Max(ref long location, long value)
        {
            var current = Volatile.Read(ref location);
            while (current < value)
            {
                var observed = Interlocked.CompareExchange(ref location, value, current);
                if (observed == current)
                {
                    return;
                }

                current = observed;
            }
        }
    }
}
