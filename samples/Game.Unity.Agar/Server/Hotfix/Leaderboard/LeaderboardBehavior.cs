using System.Text.Json;
using Lakona.Game.Server.Hotfix.Abstractions;
using Microsoft.Extensions.Logging;
using Server.App.Leaderboard;
using Server.Hotfix.Users;
using StackExchange.Redis;

namespace Server.Hotfix.Leaderboard;

[HotfixBehaviorOf(typeof(LeaderboardActor))]
public sealed partial class LeaderboardBehavior(
    RedisLeaderboardStore leaderboards, PostgresUserStore userStore, ILogger<LeaderboardBehavior> logger)
{
    public async ValueTask<LeaderboardSnapshot> GetLeaderboardAsync(LeaderboardActor self, LeaderboardQueryRequest request)
    {
        var now = userStore.UtcNow;
        var period = userStore.PeriodAt(now);
        var revision = await userStore.GetLeaderboardRevisionAsync().ConfigureAwait(false);
        LeaderboardSnapshot? snapshot = null;
        try
        {
            snapshot = await leaderboards.TryReadAsync(period, revision).ConfigureAwait(false);
        }
        catch (Exception error) when (error is RedisException or TimeoutException or JsonException)
        {
            logger.LogWarning(error, "Cannot read leaderboard cache for {Period}. Reading PostgreSQL.", period);
        }

        if (snapshot == null)
        {
            var current = await userStore.ReadStandingsAsync(period).ConfigureAwait(false);
            snapshot = new LeaderboardSnapshot
            {
                PeriodStartLocalDate = period,
                PeriodStartUtc = period,
                Entries = LeaderboardRankingPolicy.GetRankedEntries(current.Players)
                    .Take(LeaderboardRankingPolicy.MaximumEntries).ToList()
            };
            try
            {
                await leaderboards.WriteAsync(current.Revision, snapshot).ConfigureAwait(false);
            }
            catch (Exception error) when (error is RedisException or TimeoutException)
            {
                logger.LogWarning(error, "Cannot cache leaderboard for {Period}. Returning PostgreSQL results.", period);
            }
        }

        var topN = Math.Clamp(request.TopN, 1, LeaderboardRankingPolicy.MaximumEntries);
        var reset = LeaderboardPeriodPolicy.GetNextPeriodStartUtc(now, userStore.LeaderboardTimeZone);
        return new LeaderboardSnapshot
        {
            PeriodStartLocalDate = period,
            PeriodStartUtc = period,
            SecondsUntilReset = Math.Max(0, (int)Math.Ceiling((reset - now).TotalSeconds)),
            Entries = snapshot.Entries.Take(topN).ToList()
        };
    }
}
