using System.Diagnostics;
using Lakona.Game.Server.Actors;

namespace Lakona.Game.Cluster.Actors;

internal enum ActorDirectoryOperationStatus
{
    Applied,
    ConditionFailed,
    RefreshRequired,
    Unavailable
}

internal sealed record ActorDirectoryOperationResult(
    ActorDirectoryOperationStatus Status,
    MembershipViewId View,
    ActorDirectoryRecord? Record);

internal sealed class ActorDirectoryPartition
{
    private readonly object gate = new();
    private readonly DistributedActorDirectory owner;
    private readonly Dictionary<ActorId, ActorDirectoryRecord> records = [];
    private readonly List<RangeLock> rangeLocks = [];
    private readonly List<RetainedSnapshot> retainedSnapshots = [];
    private readonly Dictionary<MembershipViewId, Task> snapshotReadiness = [];
    private Task transitionTail = Task.CompletedTask;
    private PreparedTransition? activeTransition;
    private PreparedTransition? pendingTransition;
    private bool workerRunning;
    private bool previousSucceeded = true;
    private ActorDirectoryRing? currentRing;
    private ActorDirectoryRange currentRange = ActorDirectoryRange.Empty;
    private Exception? currentFailure;
    private MembershipViewId failureView;

    public ActorDirectoryPartition(
        ActorDirectoryPartitionId id,
        DistributedActorDirectory owner)
    {
        Id = id;
        this.owner = owner ?? throw new ArgumentNullException(nameof(owner));
    }

    public ActorDirectoryPartitionId Id { get; }

    public PreparedTransition PrepareTransition(
        ActorDirectoryRing? previous,
        ActorDirectoryRing current)
    {
        ArgumentNullException.ThrowIfNull(current);
        lock (gate)
        {
            var oldRange = previous?.GetRange(Id) ?? ActorDirectoryRange.Empty;
            var newRange = current.GetRange(Id);
            var removed = oldRange.Difference(newRange);
            var added = newRange.Difference(oldRange);
            var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseReady = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var retainedReady = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var predecessorSucceeded = activeTransition?.Completion.Task.IsCompletedSuccessfully == true
                ? activeTransition.Completion.Task.Result : previousSucceeded;
            var recover = !predecessorSucceeded
                || activeTransition?.Completion.Task.IsCompleted == false || pendingTransition is not null;
            if (pendingTransition is { } superseded)
            {
                CompleteTransition(superseded, false);
                superseded.Cancellation.Dispose();
            }
            var transition = new PreparedTransition(
                this,
                recover,
                previous,
                current,
                removed,
                added,
                completion,
                releaseReady,
                retainedReady);
            pendingTransition = transition;
            if (previous is not null
                && current.View.Value == previous.View.Value + 1
                && removed.Count != 0)
                snapshotReadiness[previous.View] = releaseReady.Task;
            foreach (var range in removed)
                rangeLocks.Add(new RangeLock(range, current.View, completion.Task));
            foreach (var range in added)
                rangeLocks.Add(new RangeLock(range, current.View, completion.Task));
            foreach (var range in oldRange.Intersections(newRange))
                rangeLocks.Add(new RangeLock(range, current.View, retainedReady.Task));

            currentRing = current;
            currentRange = newRange;
            PruneSnapshotPartners(current);
            return transition;
        }
    }

    internal Task TransitionCompletion
    {
        get { lock (gate) return transitionTail; }
    }

    private void StartTransitions()
    {
        TaskCompletionSource completion;
        lock (gate)
        {
            // The worker may already have picked up the prepared view before its
            // Start notification arrives. Only newer pending work supersedes it.
            if (pendingTransition is null) return;
            // Cancellation callbacks may need the partition gate. CancelAsync signals
            // cancellation immediately without running those callbacks under this lock.
            if (activeTransition is { } active)
                active.CancellationCompletion ??= active.Cancellation.CancelAsync();
            if (workerRunning) return;
            workerRunning = true;
            completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
            transitionTail = completion.Task;
        }
        _ = RunTransitionsAsync(completion);
    }

