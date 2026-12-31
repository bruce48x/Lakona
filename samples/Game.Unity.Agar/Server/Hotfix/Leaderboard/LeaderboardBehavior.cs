using Lakona.Game.Server.Hotfix.Abstractions;
using Server.App.Leaderboard;
using Server.App.Rooms;
using Server.Hotfix.Users;

namespace Server.Hotfix.Leaderboard;

[HotfixBehaviorOf(typeof(LeaderboardActor))]
public sealed partial class LeaderboardBehavior(
    RedisLeaderboardStore leaderboards, PostgresUserStore userStore)
{
    public async ValueTask<LeaderboardSnapshot> GetLeaderboardAsync(LeaderboardActor self, LeaderboardQueryRequest request)
    {
        var topN = Math.Clamp(request.TopN, 1, 100);
        var now = userStore.UtcNow;
        var currentPeriod = userStore.PeriodAt(now);
        var players = await leaderboards
            .LoadPlayersAsync(currentPeriod, CancellationToken.None)
            .ConfigureAwait(false);
        var entries = LeaderboardRankingPolicy
            .GetRankedEntries(players)
            .Take(topN)
            .ToList();

        return new LeaderboardSnapshot
        {
            PeriodStartLocalDate = currentPeriod,
            PeriodStartUtc = currentPeriod,
            SecondsUntilReset = Math.Max(0, (int)Math.Ceiling((LeaderboardPeriodPolicy.GetNextPeriodStartUtc(now, userStore.LeaderboardTimeZone) - now).TotalSeconds)),
            Entries = entries
        };
    }

    public async ValueTask PublishMatchAsync(LeaderboardActor self, RoomMatchCompletion match)
    {
        // Display this week's totals, even when an older match arrives late.
        var period = userStore.PeriodAt(userStore.UtcNow);
        var ids = match.Results.Select(r => r.UserId).ToArray();
        var players = await userStore.ReadStandingsAsync(period, ids).ConfigureAwait(false);
        foreach (var player in players)
            await leaderboards.UpsertPlayerAsync(period, player).ConfigureAwait(false);
    }
}
