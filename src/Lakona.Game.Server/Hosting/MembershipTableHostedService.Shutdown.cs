using Lakona.Game.Cluster;
using Lakona.Game.Server.Actors;
using Lakona.Game.Server.Observability;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Lakona.Game.Server.Hosting;

internal sealed partial class MembershipTableHostedService
{
    private readonly object shutdownGate = new();
    private Task<MembershipPublication>? beginStoppingTask;
    private Task<MembershipPublication>? deadTask;
    internal ClusterShutdownStatus Shutdown => admissionGate.Shutdown;

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        CloseAdmission(ClusterShutdownReason.Requested);
        try
        {
            if (abandonedStartup)
            {
                // Recovery and renewal have exited. This host never opened for
                // work, and Joining cannot enter the graceful Stopping state.
                safetyWindow.Dispose();
                if (await admissionGate.DrainForShutdownAsync(cancellationToken).ConfigureAwait(false)
                    == ClusterDrainOutcome.Completed)
                    await PublishOnce(ref deadTask, PublishDeadAsync, cancellationToken).ConfigureAwait(false);
                return;
            }

            var stopping = await BeginStoppingAsync(cancellationToken).ConfigureAwait(false);
            safetyWindow.Dispose();
            await base.StopAsync(cancellationToken).ConfigureAwait(false);
            // BackgroundService's stop deadline can expire before ExecuteTask finishes.
            // Do not report a clean stop or publish Dead while a worker is still running.
            if (ExecuteTask is { } execution)
            {
                try { await execution.WaitAsync(cancellationToken).ConfigureAwait(false); }
                catch (OperationCanceledException) when (execution.IsCanceled && !executionStarted && !cancellationToken.IsCancellationRequested)
                {
                    // No worker started, so there are no resources left to join.
                }
            }
            if (stopping == MembershipPublication.Confirmed)
                await PublishOnce(ref deadTask, PublishDeadAsync, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            var result = Shutdown.Current;
            DiagnosticSink.Write(() => logger.LogInformation(
                "Cluster withdrawal. NodeId={NodeId} Reason={Reason} AdmissionClosed={AdmissionClosed} Drain={Drain} Stopping={Stopping} Dead={Dead}",
                runtime.Node.Id, result.Reason, result.AdmissionClosed, result.Drain, result.Stopping, result.Dead));
        }
    }

    internal async ValueTask<MembershipPublication> MarkUnavailableAsync()
    {
        CloseAdmission(ClusterShutdownReason.DescriptorRecoveryFailed);
        // The public withdrawal contract includes a bounded local drain even
        // when loss of membership has already disallowed further table writes.
        if (await admissionGate.DrainForShutdownAsync(CancellationToken.None).ConfigureAwait(false)
            != ClusterDrainOutcome.Completed)
            return MembershipPublication.NotAttempted;
        return await BeginStoppingAsync(CancellationToken.None).ConfigureAwait(false);
    }

    private void CloseAdmission(ClusterShutdownReason reason)
    {
        admissionGate.Fence(reason);
        readiness?.MarkStopping();
    }

    internal Task<MembershipPublication> BeginStoppingAsync(CancellationToken cancellationToken)
    {
        CloseAdmission(ClusterShutdownReason.Requested);
        return PublishOnce(ref beginStoppingTask, PublishStoppingAsync, cancellationToken);
    }

    private Task<MembershipPublication> PublishOnce(
        ref Task<MembershipPublication>? attempt,
        Func<CancellationToken, Task<MembershipPublication>> publish,
        CancellationToken cancellationToken)
    {
        TaskCompletionSource<MembershipPublication> completion;
        lock (shutdownGate)
        {
            if (attempt is not null) return attempt;
            if (!manager.HasJoined || cancellationToken.IsCancellationRequested || safetyToken.IsCancellationRequested)
                return Task.FromResult(MembershipPublication.NotAttempted);
            completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
            attempt = completion.Task;
        }

        // Reserve the shared result before running callbacks, without postponing
        // cancellation of peer probes or running provider code under the lock.
        _ = CompleteAsync();
        return completion.Task;

        async Task CompleteAsync()
        {
            try
            {
                using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, safetyToken);
                completion.SetResult(await publish(budget.Token).ConfigureAwait(false));
            }
            catch (Exception exception)
            {
                completion.SetException(exception);
            }
        }
    }

    private async Task<MembershipPublication> PublishStoppingAsync(CancellationToken token)
    {
        CancelPeerOperations();
        try
        {
            var drain = await admissionGate.DrainForShutdownAsync(token).ConfigureAwait(false);
            if (drain != ClusterDrainOutcome.Completed || token.IsCancellationRequested)
                return MembershipPublication.NotAttempted;
        }
        catch (Exception exception)
        {
            DiagnosticSink.Write(() => logger.LogWarning(exception, "Distributed work drain failed. Membership withdrawal was skipped."));
            return MembershipPublication.NotAttempted;
        }
        Shutdown.RecordStopping(MembershipPublication.Unknown);
        try
        {
            await ObserveTableOperationAsync("stopping", async () =>
            {
                await manager.MarkStoppingAsync(token).ConfigureAwait(false);
                // Commit the evidence before completion listeners can observe it.
                Shutdown.RecordStopping(MembershipPublication.Confirmed);
                services.GetService<LocalActorNodeIdentity>()?.ConfirmStopping(manager.Local);
            }).ConfigureAwait(false);
            ClusterDiagnostics.RecordMembershipLifecycle("stopping");
        }
        catch (Exception exception) when (Shutdown.Current.Stopping == MembershipPublication.Unknown)
        {
            DiagnosticSink.Write(() => logger.LogWarning(exception, "Could not publish the cluster node's Stopping state."));
        }
        return Shutdown.Current.Stopping;
    }

    private async Task<MembershipPublication> PublishDeadAsync(CancellationToken token)
    {
        if (token.IsCancellationRequested) return MembershipPublication.NotAttempted;
        Shutdown.RecordDead(MembershipPublication.Unknown);
        try
        {
            await ObserveTableOperationAsync("dead", async () =>
            {
                await manager.MarkDeadAsync(token).ConfigureAwait(false);
                Shutdown.RecordDead(MembershipPublication.Confirmed);
            }).ConfigureAwait(false);
            ClusterDiagnostics.RecordMembershipLifecycle("dead");
        }
        catch (Exception exception) when (Shutdown.Current.Dead == MembershipPublication.Unknown)
        {
            DiagnosticSink.Write(() => logger.LogWarning(exception, "Could not publish graceful cluster shutdown."));
        }
        return Shutdown.Current.Dead;
    }
}
