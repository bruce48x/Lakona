using Lakona.Game.Cluster;
using Microsoft.Extensions.DependencyInjection;

namespace Lakona.Game.Testing;

/// <summary>
/// Deliberately holds one TestCluster node on its current Membership view so
/// tests can exercise deterministic view-propagation races.
/// </summary>
public sealed class LakonaTestMembershipViewControl
{
    private readonly object gate = new();
    private readonly Dictionary<string, NodeViewGate> nodes = new(StringComparer.Ordinal);

    /// <summary>Holds <paramref name="nodeId"/> on the Membership view it currently sees.</summary>
    public void Pause(string nodeId) => GetNode(nodeId).Pause();

    /// <summary>Releases a paused node so it can observe the latest committed view.</summary>
    public void Resume(string nodeId) => GetNode(nodeId).Resume();

    /// <summary>Waits until the node has a newer committed view hidden behind its pause.</summary>
    public Task WaitUntilBehindAsync(
        string nodeId,
        CancellationToken cancellationToken = default) =>
        GetNode(nodeId).WaitForWaiterArrivalCountAsync(1, cancellationToken);

    /// <summary>
    /// Returns the cumulative number of waits that reached a newer Membership view
    /// hidden by the current or most recent pause. Canceled waits remain counted,
    /// and Resume preserves the count; the next Pause resets it to zero.
    /// This is an arrival count, not the number of currently blocked waiters.
    /// </summary>
    public int GetBlockedWaiterCount(string nodeId) => GetNode(nodeId).WaiterArrivalCount;

    /// <summary>
    /// While the node is paused, waits until at least <paramref name="minimum"/>
    /// waits have reached a newer Membership view hidden by this pause, including
    /// waits that subsequently canceled. Each Pause starts the count at zero.
    /// </summary>
    public Task WaitForBlockedWaiterCountAsync(
        string nodeId,
        int minimum,
        CancellationToken cancellationToken = default) =>
        GetNode(nodeId).WaitForWaiterArrivalCountAsync(minimum, cancellationToken);

    internal void ConfigureNode(IServiceCollection services, string nodeId)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentException.ThrowIfNullOrWhiteSpace(nodeId);

        var descriptor = services.LastOrDefault(static candidate =>
            candidate.ServiceType == typeof(IClusterMembership));
        if (descriptor is null || descriptor.Lifetime != ServiceLifetime.Singleton)
        {
            throw new InvalidOperationException(
                "Lakona TestCluster requires one singleton IClusterMembership registration.");
        }

