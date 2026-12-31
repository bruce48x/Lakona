using Lakona.Game.Server.Hotfix.Abstractions;

namespace Server.App.Leaderboard;

[ComponentState]
public sealed class LeaderboardCalendar
{
    internal TimeZoneInfo? Zone { get; set; }
}
