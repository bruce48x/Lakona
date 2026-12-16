namespace Lakona.Game.Server.ReliablePush;

/// <summary>Bounds the gateway's rolling replay history. Live delivery continues on eviction.</summary>
/// <remarks>Producer queue admission is configured separately under Lakona:Notifications.</remarks>
public sealed class ReliablePushOptions
{
    public int MaxPendingPerSession { get; set; } = 256;

    public int MaxPendingBytesPerSession { get; set; } = 128 * 1024 * 1024;

    public int MaxPendingBytesPerProcess { get; set; } = 512 * 1024 * 1024;
}
