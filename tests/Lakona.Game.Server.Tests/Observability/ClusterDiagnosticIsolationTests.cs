using System.Diagnostics;
using Lakona.Game.Cluster;
using Lakona.Game.Server.Tests.Testing;
using Xunit;

namespace Lakona.Game.Server.Tests.Observability;

[Collection<MembershipDiagnosticsCollection>]
public sealed class ClusterDiagnosticIsolationTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_listener_failure_restores_the_parent_in_the_same_execution_context(bool failOnStart)
    {
        using var parent = new Activity("operation").Start();
        var calls = 0;
        void Fail(Activity activity)
        {
            if (activity.OperationName != "cluster.test") return;
            calls++;
            throw new InvalidOperationException("Injected callback failure.");
        }
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source == ClusterDiagnostics.ActivitySource,
            Sample = static (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
            ActivityStarted = failOnStart ? Fail : null,
            ActivityStopped = failOnStart ? null : Fail
        };
        ActivitySource.AddActivityListener(listener);
        using (var scope = ClusterDiagnostics.StartActivity("cluster.test"))
        {
            scope.SetTag("outcome", "success");
            if (failOnStart) Assert.Same(parent, Activity.Current);
            else Assert.Same(parent, Activity.Current?.Parent);
        }
        Assert.Same(parent, Activity.Current);
        Assert.Equal(1, calls);
    }

    [Fact]
    public void Faulty_directory_metrics_cannot_turn_transitions_or_rejections_into_listener_errors()
    {
        const string prefix = "lakona.game.cluster.";
        using var transition = new MembershipMetricFault(prefix + "actor_directory.transition.duration",
            prefix + "outcome", "success");
        using var directory = new MembershipMetricFault(prefix + "actor_directory.failure",
            prefix + "reason", "unavailable");
        using var proof = new MembershipMetricFault(prefix + "actor_request.proof_failure",
            prefix + "reason", "activation");
        ClusterDiagnostics.RecordActorDirectoryTransition("success", "handoff", TimeSpan.Zero);
        ClusterDiagnostics.RecordActorDirectoryFailure(ActorDirectoryFailureReason.Unavailable);
        ClusterDiagnostics.RecordActorRequestProofFailure(ActorRequestProofFailureReason.Activation);
        Assert.Equal(1, transition.Attempts);
        Assert.Equal(1, directory.Attempts);
        Assert.Equal(1, proof.Attempts);
    }
}
