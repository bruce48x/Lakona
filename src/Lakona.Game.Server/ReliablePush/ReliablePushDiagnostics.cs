using System.Diagnostics.Metrics;
using Lakona.Game.Server.Observability;

namespace Lakona.Game.Server.ReliablePush;

internal static class ReliablePushDiagnostics
{
    private static readonly Meter Meter = new(LakonaGameServerTelemetry.ReliablePushMeterName);

    private static readonly Counter<long> ContinuityLost = Meter.CreateCounter<long>(
        "lakona.game.reliable_push.continuity_lost",
        description: "Number of reliable push recovery attempts requiring state refresh.");

    internal static void RecordGap(string stage) =>
        ContinuityLost.Add(1, new KeyValuePair<string, object?>("reason", stage));
}
