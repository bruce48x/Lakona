using Microsoft.Extensions.Configuration;
using Lakona.Game.Server.Configuration;

namespace Lakona.Game.Server.Sessions;

public sealed class LakonaNotificationOptions
{
    /// <summary>Additional coalescing delay for concurrent dispatches. Serial production sends default to immediate flush.</summary>
    public int BatchWindowMilliseconds { get; init; }

    public int MaximumBatchSize { get; init; } = 256;

    public int MaximumBatchBytes { get; init; } = 256 * 1024;

    public int MaximumPendingPerSession { get; init; } = 256;

    public int MaximumPendingPerProcess { get; init; } = 65_536;

    public int MaximumPendingBytesPerSession { get; init; } = 128 * 1024 * 1024;

    public int MaximumPendingBytesPerProcess { get; init; } = 512 * 1024 * 1024;

    internal static LakonaNotificationOptions FromConfiguration(IConfiguration section)
    {
        var defaults = new LakonaNotificationOptions();
        return new LakonaNotificationOptions
        {
            BatchWindowMilliseconds = LakonaConfigurationReader.ReadInt(
                section, nameof(BatchWindowMilliseconds), defaults.BatchWindowMilliseconds),
            MaximumBatchSize = LakonaConfigurationReader.ReadInt(
                section, nameof(MaximumBatchSize), defaults.MaximumBatchSize),
            MaximumBatchBytes = LakonaConfigurationReader.ReadInt(
                section, nameof(MaximumBatchBytes), defaults.MaximumBatchBytes),
            MaximumPendingPerSession = LakonaConfigurationReader.ReadInt(
                section, nameof(MaximumPendingPerSession), defaults.MaximumPendingPerSession),
            MaximumPendingPerProcess = LakonaConfigurationReader.ReadInt(
                section, nameof(MaximumPendingPerProcess), defaults.MaximumPendingPerProcess),
            MaximumPendingBytesPerSession = LakonaConfigurationReader.ReadInt(
                section, nameof(MaximumPendingBytesPerSession), defaults.MaximumPendingBytesPerSession),
            MaximumPendingBytesPerProcess = LakonaConfigurationReader.ReadInt(
                section, nameof(MaximumPendingBytesPerProcess), defaults.MaximumPendingBytesPerProcess)
        };
    }

    internal ClientNotificationBatchOptions ToBatchOptions() => new()
    {
        Window = TimeSpan.FromMilliseconds(BatchWindowMilliseconds),
        MaximumBatchSize = MaximumBatchSize,
        MaximumBatchBytes = MaximumBatchBytes,
        MaximumPendingBytesPerSession = MaximumPendingBytesPerSession,
        MaximumPendingBytesPerProcess = MaximumPendingBytesPerProcess
    };
}
