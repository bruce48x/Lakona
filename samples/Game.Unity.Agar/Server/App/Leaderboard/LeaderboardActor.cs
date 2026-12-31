using Server.App.Routing;
using Lakona.Game.Server.Actors;
using Lakona.Game.Server;

namespace Server.App.Leaderboard;

public sealed class LeaderboardPlayerState
{
    public string PlayerId { get; set; } = "";

    public int VictoryPoints { get; set; }

    public int WinCount { get; set; }
}

[NodeRole("data")]
public sealed class LeaderboardActor : Actor<LeaderboardId>
{
}