    private async Task RunTransitionsAsync(TaskCompletionSource completion)
    {
        while (true)
        {
            PreparedTransition transition;
            lock (gate)
            {
                if (pendingTransition is null)
                {
                    workerRunning = false;
                    completion.TrySetResult();
                    return;
                }
                transition = pendingTransition;
                pendingTransition = null;
                activeTransition = transition;
            }

            await RunTransitionAsync(transition).ConfigureAwait(false);
            Task? cancellation;
            lock (gate)
            {
                cancellation = transition.CancellationCompletion;
                activeTransition = null;
                previousSucceeded = transition.Completion.Task.Result;
            }
            try
            {
                if (cancellation is not null) await cancellation.ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                owner.LogCancellationFailure(exception);
            }
            finally { transition.Cancellation.Dispose(); }
        }
    }

    public async ValueTask<ActorDirectoryOperationResult> LookupAsync(
        ActorId actorId,
        MembershipViewId requestView,
        CancellationToken cancellationToken)
    {
        while (true)
        {
            var ring = await WaitForOwnershipAsync(actorId, requestView, cancellationToken)
                .ConfigureAwait(false);
            lock (gate)
            {
                if (!CanCommitOperation(actorId, requestView, ring)) continue;
                ThrowIfFailed(ring);
                if (ring.GetOwner(actorId) != Id)
                    return new(ActorDirectoryOperationStatus.RefreshRequired, ring.View, null);
                records.TryGetValue(actorId, out var record);
                if (record is not null && !IsActiveHost(record, ring))
                {
                    records.Remove(actorId);
                    record = null;
                }

                return new(ActorDirectoryOperationStatus.Applied, ring.View, record);
            }
        }
    }

    public async ValueTask<ActorDirectoryOperationResult> AcquireAsync(
        ActorId actorId,
        NodeReference proposedOwner,
        ActorActivationId proposedActivation,
        MembershipViewId requestView,
        CancellationToken cancellationToken)
    {
        while (true)
        {
            var ring = await WaitForOwnershipAsync(actorId, requestView, cancellationToken)
                .ConfigureAwait(false);
            lock (gate)
            {
                if (!CanCommitOperation(actorId, requestView, ring)) continue;
                ThrowIfFailed(ring);
                if (ring.GetOwner(actorId) != Id)
                    return new(ActorDirectoryOperationStatus.RefreshRequired, ring.View, null);
                if (!IsActiveMember(proposedOwner, ring))
                    return new(ActorDirectoryOperationStatus.RefreshRequired, ring.View, null);

                if (records.TryGetValue(actorId, out var existing) && IsActiveHost(existing, ring))
                    return new(ActorDirectoryOperationStatus.ConditionFailed, ring.View, existing);

                var record = new ActorDirectoryRecord(
                    actorId,
                    proposedOwner,
                    proposedActivation,
                    DateTimeOffset.UtcNow);
                records[actorId] = record;
                return new(ActorDirectoryOperationStatus.Applied, ring.View, record);
            }
        }
    }

    public async ValueTask<ActorDirectoryOperationResult> ReleaseAsync(
        ActorId actorId,
        NodeReference expectedOwner,
        ActorActivationId expectedActivation,
        MembershipViewId requestView,
        CancellationToken cancellationToken)
    {
        while (true)
        {
            var ring = await WaitForOwnershipAsync(actorId, requestView, cancellationToken)
                .ConfigureAwait(false);
            lock (gate)
            {
                if (!CanCommitOperation(actorId, requestView, ring)) continue;
                ThrowIfFailed(ring);
                // Membership can become empty after the RPC handler selected
                // this partition but before its range lock has drained.
                if (ring.IsEmpty || ring.GetOwner(actorId) != Id)
                    return new(ActorDirectoryOperationStatus.RefreshRequired, ring.View, null);
                if (!records.TryGetValue(actorId, out var existing))
                    return new(ActorDirectoryOperationStatus.Applied, ring.View, null);
                if (existing.OwnerReference != expectedOwner || existing.ActivationId != expectedActivation)
                    return new(ActorDirectoryOperationStatus.ConditionFailed, ring.View, existing);

                records.Remove(actorId);
                return new(ActorDirectoryOperationStatus.Applied, ring.View, null);
            }
        }
    }

