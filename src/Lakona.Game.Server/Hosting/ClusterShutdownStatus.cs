namespace Lakona.Game.Server.Hosting;

/// <summary>The first cause of terminal local withdrawal observed by Membership.</summary>
public enum ClusterShutdownReason
{
    None,
    Requested,
    DescriptorRecoveryFailed,
    SafetyWindowExpired,
    IdentityLost,
    WorkerStopped,
    StartupFailed,
    Disposed
}

/// <summary>Evidence for one transition of this exact Membership Table incarnation.</summary>
public enum MembershipPublication
{
    NotAttempted,
    /// <summary>A write was started but its outcome has not been confirmed.</summary>
    Unknown,
    /// <summary>The exact identity, row version and expected state were verified after the write.</summary>
    Confirmed
}

/// <summary>Local closure and the two durable transitions are independent observations.</summary>
public sealed record ClusterShutdownSnapshot
{
    internal ClusterShutdownSnapshot() { }

    public ClusterShutdownReason Reason { get; internal init; }
    public bool AdmissionClosed => Reason != ClusterShutdownReason.None;
    public MembershipPublication Stopping { get; internal init; }
    public MembershipPublication Dead { get; internal init; }
}

/// <summary>Host-scoped shutdown evidence. Retain this service to inspect the final result after host disposal.</summary>
public sealed class ClusterShutdownStatus
{
    private readonly object gate = new();
    private ClusterShutdownSnapshot current = new();

    internal ClusterShutdownStatus() { }

    public ClusterShutdownSnapshot Current => Volatile.Read(ref current);

    internal void Closed(ClusterShutdownReason reason)
    {
        lock (gate)
        {
            if (!current.AdmissionClosed)
                Volatile.Write(ref current, current with { Reason = reason });
        }
    }

    internal void RecordStopping(MembershipPublication outcome)
    {
        lock (gate) Volatile.Write(ref current, current with { Stopping = outcome });
    }

    internal void RecordDead(MembershipPublication outcome)
    {
        lock (gate) Volatile.Write(ref current, current with { Dead = outcome });
    }
}
