using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using System.Runtime.Loader;
using Lakona.Rpc.Core;
using Lakona.Rpc.Server;
using Lakona.Rpc.Server.Observability;
using Xunit;

namespace Lakona.Rpc.Tests;

public sealed partial class RpcRouteTelemetryTests
{
    [Theory]
    [InlineData("started")]
    [InlineData("queue.duration")]
    [InlineData("outcome")]
    [InlineData("duration")]
    public async Task First_publication_failure_does_not_disable_other_request_instruments(string fault)
    {
        // Load a fresh Server with its own static instruments. The BCL meter listener and
        // transport remain shared. Never reset live process-wide fields between tests.
        var isolated = new AssemblyLoadContext("rpc-meter-startup", isCollectible: true);
        try
        {
            isolated.LoadFromAssemblyPath(typeof(RpcServerHost).Assembly.Location);
            var assembly = isolated.LoadFromAssemblyPath(typeof(ColdStartProbe).Assembly.Location);
            var probe = assembly.GetType(typeof(ColdStartProbe).FullName!, throwOnError: true)!
                .GetMethod(nameof(ColdStartProbe.RunAsync))!.CreateDelegate<Func<Task>>();
            var measurements = new ConcurrentQueue<string>();
            var triggered = 0;
            const string prefix = "lakona.rpc.server.request.";
            using var listener = new MeterListener();
            var armed = false;
            listener.InstrumentPublished = (instrument, current) =>
            {
                // Start also replays instruments published by earlier tests.
                if (!armed || instrument.Meter.Name != LakonaRpcServerTelemetry.MeterName) return;
                if (instrument.Name == prefix + fault)
                {
                    Interlocked.Increment(ref triggered);
                    throw new IOException("publication unavailable");
                }
                current.EnableMeasurementEvents(instrument);
            };
            listener.SetMeasurementEventCallback<long>((instrument, _, _, _) => measurements.Enqueue(instrument.Name));
            listener.SetMeasurementEventCallback<double>((instrument, _, _, _) => measurements.Enqueue(instrument.Name));
            listener.Start();
            armed = true;
            await probe().WaitAsync(Deadline.Token);
            Assert.Equal(1, triggered);
            foreach (var name in new[] { "started", "queue.duration", "outcome", "duration" })
                Assert.Equal(name == fault ? 0 : 2, measurements.Count(entry => entry == prefix + name));
        }
        finally { isolated.Unload(); }
    }

    private static class ColdStartProbe
    {
        public static async Task RunAsync()
        {
            await using var fixture = new Fixture();
            await fixture.StartAsync();
            for (uint id = 1; id <= 2; id++)
            {
                await fixture.SendAsync(id, 99, 99);
                using var response = await fixture.ReceiveAsync();
                Assert.Equal(id, response.RequestId);
                Assert.Equal(RpcStatus.NotFound, response.Status);
            }
        }
    }
}
