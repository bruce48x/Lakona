using MemoryPack;

namespace Server.App.Leaderboard;

[MemoryPackable(GenerateType.VersionTolerant)]
public sealed partial class LeaderboardQueryRequest
{
    [MemoryPackOrder(0)]
    public int TopN { get; set; }
}