    public async ValueTask<IReadOnlyList<ActorDirectoryRecord>?> GetSnapshotAsync(
        MembershipViewId requestView,
        MembershipViewId snapshotView,
        ActorDirectoryRange range,
        CancellationToken cancellationToken)
    {
        await owner.EnsureViewAsync(requestView, cancellationToken).ConfigureAwait(false);
        Task? wait;
        lock (gate)
        {
            var available = retainedSnapshots.FirstOrDefault(value => value.View == snapshotView);
            if (available is not null)
                return available.Records
                    .Where(record => range.Contains(record.ActorId))
                    .OrderBy(static record => record.ActorId.Value, StringComparer.Ordinal)
                    .ToArray();
            snapshotReadiness.TryGetValue(snapshotView, out wait);
        }

        if (wait is null) return null;
        await wait.WaitAsync(cancellationToken).ConfigureAwait(false);

        lock (gate)
        {
            var snapshot = retainedSnapshots.FirstOrDefault(value => value.View == snapshotView);
            if (snapshot is null) return null;
            return snapshot.Records
                .Where(record => range.Contains(record.ActorId))
                .OrderBy(static record => record.ActorId.Value, StringComparer.Ordinal)
                .ToArray();
        }
    }

    public bool AcknowledgeSnapshot(
        MembershipViewId snapshotView,
        ActorDirectoryPartitionId receiver)
    {
        lock (gate)
        {
            if (owner.StoppingToken.IsCancellationRequested) return false;
            for (var index = retainedSnapshots.Count - 1; index >= 0; index--)
            {
                var snapshot = retainedSnapshots[index];
                if (snapshot.View != snapshotView) continue;
                snapshot.TransferPartners.Remove(receiver);
                if (snapshot.TransferPartners.Count == 0)
                {
                    retainedSnapshots.RemoveAt(index);
                    snapshotReadiness.Remove(snapshot.View);
                }
            }
            // A repeated acknowledgement for an already pruned snapshot is a no-op.
            return true;
        }
    }

    private async ValueTask<ActorDirectoryRing> WaitForOwnershipAsync(
        ActorId actorId,
        MembershipViewId requestView,
        CancellationToken cancellationToken)
    {
        while (true)
        {
            await owner.EnsureViewAsync(requestView, cancellationToken).ConfigureAwait(false);
            ActorDirectoryRing ring;
            Task[] waits;
            Exception? failure;
            var hash = ActorDirectoryRing.Hash(actorId);
            lock (gate)
            {
                ring = currentRing ?? throw new ActorDirectoryUnavailableException(
                    "Actor Directory has not observed Membership yet.");
                var waitView = ring.View.CompareTo(requestView) > 0 ? ring.View : requestView;
                waits = rangeLocks
                    .Where(value => value.View.CompareTo(waitView) <= 0 && value.Range.Contains(hash))
                    .Select(static value => value.Completion)
                    .Distinct()
                    .ToArray();
                failure = failureView == ring.View ? currentFailure : null;
            }

            if (waits.Length > 0)
            {
                await Task.WhenAll(waits).WaitAsync(cancellationToken).ConfigureAwait(false);
                continue;
            }

            if (failure is not null)
                throw new ActorDirectoryUnavailableException(
                    $"Actor Directory range is unavailable in Membership view '{ring.View.Value}'.",
                    failure);

            lock (gate)
            {
                if (ReferenceEquals(ring, currentRing)) return ring;
            }
        }
    }

