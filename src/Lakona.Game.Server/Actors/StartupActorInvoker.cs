using Lakona.Game.Cluster;
using Lakona.Game.Server.Hotfix;
using Lakona.Game.Server.Hotfix.Abstractions;
using Microsoft.Extensions.Logging;

namespace Lakona.Game.Server.Actors;

internal sealed class StartupActorInvoker(
    IHotfixRuntimeAccessor hotfixRuntime,
    ClusterCapabilityIndex? capabilityIndex,
    LocalActorNodeIdentity localNode,
    IRemoteActorInvoker remote,
    RemoteActorOptions remoteOptions,
    ILogger<StartupActorInvoker>? logger = null,
    IStartupActorAffinityDirectory? affinityDirectory = null,
    IActorDirectory? actorDirectory = null,
    IClusterMembership? membership = null,
    TimeProvider? timeProvider = null) : IStartupActorInvoker
{
    private readonly TimeProvider clock = timeProvider ?? TimeProvider.System;

    public async ValueTask CallAsync<TActor, TKey, TRequest>(TKey key, string actorName, string methodName, ulong remoteMethodId, TRequest request, Func<ActorId, TRequest, CancellationToken, ValueTask> invokeLocal, CancellationToken cancellationToken = default) where TActor : class, IActor
    {
        ArgumentNullException.ThrowIfNull(invokeLocal);
        var excluded = new HashSet<NodeId>();
        int? remainingAttempts = null;
        RemoteActorInvocation? previous = null;
        while (true)
        {
            var selection = await SelectForAttemptAsync<TActor, TKey>(key, actorName, excluded, previous, cancellationToken).ConfigureAwait(false);
            var target = selection.Target;
            remainingAttempts ??= selection.CandidateCount;
            if (IsLocal(target))
            {
                try { await invokeLocal(target.ActorId, request, cancellationToken).ConfigureAwait(false); return; }
                catch (ActorNotFoundException exception) when (exception.DefinitelyNotExecuted) { ExcludeOrThrow<TActor>(target, excluded, ref remainingAttempts); continue; }
            }

            previous = CreateInvocation(target, actorName, methodName, remoteMethodId, request,
                previous?.Deadline ?? clock.GetUtcNow().Add(remoteOptions.DefaultTimeout));
            var result = await remote.AskAsync(previous, cancellationToken).ConfigureAwait(false);
            if (result.Status == RemoteActorStatus.Replied) return;
            if (result.RetrySafety == RemoteActorRetrySafety.DefinitelyNotExecuted) { LogExcluded<TActor>(target, result); ExcludeOrThrow<TActor>(target, excluded, ref remainingAttempts); continue; }
            RemoteActorCall.EnsureReplied(result, target.ActorId, actorName, methodName, target.Node);
        }
    }

    public async ValueTask<TResult> CallAsync<TActor, TKey, TRequest, TResult>(TKey key, string actorName, string methodName, ulong remoteMethodId, TRequest request, Func<ActorId, TRequest, CancellationToken, ValueTask<TResult>> invokeLocal, CancellationToken cancellationToken = default) where TActor : class, IActor
    {
        ArgumentNullException.ThrowIfNull(invokeLocal);
        var excluded = new HashSet<NodeId>();
        int? remainingAttempts = null;
        RemoteActorInvocation? previous = null;
        while (true)
        {
            var selection = await SelectForAttemptAsync<TActor, TKey>(key, actorName, excluded, previous, cancellationToken).ConfigureAwait(false);
            var target = selection.Target;
            remainingAttempts ??= selection.CandidateCount;
            if (IsLocal(target))
            {
                try { return await invokeLocal(target.ActorId, request, cancellationToken).ConfigureAwait(false); }
                catch (ActorNotFoundException exception) when (exception.DefinitelyNotExecuted) { ExcludeOrThrow<TActor>(target, excluded, ref remainingAttempts); continue; }
            }

            previous = CreateInvocation<TRequest, TResult>(target, actorName, methodName, remoteMethodId, request,
                previous?.Deadline ?? clock.GetUtcNow().Add(remoteOptions.DefaultTimeout));
            var result = await remote.AskAsync(previous, cancellationToken).ConfigureAwait(false);
            if (result.Status == RemoteActorStatus.Replied)
                return RemoteActorCall.GetReply<TResult>(result, target.ActorId, actorName, methodName, target.Node);
            if (result.RetrySafety == RemoteActorRetrySafety.DefinitelyNotExecuted) { LogExcluded<TActor>(target, result); ExcludeOrThrow<TActor>(target, excluded, ref remainingAttempts); continue; }
            RemoteActorCall.EnsureReplied(result, target.ActorId, actorName, methodName, target.Node);
        }
    }

    public async ValueTask PostAsync<TActor, TKey, TRequest>(TKey key, string actorName, string methodName, ulong remoteMethodId, TRequest request, Func<ActorId, TRequest, CancellationToken, ValueTask<ActorTellResult>> invokeLocal, CancellationToken cancellationToken = default) where TActor : class, IActor
    {
        ArgumentNullException.ThrowIfNull(invokeLocal);
        var excluded = new HashSet<NodeId>();
        int? remainingAttempts = null;
        RemoteActorInvocation? previous = null;
        while (true)
        {
            var selection = await SelectForAttemptAsync<TActor, TKey>(key, actorName, excluded, previous, cancellationToken).ConfigureAwait(false);
            var target = selection.Target;
            remainingAttempts ??= selection.CandidateCount;
            if (IsLocal(target))
            {
                var result = await invokeLocal(target.ActorId, request, cancellationToken).ConfigureAwait(false);
                if (result == ActorTellResult.Accepted) return;
                if (result == ActorTellResult.ActorNotFound) { ExcludeOrThrow<TActor>(target, excluded, ref remainingAttempts); continue; }
                throw new InvalidOperationException($"Startup Actor post was not accepted: {result}.");
            }

            previous = CreateInvocation(target, actorName, methodName, remoteMethodId, request,
                previous?.Deadline ?? clock.GetUtcNow().Add(remoteOptions.DefaultTimeout));
            var remoteResult = await remote.TellAsync(previous, cancellationToken).ConfigureAwait(false);
            if (remoteResult.Status == RemoteActorStatus.Accepted) return;
            if (remoteResult.RetrySafety == RemoteActorRetrySafety.DefinitelyNotExecuted) { LogExcluded<TActor>(target, remoteResult); ExcludeOrThrow<TActor>(target, excluded, ref remainingAttempts); continue; }
            RemoteActorCall.EnsureAccepted(remoteResult, target.ActorId, actorName, methodName, target.Node);
        }
    }

    private async ValueTask<(StartupActorTarget Target, int CandidateCount)> SelectForAttemptAsync<TActor, TKey>(
        TKey key, string actorName, HashSet<NodeId> excluded, RemoteActorInvocation? previous,
        CancellationToken cancellationToken) where TActor : class, IActor
    {
        // Initial selection may be entirely local. Only a remote attempt starts
        // the remote budget. All later selections are part of that attempt.
        if (previous is null)
            return await SelectAsync<TActor, TKey>(key, actorName, excluded, cancellationToken).ConfigureAwait(false);

        cancellationToken.ThrowIfCancellationRequested();
        await using var lifetime = ClusterInvocationLifetime.FromDeadline(previous.Deadline, clock, cancellationToken, logger);
        if (lifetime is null) throw Expired();
        try
        {
            var selected = await SelectAsync<TActor, TKey>(key, actorName, excluded, lifetime.Token).ConfigureAwait(false);
            lifetime.Deadline.ThrowIfExpired(lifetime.Token);
            return selected;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && lifetime.IsExpired)
        {
            throw Expired();
        }

        ActorCallTimeoutException Expired() => new(previous.ActorId, actorName, previous.MethodName,
            "Startup Actor invocation deadline expired during reselection.", previous.Node);
    }

    private bool IsLocal(StartupActorTarget target)
    {
        if (target.Activation is { } replica)
            return localNode.IsLocalTarget(replica.OwnerReference);
        if (target.Node != localNode.NodeId) return false;

        // Standalone Actor hosting has no membership or physical claim.
        if (membership is not null) localNode.RequireMember(membership.Current);
        return true;
    }

    private async ValueTask<(StartupActorTarget Target, int CandidateCount)> SelectAsync<TActor, TKey>(TKey key, string actorName, HashSet<NodeId> excluded, CancellationToken cancellationToken) where TActor : class, IActor
    {
        var registeredActorName = ActorNameResolver.Resolve(typeof(TActor));
        if (!string.Equals(actorName, registeredActorName, StringComparison.Ordinal))
            throw new StartupActorSelectionException(typeof(TActor), $"Startup Actor name '{actorName}' does not match registered actor name '{registeredActorName}'.");
        using var lease = hotfixRuntime.AcquireCurrent();
        var snapshot = lease.Snapshot;
        var declarations = snapshot.ActorStartups.Where(static declaration => declaration.ActorType == typeof(TActor)).ToArray();
        if (declarations.Length != 1 || declarations[0].KeyType != typeof(TKey))
            throw new StartupActorSelectionException(typeof(TActor), $"Startup Actor registration for '{typeof(TActor).FullName}' does not use key type '{typeof(TKey).FullName}'.");

        var policy = StartupActorIdentity.CreatePolicyHash(typeof(TActor), typeof(TKey));
        var candidates = capabilityIndex is null
            ? [new StartupActorCandidate(localNode.NodeId.Value, new Dictionary<string, string>())]
            : capabilityIndex.FindReadyStartupActors(actorName, policy)
                .Where(record => !excluded.Contains(record.Node))
                .Select(static record => new StartupActorCandidate(record.Node.Value, record.Startup.Metadata))
                .ToArray();
        if (candidates.Length == 0) throw new StartupActorUnavailableException(typeof(TActor));

        if (affinityDirectory is not null && actorDirectory is not null && membership is not null)
        {
            return await SelectStickyAsync<TActor, TKey>(
                key,
                actorName,
                declarations[0],
                candidates,
                affinityDirectory,
                actorDirectory,
                membership,
                policy,
                cancellationToken).ConfigureAwait(false);
        }

        StartupActorCandidate selected;
        try { selected = ((Func<StartupActorSelectionContext<TKey>, StartupActorCandidate>)declarations[0].Selector!)(new StartupActorSelectionContext<TKey>(candidates, key)); }
        catch (Exception exception) when (exception is not StartupActorSelectionException) { throw new StartupActorSelectionException(typeof(TActor), $"Startup Actor selector for '{typeof(TActor).FullName}' failed.", exception); }
        if (selected is null || !candidates.Any(candidate => ReferenceEquals(candidate, selected)))
            throw new StartupActorSelectionException(typeof(TActor), $"Startup Actor selector for '{typeof(TActor).FullName}' returned a candidate that was not offered.");
        var node = new NodeId(selected.NodeId);
        return (new StartupActorTarget(StartupActorIdentity.CreateReplicaId(actorName, node), node), candidates.Length);
    }

    private static async ValueTask<(StartupActorTarget Target, int CandidateCount)> SelectStickyAsync<TActor, TKey>(
        TKey key,
        string actorName,
        ActorStartupDeclaration declaration,
        IReadOnlyList<StartupActorCandidate> candidates,
        IStartupActorAffinityDirectory affinityDirectory,
        IActorDirectory actorDirectory,
        IClusterMembership membership,
        string policyHash,
        CancellationToken cancellationToken)
        where TActor : class, IActor
    {
        var affinityId = StartupActorIdentity.CreateAffinityId(actorName, policyHash, key);
        var existing = await affinityDirectory.LookupAsync(affinityId, cancellationToken)
            .ConfigureAwait(false);
        if (existing is not null && membership.Current.TryGetMember(existing.Target, out var existingMember))
        {
            if (!StartupActorIdentity.CanServe(existingMember, actorName, policyHash))
                throw new StartupActorUnavailableException(typeof(TActor));

            if (existing.Pending)
            {
                // Pending identifies the one target that may finish retention.
                // It never authorizes dispatch on its own.
                var confirmed = await affinityDirectory.BindAsync(
                    affinityId, existing.Target, actorName, policyHash, cancellationToken).ConfigureAwait(false);
                if (confirmed != (existing with { Pending = false }))
                    throw new ActorDirectoryUnavailableException("Startup affinity changed during retention.");
                existing = confirmed;
            }

            return await ToStickyTargetAsync<TActor>(
                actorName, policyHash, existing, candidates, actorDirectory, membership, cancellationToken).ConfigureAwait(false);
        }

        StartupActorCandidate selected;
        try
        {
            selected = ((Func<StartupActorSelectionContext<TKey>, StartupActorCandidate>)declaration.Selector!)(
                new StartupActorSelectionContext<TKey>(candidates, key));
        }
        catch (Exception exception) when (exception is not StartupActorSelectionException)
        {
            throw new StartupActorSelectionException(
                typeof(TActor),
                $"Startup Actor selector for '{typeof(TActor).FullName}' failed.",
                exception);
        }

        if (selected is null || !candidates.Any(candidate => ReferenceEquals(candidate, selected)))
        {
            throw new StartupActorSelectionException(
                typeof(TActor),
                $"Startup Actor selector for '{typeof(TActor).FullName}' returned a candidate that was not offered.");
        }

        var owner = membership.Current.Members.SingleOrDefault(member =>
            string.Equals(member.Reference.Node.Value, selected.NodeId, StringComparison.Ordinal)
            && StartupActorIdentity.CanServe(member, actorName, policyHash));
        if (owner is null)
        {
            throw new StartupActorUnavailableException(typeof(TActor));
        }

        var acquired = await affinityDirectory.BindAsync(
            affinityId,
            owner.Reference,
            actorName,
            policyHash,
            cancellationToken).ConfigureAwait(false);
        return await ToStickyTargetAsync<TActor>(
            actorName, policyHash, acquired, candidates, actorDirectory, membership, cancellationToken).ConfigureAwait(false);
    }

    private static async ValueTask<(StartupActorTarget Target, int CandidateCount)> ToStickyTargetAsync<TActor>(
        string actorName,
        string policyHash,
        StartupActorAffinityRecord affinity,
        IReadOnlyList<StartupActorCandidate> candidates,
        IActorDirectory actorDirectory,
        IClusterMembership membership,
        CancellationToken cancellationToken)
        where TActor : class, IActor
    {
        if (affinity.Pending || affinity.Generation <= 0)
            throw new ActorDirectoryUnavailableException("Startup affinity is not confirmed.");
        var affinityTarget = affinity.Target;
        var candidate = candidates.SingleOrDefault(item =>
            string.Equals(item.NodeId, affinityTarget.Node.Value, StringComparison.Ordinal));
        if (candidate is null)
        {
            throw new StartupActorUnavailableException(typeof(TActor));
        }

        var node = affinityTarget.Node;
        var replicaId = StartupActorIdentity.CreateReplicaId(actorName, node);
        // Only the replica lifecycle can acquire a claim. A stale descriptor
        // during destroy/recreate must not leave a caller-created activation.
        var replicaActivation = await actorDirectory.ResolveAsync(replicaId, cancellationToken).ConfigureAwait(false);
        if (replicaActivation?.ActorId != replicaId || replicaActivation.OwnerReference != affinityTarget
            || !membership.Current.TryGetMember(affinityTarget, out var current)
            || !StartupActorIdentity.CanServe(current, actorName, policyHash))
        {
            throw new StartupActorUnavailableException(typeof(TActor));
        }

        return (
            new StartupActorTarget(
                replicaId,
                node,
                replicaActivation),
            candidates.Count);
    }

    private static void ExcludeOrThrow<TActor>(StartupActorTarget target, HashSet<NodeId> excluded, ref int? remainingAttempts)
    {
        excluded.Add(target.Node);
        remainingAttempts--;
        if (remainingAttempts <= 0) throw new StartupActorUnavailableException(typeof(TActor));
    }

    private void LogExcluded<TActor>(StartupActorTarget target, RemoteActorInvocationResult result)
    {
        logger?.LogWarning(
            "Startup Actor attempt for {ActorType} on {NodeId} was definitely not executed ({Status}): {Error}",
            typeof(TActor).FullName,
            target.Node.Value,
            result.Status,
            result.Message);
    }

    private static RemoteActorInvocation CreateInvocation<TRequest>(StartupActorTarget target, string actorName, string methodName, ulong remoteMethodId, TRequest request, DateTimeOffset deadline)
    {
        return RemoteActorInvocation.Create(
            target.Node,
            target.ActorId,
            actorName,
            methodName,
            remoteMethodId,
            request,
            deadline,
            target.Activation?.OwnerReference,
            target.Activation?.ActivationId);
    }

    private static RemoteActorInvocation CreateInvocation<TRequest, TResult>(
        StartupActorTarget target,
        string actorName,
        string methodName,
        ulong remoteMethodId,
        TRequest request,
        DateTimeOffset deadline)
    {
        return RemoteActorInvocation.Create<TRequest, TResult>(
            target.Node,
            target.ActorId,
            actorName,
            methodName,
            remoteMethodId,
            request,
            deadline,
            target.Activation?.OwnerReference,
            target.Activation?.ActivationId);
    }
}
