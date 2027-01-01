using Microsoft.Extensions.Logging;

namespace Lakona.Game.Server.Actors;

public sealed class RemoteActorInvoker : IRemoteActorInvoker
{
    private readonly IClusterActorTransport transport;
    private readonly TimeProvider clock;
    private readonly ILogger<RemoteActorInvoker>? logger;
    private readonly IActorDirectory? directory;
    private readonly IActorDirectoryCache? directoryCache;

    internal RemoteActorInvoker(
        IClusterActorTransport transport,
        IActorDirectory? directory = null,
        IActorDirectoryCache? directoryCache = null,
        TimeProvider? timeProvider = null,
        ILogger<RemoteActorInvoker>? logger = null)
    {
        this.transport = transport ?? throw new ArgumentNullException(nameof(transport));
        this.clock = timeProvider ?? TimeProvider.System;
        this.logger = logger;
        this.directory = directory;
        this.directoryCache = directoryCache;
    }

    public async ValueTask<RemoteActorInvocationResult> AskAsync(
        RemoteActorInvocation invocation,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(invocation);
        return await InvokeAsync(invocation, ask: true, cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask<RemoteActorInvocationResult> TellAsync(
        RemoteActorInvocation invocation,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(invocation);
        return await InvokeAsync(invocation, ask: false, cancellationToken).ConfigureAwait(false);
    }

    private async ValueTask<RemoteActorInvocationResult> InvokeAsync(
        RemoteActorInvocation invocation,
        bool ask,
        CancellationToken cancellationToken)
    {
        if (directory is null || invocation.OwnerReference is not null && invocation.ActivationId is not null)
            return ask
                ? await transport.AskAsync(invocation, cancellationToken).ConfigureAwait(false)
                : await transport.TellAsync(invocation, cancellationToken).ConfigureAwait(false);

        // Only one timer for both resolution attempts and the transport. A
        // refreshed route changes the target, never the invocation's budget.
        if (!ClusterInvocationLifetime.TryStart(invocation.Deadline, clock, cancellationToken,
                logger, out var lifetime, out var failure))
            return failure;

        await using (lifetime.ConfigureAwait(false))
        {
            RemoteActorInvocationResult? stale = null;
            while (true)
            {
                RemoteActorInvocation attached;
                try
                {
                    lifetime.Token.ThrowIfCancellationRequested();
                    attached = await AttachActivationAsync(directory, invocation, lifetime.Token).ConfigureAwait(false);
                    lifetime.Deadline.ThrowIfExpired(lifetime.Token);
                }
                catch (OperationCanceledException error) when (lifetime.IsExpired || lifetime.Token.IsCancellationRequested)
                {
                    return lifetime.ToCancellationResult(cancellationToken, error, RemoteActorRetrySafety.DefinitelyNotExecuted);
                }

                if (stale is not null && (attached.OwnerReference is null || attached.ActivationId is null))
                    return stale;
                var result = await transport.InvokeWithinLifetimeAsync(attached, ask, lifetime, cancellationToken)
                    .ConfigureAwait(false);
                if (stale is not null || !IsSafeStaleRoute(result)) return result;
                directoryCache?.Remove(invocation.ActorId);
                stale = result;
            }
        }
    }

    private static bool IsSafeStaleRoute(RemoteActorInvocationResult result) =>
        result.RetrySafety == RemoteActorRetrySafety.DefinitelyNotExecuted
        && result.Status is RemoteActorStatus.RouteNotFound
            or RemoteActorStatus.NodeUnavailable
            or RemoteActorStatus.HandlerUnavailable;

    private async ValueTask<RemoteActorInvocation> AttachActivationAsync(
        IActorDirectory directory,
        RemoteActorInvocation invocation,
        CancellationToken cancellationToken)
    {

        ActorDirectoryRecord? record = null;
        if (directoryCache is null
            || !directoryCache.TryGetRecord(invocation.ActorId, out record)
            || record is null)
        {
            record = await directory.ResolveAsync(invocation.ActorId, cancellationToken)
                .ConfigureAwait(false);
            if (record is null)
            {
                directoryCache?.Remove(invocation.ActorId);
                return invocation;
            }

            directoryCache?.Set(record);
        }

        return invocation.WithActivation(record);
    }
}
