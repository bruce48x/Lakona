using System.Diagnostics;
using System.Diagnostics.Metrics;
using Lakona.Game.Server.Observability;

namespace Lakona.Game.Cluster
{
    public static class ClusterDiagnostics
    {
        public const string MeterName = LakonaGameServerTelemetry.ClusterMeterName;
        public const string ActivitySourceName = LakonaGameServerTelemetry.ClusterActivitySourceName;
        private static readonly string? InstrumentationVersion =
            typeof(ClusterDiagnostics).Assembly.GetName().Version?.ToString();
        public static readonly Meter Meter = new(MeterName, InstrumentationVersion);
        public static readonly ActivitySource ActivitySource = new(ActivitySourceName, InstrumentationVersion);
        private static readonly Counter<long> MembershipTableOperationCounter = Meter.CreateCounter<long>(
            "lakona.game.cluster.membership.table.operation");
        private static readonly Histogram<double> MembershipTableOperationDuration = Meter.CreateHistogram<double>(
            "lakona.game.cluster.membership.table.operation.duration",
            unit: "s");
        private static readonly Counter<long> MembershipLifecycleCounter = Meter.CreateCounter<long>(
            "lakona.game.cluster.membership.lifecycle");
        private static readonly Histogram<int> JoiningSlotCount = Meter.CreateHistogram<int>(
            "lakona.game.cluster.membership.joining.count");
        private static readonly Histogram<double> OldestJoiningAge = Meter.CreateHistogram<double>(
            "lakona.game.cluster.membership.joining.oldest_age", unit: "s");
        private static readonly Histogram<double> ActorDirectoryTransitionDuration = Meter.CreateHistogram<double>(
            "lakona.game.cluster.actor_directory.transition.duration",
            unit: "s");
        private static readonly Counter<long> ActorDirectoryFailureCounter = Meter.CreateCounter<long>(
            "lakona.game.cluster.actor_directory.failure");
        private static readonly Counter<long> ActorRequestProofFailureCounter = Meter.CreateCounter<long>(
            "lakona.game.cluster.actor_request.proof_failure");

        internal static DiagnosticActivity StartActivity(string name) =>
            DiagnosticActivity.Start(ActivitySource, name);

        internal static void RecordMembershipTableOperation(string operation, string outcome, TimeSpan elapsed)
        {
            var tags = new TagList
            {
                { "lakona.game.cluster.operation", operation },
                { "lakona.game.cluster.outcome", outcome }
            };
            DiagnosticSink.Write(tags, static values => MembershipTableOperationCounter.Add(1, values));
            DiagnosticSink.Write((elapsed, tags), static value =>
                MembershipTableOperationDuration.Record(value.elapsed.TotalSeconds, value.tags));
        }

        internal static void RecordMembershipLifecycle(string state) =>
            DiagnosticSink.Write(state, static value => MembershipLifecycleCounter.Add(
                1,
                new KeyValuePair<string, object?>("lakona.game.cluster.membership.state", value)));

        internal static void RecordJoiningSlots(int count, TimeSpan oldestAge)
        {
            DiagnosticSink.Write(count, static value => JoiningSlotCount.Record(value));
            DiagnosticSink.Write(oldestAge, static value => OldestJoiningAge.Record(value.TotalSeconds));
        }

        internal static void RecordActorDirectoryTransition(
            string outcome,
            string mode,
            TimeSpan elapsed)
        {
            var tags = new TagList
            {
                { "lakona.game.cluster.outcome", outcome },
                { "lakona.game.cluster.actor_directory.mode", mode }
            };
            DiagnosticSink.Write((elapsed, tags), static value =>
                ActorDirectoryTransitionDuration.Record(value.elapsed.TotalSeconds, value.tags));
        }

        internal static void RecordActorDirectoryFailure(ActorDirectoryFailureReason reason) =>
            DiagnosticSink.Write(new KeyValuePair<string, object?>(
                "lakona.game.cluster.reason",
                reason switch
                {
                    ActorDirectoryFailureReason.Unavailable => "unavailable",
                    ActorDirectoryFailureReason.Conflict => "conflict",
                    _ => throw new ArgumentOutOfRangeException(nameof(reason), reason, null)
                }), static tag => ActorDirectoryFailureCounter.Add(1, tag));

        internal static void RecordActorRequestProofFailure(ActorRequestProofFailureReason reason) =>
            DiagnosticSink.Write(new KeyValuePair<string, object?>(
                "lakona.game.cluster.reason",
                reason switch
                {
                    ActorRequestProofFailureReason.ClusterIncarnation => "cluster_incarnation",
                    ActorRequestProofFailureReason.LocalNode => "local_node",
                    ActorRequestProofFailureReason.TargetNode => "target_node",
                    ActorRequestProofFailureReason.NodeIncarnation => "node_incarnation",
                    ActorRequestProofFailureReason.MembershipView => "membership_view",
                    ActorRequestProofFailureReason.DirectoryUnavailable => "directory_unavailable",
                    ActorRequestProofFailureReason.Activation => "activation",
                    _ => throw new ArgumentOutOfRangeException(nameof(reason), reason, null)
                }), static tag => ActorRequestProofFailureCounter.Add(1, tag));
    }

    internal enum ActorDirectoryFailureReason
    {
        Unavailable,
        Conflict
    }

    internal enum ActorRequestProofFailureReason
    {
        None,
        ClusterIncarnation,
        LocalNode,
        TargetNode,
        NodeIncarnation,
        MembershipView,
        DirectoryUnavailable,
        Activation
    }
}
