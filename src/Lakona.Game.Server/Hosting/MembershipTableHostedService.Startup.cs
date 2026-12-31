using Lakona.Game.Cluster;
using Lakona.Game.Server.Observability;
using Microsoft.Extensions.Logging;

namespace Lakona.Game.Server.Hosting;

internal sealed partial class MembershipTableHostedService
{
    private volatile bool abandonedStartup;

    private async Task PrepareActivationAsync(NodeReference local, CancellationToken cancellationToken)
    {
        using var work = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, safetyToken);
        using var renewals = CancellationTokenSource.CreateLinkedTokenSource(work.Token);
        var heartbeat = RenewWhileJoiningAsync(work, renewals.Token);
        try
        {
            work.Token.ThrowIfCancellationRequested();
            await RetryAsync(
                token => ValidateConnectivityAsync(local, runtime.Cluster.Membership, token),
                "validate two-way connectivity",
                work.Token).ConfigureAwait(false);
            work.Token.ThrowIfCancellationRequested();
            await recovery.RecoverAsync(new ClusterRecoveryContext(local, membership.Current), work.Token).ConfigureAwait(false);
        }
        finally
        {
            // Neither activation nor rollback can overtake a pending renewal.
            try { await renewals.CancelAsync().ConfigureAwait(false); }
            finally { await heartbeat.ConfigureAwait(false); }
        }
        work.Token.ThrowIfCancellationRequested();
    }

    private async Task RenewWhileJoiningAsync(CancellationTokenSource work, CancellationToken token)
    {
        try
        {
            var period = TimeSpan.FromSeconds(runtime.Cluster.Membership.IAmAliveSeconds);
            while (true)
            {
                await Task.Delay(period, timeProvider, token).ConfigureAwait(false);
                await RetryAsync(
                    ct => ObserveTableOperationAsync("heartbeat", () => manager.UpdateIAmAliveAsync(ct)),
                    "renew joining membership",
                    token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch
        {
            // A replacement or other terminal failure must interrupt a blocked
            // recovery participant. The startup owner joins both before returning.
            try { await work.CancelAsync().ConfigureAwait(false); }
            catch (AggregateException error)
            {
                DiagnosticSink.Write(() => logger.LogWarning(error, "Joining cancellation callback failed."));
            }
            throw;
        }
    }
}
