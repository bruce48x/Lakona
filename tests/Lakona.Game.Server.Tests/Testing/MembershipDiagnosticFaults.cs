using System.Diagnostics.Metrics;
using Lakona.Game.Cluster;
using Xunit;

namespace Lakona.Game.Server.Tests.Testing;

// A MeterListener subscribes process-wide. A fault must never escape into another test.
[CollectionDefinition(DisableParallelization = true)]
public sealed class MembershipDiagnosticsCollection;

internal sealed class MembershipMetricFault : IDisposable
{
    private readonly MeterListener listener = new();
    private int attempts;
    public int Attempts => Volatile.Read(ref attempts);

    public MembershipMetricFault(string instrumentName, string tag, string value, bool fail = true)
    {
        listener.InstrumentPublished = (instrument, current) =>
        {
            if (instrument.Meter == ClusterDiagnostics.Meter && instrument.Name == instrumentName)
                current.EnableMeasurementEvents(instrument);
        };
        listener.SetMeasurementEventCallback<long>((_, _, tags, _) => Record(tags));
        listener.SetMeasurementEventCallback<double>((_, _, tags, _) => Record(tags));
        listener.Start();

        void Record(ReadOnlySpan<KeyValuePair<string, object?>> tags)
        {
            foreach (var item in tags)
            {
                if (item.Key != tag || !Equals(item.Value, value)) continue;
                Interlocked.Increment(ref attempts);
                if (fail) throw new InvalidOperationException("Injected metric failure.");
            }
        }
    }

    public void Dispose() => listener.Dispose();
}