    private async Task RunTransitionAsync(PreparedTransition transition)
    {
        var started = Stopwatch.GetTimestamp();
        var succeeded = false;
        var mode = "handoff";
        using var activity = ClusterDiagnostics.StartActivity("cluster.actor_directory.transition");
        try
        {
            transition.Cancellation.Token.ThrowIfCancellationRequested();
            var predecessorSucceeded = !transition.Recover;
            if (predecessorSucceeded) ReleaseRetainedRanges(transition);

            // Coalescing can skip several intermediate owners. Remove all records
            // outside the latest range, not only the last view's delta.
            if (!predecessorSucceeded)
            {
                lock (gate)
                {
                    EnsureCurrent(transition.Current, transition.Cancellation.Token);
                    foreach (var actor in records.Keys.Where(actor => !currentRange.Contains(actor)).ToArray())
                        records.Remove(actor);
                }
            }
            foreach (var range in transition.Removed)
                ReleaseRange(transition, range, predecessorSucceeded);
            transition.ReleaseReady.TrySetResult();

            if (!predecessorSucceeded)
            {
                mode = "recovery";
                var ownedRange = transition.Current.GetRange(Id);
                if (!ownedRange.IsEmpty)
                {
                    var recovered = await owner.RecoverRangeAsync(
                            transition.Current,
                            ownedRange,
                            transition.Cancellation.Token)
                        .ConfigureAwait(false);
                    ApplyRange(transition.Current, ownedRange, recovered, transition.Cancellation.Token);
                }

                foreach (var range in transition.Added)
                {
                    await owner.AcknowledgeRangeAsync(
                            transition.Previous,
                            transition.Current,
                            Id,
                            range,
                            transition.Cancellation.Token)
                        .ConfigureAwait(false);
                }
            }
            else
            {
                foreach (var range in transition.Added)
                {
                    IReadOnlyList<ActorDirectoryRecord> incoming;
                    var contiguous = transition.Previous is not null
                        && transition.Current.View.Value == transition.Previous.View.Value + 1;
                    if (contiguous)
                    {
                        incoming = await owner.TransferRangeAsync(
                                transition.Previous!,
                                transition.Current,
                                range,
                                transition.Cancellation.Token)
                            .ConfigureAwait(false);
                    }
                    else
                    {
                        mode = "recovery";
                        incoming = await owner.RecoverRangeAsync(
                                transition.Current,
                                range,
                                transition.Cancellation.Token)
                            .ConfigureAwait(false);
                    }

                    ApplyRange(transition.Current, range, incoming, transition.Cancellation.Token);
                    await owner.AcknowledgeRangeAsync(
                            transition.Previous,
                            transition.Current,
                            Id,
                            range,
                            transition.Cancellation.Token)
                        .ConfigureAwait(false);
                }
            }

            lock (gate)
            {
                EnsureCurrent(transition.Current, transition.Cancellation.Token);
                if (currentRing?.View == transition.Current.View)
                {
                    currentFailure = null;
                    failureView = default;
                }
            }
            activity.SetTag("lakona.game.cluster.outcome", "success");
            activity.SetTag("lakona.game.cluster.actor_directory.mode", mode);
            ClusterDiagnostics.RecordActorDirectoryTransition(
                "success",
                mode,
                Stopwatch.GetElapsedTime(started));
            succeeded = true;
        }
        catch (OperationCanceledException exception)
        {
            activity.SetTag("lakona.game.cluster.outcome", "cancelled");
            activity.SetTag("lakona.game.cluster.actor_directory.mode", mode);
            ClusterDiagnostics.RecordActorDirectoryTransition(
                "cancelled",
                mode,
                Stopwatch.GetElapsedTime(started));
            lock (gate)
            {
                if (currentRing?.View == transition.Current.View)
                {
                    currentFailure = exception;
                    failureView = transition.Current.View;
                }
            }
        }
        catch (Exception exception)
        {
            activity.SetTag("lakona.game.cluster.outcome", "failure");
            activity.SetTag("lakona.game.cluster.actor_directory.mode", mode);
            ClusterDiagnostics.RecordActorDirectoryTransition(
                "failure",
                mode,
                Stopwatch.GetElapsedTime(started));
            ClusterDiagnostics.RecordActorDirectoryFailure(ActorDirectoryFailureReason.Unavailable);
            lock (gate)
            {
                if (currentRing?.View == transition.Current.View)
                {
                    currentFailure = exception;
                    failureView = transition.Current.View;
                }
            }
        }
        finally
        {
            lock (gate) CompleteTransition(transition, succeeded);
        }
    }

