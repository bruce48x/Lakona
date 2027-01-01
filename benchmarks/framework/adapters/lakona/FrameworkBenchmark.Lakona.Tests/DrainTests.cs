using FrameworkBenchmark.Contracts;
using FrameworkBenchmark.Lakona.Contracts;
using Xunit;

namespace FrameworkBenchmark.Lakona.Tests;

public sealed class DrainTests
{
    private sealed class Probe(int index, List<int> disposed) : IAsyncDisposable
    {
        public int Index => index;

        public ValueTask DisposeAsync()
        {
            disposed.Add(index);
            if (index == 0) throw new InvalidOperationException("cleanup");
            return ValueTask.CompletedTask;
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ClientScopeDrainsAllConnectionsAndRetainsBothErrors(bool creating)
    {
        var disposed = new List<int>();
        var settled = false;
        var failure = await Assert.ThrowsAsync<AggregateException>(() => DriverProgram.WithClientsAsync(
            3, 10000, i => creating && i == 2 ? throw new InvalidOperationException("create") : new Probe(i, disposed),
            async (client, token) =>
            {
                if (client.Index == 1) throw new InvalidOperationException("connect");
                await Task.Yield();
                Assert.Empty(disposed);
                settled = true;
            }, _ => throw new InvalidOperationException("must not measure")));
        Assert.Equal(!creating, settled);
        Assert.Equal(creating ? [0, 1] : new[] { 0, 1, 2 }, disposed);
        Assert.Equal([creating ? "create" : "connect", "cleanup"], failure.InnerExceptions.Select(e => e.Message));
    }

    [Theory]
    [InlineData(10000, 40, true)]
    [InlineData(40, 10000, false)]
    public async Task CorrectReplyCannotWinAfterTheDeadline(int requestTimeout, int drainTimeout, bool drain)
    {
        async ValueTask<EchoResponse> IgnoreCancellation(EchoRequest request, CancellationToken token)
        {
            await Task.Delay(220, TestContext.Current.CancellationToken);
            return new EchoResponse { RequestId = request.RequestId, Payload = request.Payload, TerminalNode = "frontdoor-1" };
        }

        var result = await DriverProgram.MeasureAsync(Command(requestTimeout, drainTimeout), [IgnoreCancellation]);
        Assert.Equal(1, result.Outcomes.Started);
        Assert.Equal(drain ? 1 : 0, result.Outcomes.CanceledAtDrain);
        Assert.Equal(drain ? 0 : 1, result.Outcomes.TimedOut);
        Assert.Equal(0, result.Outcomes.Completed);
        Assert.Equal(0, result.Histogram.TotalCount);
    }

    [Theory]
    [InlineData(10000, 50, true)]
    [InlineData(50, 10000, false)]
    public async Task OutstandingCallsObserveTheEarlierDeadline(int requestTimeout, int drainTimeout, bool drain)
    {
        var canceled = 0;
        async ValueTask<EchoResponse> Hold(EchoRequest request, CancellationToken token)
        {
            try { await Task.Delay(Timeout.Infinite, token); }
            finally { Interlocked.Increment(ref canceled); }
            throw new InvalidOperationException();
        }

        var result = await DriverProgram.MeasureAsync(Command(requestTimeout, drainTimeout), [Hold, Hold])
            .WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        Assert.Equal(2, canceled);
        Assert.Equal(2, result.Outcomes.Started);
        Assert.Equal(drain ? 2 : 0, result.Outcomes.CanceledAtDrain);
        Assert.Equal(drain ? 0 : 2, result.Outcomes.TimedOut);
        Assert.Equal(0, result.Outcomes.Disconnected);
        Assert.Equal(0, result.Outcomes.Completed);
        Assert.Equal(0, result.Histogram.TotalCount);
    }

    [Fact]
    public async Task HistogramOverflowKeepsTrueMaximumAndUnavailableDuplicateCount()
    {
        var command = Command(10000, 10000) with { Histogram = new("microseconds", 1, 50, 3) };
        async ValueTask<EchoResponse> Respond(EchoRequest request, CancellationToken token)
        {
            await Task.Delay(150, token);
            return new() { RequestId = request.RequestId, Payload = request.Payload, TerminalNode = "frontdoor-1" };
        }
        var result = await DriverProgram.MeasureAsync(command, [Respond]);
        Assert.True(result.Histogram.Maximum > 50);
        Assert.Equal(50, Assert.Single(result.Histogram.Buckets).UpperBound);
        using var json = System.Text.Json.JsonDocument.Parse(
            System.Text.Json.JsonSerializer.Serialize(result, BenchmarkJson.Options));
        Assert.Equal(1, json.RootElement.GetProperty("histogram").GetProperty("overflowCount").GetInt32());
        Assert.Null((long?)result.Outcomes.DuplicateResponses);
    }

    [Fact]
    public async Task ResponseDuringDrainStillCompletesNormally()
    {
        async ValueTask<EchoResponse> Respond(EchoRequest request, CancellationToken token)
        {
            await Task.Delay(250, token);
            return new EchoResponse { RequestId = request.RequestId, Payload = request.Payload, TerminalNode = "frontdoor-1" };
        }

        var result = await DriverProgram.MeasureAsync(Command(10000, 10000), [Respond])
            .WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        Assert.Equal(1, result.Outcomes.Started);
        Assert.Equal(1, result.Outcomes.Succeeded);
        Assert.Equal(1, result.Histogram.TotalCount);
        Assert.Equal(0, result.Outcomes.CanceledAtDrain);
    }

    [Fact]
    public async Task UnrelatedCancellationIsNotReportedAsDrainCancellation()
    {
        ValueTask<EchoResponse> Disconnect(EchoRequest request, CancellationToken token) =>
            throw new OperationCanceledException("connection stopped");
        var result = await DriverProgram.MeasureAsync(Command(10000, 10000), [Disconnect]);
        Assert.Equal(1, result.Outcomes.Disconnected);
        Assert.Equal(0, result.Outcomes.CanceledAtDrain);
        Assert.Equal(0, result.Outcomes.TimedOut);
    }

    private static CaseCommand Command(int requestTimeout, int drainTimeout) => new(
        "1", "test", "test", "lakona", "frontdoor.echo", 32, 2, 2, 7,
        new SuiteTiming(10000, 10000, 0, 100, requestTimeout, drainTimeout, 1000),
        new HistogramConfiguration("microseconds", 1, 60000000, 3), new Dictionary<string, string>());
}
