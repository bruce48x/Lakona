namespace Lakona.Game.Server.Actors;

internal interface IClusterActorTransport
{
    // The RPC implementation also uses this budget when encoding the wire TTL.
    ValueTask<RemoteActorInvocationResult> InvokeWithinLifetimeAsync(
        RemoteActorInvocation invocation, bool ask, ClusterInvocationLifetime lifetime, CancellationToken caller) =>
        ask ? AskAsync(invocation, lifetime.Token) : TellAsync(invocation, lifetime.Token);

    ValueTask<RemoteActorInvocationResult> AskAsync(
        RemoteActorInvocation invocation,
        CancellationToken cancellationToken);

    ValueTask<RemoteActorInvocationResult> TellAsync(
        RemoteActorInvocation invocation,
        CancellationToken cancellationToken);
}