    private void CompleteTransition(PreparedTransition transition, bool succeeded)
    {
        transition.ReleaseReady.TrySetResult();
        ReleaseRetainedRanges(transition);
        rangeLocks.RemoveAll(value => ReferenceEquals(value.Completion, transition.Completion.Task));
        transition.Completion.TrySetResult(succeeded);
    }

    private void ReleaseRetainedRanges(PreparedTransition transition)
    {
        lock (gate)
        {
            rangeLocks.RemoveAll(value =>
                ReferenceEquals(value.Completion, transition.RetainedReady.Task));
            transition.RetainedReady.TrySetResult();
        }
    }

    private void ReleaseRange(
        PreparedTransition transition,
        ActorDirectoryRange range,
        bool retainSnapshot)
    {
        lock (gate)
        {
            EnsureCurrent(transition.Current, transition.Cancellation.Token);
            var removed = records.Values.Where(record => range.Contains(record.ActorId)).ToArray();
            foreach (var record in removed) records.Remove(record.ActorId);

            if (!retainSnapshot
                || transition.Previous is null
                || transition.Current.View.Value != transition.Previous.View.Value + 1)
                return;

            var partners = transition.Current.GetIntersectingPartitions(range)
                .Select(static value => value.Partition)
                .Where(partition => partition != Id)
                .ToHashSet();
            if (partners.Count == 0) return;

            var existing = retainedSnapshots.FirstOrDefault(value => value.View == transition.Previous.View);
            if (existing is null)
            {
                retainedSnapshots.Add(new RetainedSnapshot(
                    transition.Previous.View,
                    removed.ToList(),
                    partners));
            }
            else
            {
                foreach (var record in removed)
                {
                    if (existing.Records.All(value => value.ActorId != record.ActorId))
                        existing.Records.Add(record);
                }

                existing.TransferPartners.UnionWith(partners);
            }
        }
    }

    private void ApplyRange(
        ActorDirectoryRing ring,
        ActorDirectoryRange range,
        IReadOnlyList<ActorDirectoryRecord> incoming,
        CancellationToken cancellationToken)
    {
        lock (gate)
        {
            EnsureCurrent(ring, cancellationToken);
            foreach (var record in incoming)
            {
                if (!range.Contains(record.ActorId) || ring.GetOwner(record.ActorId) != Id) continue;
                if (records.TryGetValue(record.ActorId, out var existing)
                    && (existing.OwnerReference != record.OwnerReference
                        || existing.ActivationId != record.ActivationId))
                {
                    throw new ActorDirectoryUnavailableException(
                        $"Conflicting live activations were recovered for '{record.ActorId.Value}'.");
                }

                records[record.ActorId] = record;
            }
        }
    }

