using Lakona.Game.Server.Configuration;
using Microsoft.Extensions.Configuration;

namespace Lakona.Game.Server.ReliablePush;

/// <summary>Bounds the gateway's rolling replay history. Live delivery continues on eviction.</summary>
/// <remarks>Producer queue admission is configured separately under Lakona:Notifications.</remarks>
public sealed class ReliablePushOptions
{
    public int MaxPendingPerSession { get; set; } = 256;

    public int MaxPendingBytesPerSession { get; set; } = 128 * 1024 * 1024;

    public int MaxPendingBytesPerProcess { get; set; } = 512 * 1024 * 1024;

    internal static ReliablePushOptions FromConfiguration(IConfigurationSection section)
    {
        var options = new ReliablePushOptions();
        options.MaxPendingPerSession = LakonaConfigurationReader.ReadInt(section,
            nameof(MaxPendingPerSession), options.MaxPendingPerSession);
        options.MaxPendingBytesPerSession = LakonaConfigurationReader.ReadInt(section,
            nameof(MaxPendingBytesPerSession), options.MaxPendingBytesPerSession);
        options.MaxPendingBytesPerProcess = LakonaConfigurationReader.ReadInt(section,
            nameof(MaxPendingBytesPerProcess), options.MaxPendingBytesPerProcess);
        options.Validate(section.Path);
        return options;
    }

    internal void Validate(string? path = null)
    {
        var key = MaxPendingPerSession <= 0 ? nameof(MaxPendingPerSession)
            : MaxPendingBytesPerSession <= 0 ? nameof(MaxPendingBytesPerSession)
            : MaxPendingBytesPerProcess <= 0 ? nameof(MaxPendingBytesPerProcess)
            : null;
        if (key is null) return;
        if (path is not null)
            throw new InvalidOperationException($"Configuration '{path}:{key}' must be positive.");
        throw new ArgumentOutOfRangeException("configure", $"Reliable push retention limit '{key}' must be positive.");
    }
}
