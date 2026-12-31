using System;
using System.Threading.Tasks;

namespace Lakona.Game.Cluster.Rpc;

internal static class ClusterConnectionCleanup
{
    internal const string FailureKey = "Lakona.ClusterConnectionCleanupFailure";

    public static async ValueTask AfterFailureAsync(IAsyncDisposable owner, Exception primary)
    {
        try
        {
            await owner.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception cleanupFailure)
        {
            // Keep the original type, stack and cancellation semantics even if a
            // third-party exception does not support attaching diagnostics.
            try { primary.Data[FailureKey] = cleanupFailure; }
            catch (Exception) { }
        }
    }
}