    private void EnsureCurrent(ActorDirectoryRing ring, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!ReferenceEquals(ring, currentRing))
            throw new OperationCanceledException("Actor Directory transition was superseded.");
    }

    private void PruneSnapshotPartners(ActorDirectoryRing ring)
    {
        var active = ring.Membership.Members
            .Where(static member => member.State == ClusterMemberState.Active)
            .Select(static member => member.Reference)
            .ToHashSet();
        for (var index = retainedSnapshots.Count - 1; index >= 0; index--)
        {
            if (retainedSnapshots[index].View.Value < ring.View.Value - 1)
            {
                snapshotReadiness.Remove(retainedSnapshots[index].View);
                retainedSnapshots.RemoveAt(index);
                continue;
            }

            retainedSnapshots[index].TransferPartners.RemoveWhere(partition => !active.Contains(partition.Owner));
            if (retainedSnapshots[index].TransferPartners.Count == 0)
            {
                snapshotReadiness.Remove(retainedSnapshots[index].View);
                retainedSnapshots.RemoveAt(index);
            }
        }

        foreach (var view in snapshotReadiness.Keys
                     .Where(view => view.Value < ring.View.Value - 1)
                     .ToArray())
            snapshotReadiness.Remove(view);
    }

    private static bool IsActiveHost(ActorDirectoryRecord record, ActorDirectoryRing ring) =>
        record.OwnerReference is { } owner && IsActiveMember(owner, ring);

    private bool CanCommitOperation(
        ActorId actorId,
        MembershipViewId requestView,
        ActorDirectoryRing observedRing)
    {
        if (!ReferenceEquals(observedRing, currentRing)) return false;
        var waitView = observedRing.View.CompareTo(requestView) > 0 ? observedRing.View : requestView;
        var hash = ActorDirectoryRing.Hash(actorId);
        return !rangeLocks.Any(value =>
            value.View.CompareTo(waitView) <= 0 && value.Range.Contains(hash));
    }

    private void ThrowIfFailed(ActorDirectoryRing ring)
    {
        if (failureView == ring.View && currentFailure is not null)
            throw new ActorDirectoryUnavailableException(
                $"Actor Directory range is unavailable in Membership view '{ring.View.Value}'.",
                currentFailure);
    }

    private static bool IsActiveMember(NodeReference reference, ActorDirectoryRing ring) =>
        ring.Membership.Members.Any(member =>
            member.State == ClusterMemberState.Active && member.Reference == reference);

    internal sealed class PreparedTransition
    {
        internal PreparedTransition(
            ActorDirectoryPartition partition,
            bool recover,
            ActorDirectoryRing? previous,
            ActorDirectoryRing current,
            IReadOnlyList<ActorDirectoryRange> removed,
            IReadOnlyList<ActorDirectoryRange> added,
            TaskCompletionSource<bool> completion,
            TaskCompletionSource releaseReady,
            TaskCompletionSource retainedReady)
        {
            Partition = partition;
            Recover = recover;
            Cancellation = CancellationTokenSource.CreateLinkedTokenSource(partition.owner.StoppingToken);
            Previous = previous;
            Current = current;
            Removed = removed;
            Added = added;
            Completion = completion;
            ReleaseReady = releaseReady;
            RetainedReady = retainedReady;
        }

        internal ActorDirectoryPartition Partition { get; }
        internal bool Recover { get; }
        internal CancellationTokenSource Cancellation { get; }
        internal Task? CancellationCompletion { get; set; }
        internal ActorDirectoryRing? Previous { get; }
        internal ActorDirectoryRing Current { get; }
        internal IReadOnlyList<ActorDirectoryRange> Removed { get; }
        internal IReadOnlyList<ActorDirectoryRange> Added { get; }
        internal TaskCompletionSource<bool> Completion { get; }
        internal TaskCompletionSource ReleaseReady { get; }
        internal TaskCompletionSource RetainedReady { get; }

        internal void Start() => Partition.StartTransitions();
    }

    private sealed record RangeLock(
        ActorDirectoryRange Range,
        MembershipViewId View,
        Task Completion);

    private sealed record RetainedSnapshot(
        MembershipViewId View,
        List<ActorDirectoryRecord> Records,
        HashSet<ActorDirectoryPartitionId> TransferPartners);
}