        services.Remove(descriptor);
        var nodeGate = AddNode(nodeId);
        services.AddSingleton<IClusterMembership>(provider =>
            new PausableClusterMembership(
                CreateMembership(descriptor, provider),
                nodeGate));
    }

    private NodeViewGate AddNode(string nodeId)
    {
        lock (gate)
        {
            if (nodes.TryGetValue(nodeId, out var previous)) previous.Close();
            var result = new NodeViewGate(nodeId);
            nodes[nodeId] = result;
            return result;
        }
    }

    private NodeViewGate GetNode(string nodeId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(nodeId);
        lock (gate)
        {
            return nodes.TryGetValue(nodeId, out var result)
                ? result
                : throw new KeyNotFoundException(
                    $"Lakona TestCluster does not contain Membership control for node '{nodeId}'.");
        }
    }

    private static IClusterMembership CreateMembership(
        ServiceDescriptor descriptor,
        IServiceProvider provider)
    {
        if (descriptor.ImplementationInstance is IClusterMembership instance)
        {
            return instance;
        }

        if (descriptor.ImplementationFactory is not null)
        {
            return (IClusterMembership)descriptor.ImplementationFactory(provider);
        }

        if (descriptor.ImplementationType is not null)
        {
            return (IClusterMembership)ActivatorUtilities.CreateInstance(
                provider,
                descriptor.ImplementationType);
        }

        throw new InvalidOperationException(
            "The TestCluster IClusterMembership registration cannot be decorated.");
    }

    private sealed class PausableClusterMembership(
        IClusterMembership inner,
        NodeViewGate gate) : IClusterMembership, IDisposable
    {
        public void Dispose() => gate.Close();

        public ClusterMembershipSnapshot Current => gate.GetCurrent(inner);

        public async ValueTask<ClusterMembershipSnapshot> WaitForChangeAsync(
            MembershipViewId after,
            CancellationToken cancellationToken = default)
        {
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var visible = Current;
                if (visible.View.CompareTo(after) > 0) return visible;

                var observed = await inner.WaitForChangeAsync(after, cancellationToken)
                    .ConfigureAwait(false);
                // A pause may have started (or been replaced) during the wait.
                var resume = gate.PublishOrBlock(observed, after, out visible);
                if (resume is null) return visible;
                await resume.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private sealed class NodeViewGate(string nodeId)
    {
        private readonly object gate = new();
        private ClusterMembershipSnapshot? visible;
        private PauseRound? round;
        private bool closed;

        internal int WaiterArrivalCount
        {
            get { lock (gate) return round?.Arrivals ?? 0; }
        }

        internal void Pause()
        {
            lock (gate)
            {
                ObjectDisposedException.ThrowIf(closed, this);
                if (round is { Active: true })
                    throw new InvalidOperationException(
                        $"Membership view observation is already paused for node '{nodeId}'.");
                if (visible is null)
                    throw new InvalidOperationException(
                        $"Membership view control for node '{nodeId}' has not initialized.");
                round = new PauseRound();
            }
        }

        internal void Resume()
        {
            lock (gate)
            {
                var current = GetActiveRound();
                current.Resumed.TrySetResult();
                current.Changed.TrySetResult();
            }
        }

        internal void Close()
        {
            lock (gate)
            {
                closed = true;
                round?.Resumed.TrySetCanceled();
                round?.Changed.TrySetResult();
            }
        }

        internal ClusterMembershipSnapshot GetCurrent(IClusterMembership inner)
        {
            lock (gate)
            {
                if (round is { Active: true }) return visible!;
            }

            var observed = inner.Current;
            lock (gate) return Publish(observed);
        }

        private ClusterMembershipSnapshot Publish(ClusterMembershipSnapshot observed)
        {
            if (round is not { Active: true } && (visible is null || observed.View.CompareTo(visible.View) > 0))
                visible = observed;
            return visible!;
        }

        internal Task? PublishOrBlock(ClusterMembershipSnapshot observed, MembershipViewId after,
            out ClusterMembershipSnapshot snapshot)
        {
            lock (gate)
            {
                snapshot = Publish(observed);
                if (snapshot.View.CompareTo(after) > 0) return null;
                var current = GetActiveRound();
                current.Arrivals++;
                current.Changed.TrySetResult();
                current.Changed = NewCompletion();
                return current.Resumed.Task;
            }
        }

        internal async Task WaitForWaiterArrivalCountAsync(int minimum, CancellationToken cancellationToken)
        {
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(minimum);
            PauseRound current;
            lock (gate) current = GetActiveRound();

            while (true)
            {
                Task changed;
                lock (gate)
                {
                    if (current.Arrivals >= minimum) return;
                    if (!current.Active)
                        throw new OperationCanceledException($"Membership pause ended for node '{nodeId}'.");
                    changed = current.Changed.Task;
                }

                await changed.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
        }

        private PauseRound GetActiveRound() => round is { Active: true } current ? current :
            throw new InvalidOperationException($"Membership view observation is not paused for node '{nodeId}'.");

        private static TaskCompletionSource NewCompletion() =>
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        private sealed class PauseRound
        {
            internal int Arrivals;
            internal TaskCompletionSource Resumed { get; } = NewCompletion();
            internal TaskCompletionSource Changed { get; set; } = NewCompletion();
            internal bool Active => !Resumed.Task.IsCompleted;
        }
    }
}
