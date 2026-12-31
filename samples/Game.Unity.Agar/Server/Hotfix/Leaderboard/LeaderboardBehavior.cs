using Server.App.Routing;
using Server.App.Leaderboard;
using Server.App.Rooms;
using Server.App.Users;
using Lakona.Game.Server.Actors;
using Lakona.Game.Server.Hotfix;
using Lakona.Game.Server.Hotfix.Abstractions;
using Server.Hotfix.Users;
using Shared.Interfaces;

namespace Server.Hotfix.Leaderboard;

[HotfixBehaviorOf(typeof(LeaderboardActor))]
public sealed partial class LeaderboardBehavior
{
    private readonly ActorAccess _actors;
    private readonly RedisLeaderboardStore _leaderboards;
    private readonly PostgresUserStore _userStore;

    public LeaderboardBehavior(
        ActorAccess actors,
        RedisLeaderboardStore leaderboards,
        PostgresUserStore userStore)
    {
        _actors = actors;
        _leaderboards = leaderboards;
        _userStore = userStore;
    }

    public async ValueTask<LeaderboardSnapshot> GetLeaderboardAsync(LeaderboardActor self, LeaderboardQueryRequest request)
    {
        await ResetWeeklyIfNeededAsync(
                self,
                new LeaderboardResetRequest())
            .ConfigureAwait(false);

        var topN = Math.Clamp(request.TopN, 1, 100);
        var now = DateTime.UtcNow;
        var currentPeriod = LeaderboardPeriodPolicy.GetCurrentPeriodStartLocalDate(
            now,
            self.LeaderboardTimeZone);
        var players = await _leaderboards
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
            SecondsUntilReset = Math.Max(0, (int)Math.Ceiling((LeaderboardPeriodPolicy.GetNextPeriodStartUtc(now, self.LeaderboardTimeZone) - now).TotalSeconds)),
            Entries = entries
        };
    }

    public async ValueTask ResetWeeklyIfNeededAsync(LeaderboardActor self, LeaderboardResetRequest request)
    {
        var now = DateTime.UtcNow;
        var currentPeriod = LeaderboardPeriodPolicy.GetCurrentPeriodStartLocalDate(now, self.LeaderboardTimeZone);
        var persistedPeriod = await _leaderboards
            .GetCurrentPeriodAsync(CancellationToken.None)
            .ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(persistedPeriod))
        {
            await _leaderboards
                .SetCurrentPeriodAsync(currentPeriod, CancellationToken.None)
                .ConfigureAwait(false);
            return;
        }

        if (string.Equals(persistedPeriod, currentPeriod, StringComparison.Ordinal))
        {
            return;
        }

        var previousPlayers = await _leaderboards
            .LoadPlayersAsync(persistedPeriod, CancellationToken.None)
            .ConfigureAwait(false);
        foreach (var player in previousPlayers)
        {
            try
            {
                await _actors
                    .Route<UserActor>(new UserId(player.PlayerId))
                    .CallAsync(
                        static behavior => behavior.ResetVictoryPointsAsync,
                        new UserVictoryPointsResetRequest())
                    .ConfigureAwait(false);
            }
            catch (ActorNotFoundException)
            {
                await _userStore
                    .ResetVictoryPointsAsync(player.PlayerId, CancellationToken.None)
                    .ConfigureAwait(false);
            }
        }

        await _leaderboards
            .SetCurrentPeriodAsync(currentPeriod, CancellationToken.None)
            .ConfigureAwait(false);
    }

    public async ValueTask PublishMatchAsync(LeaderboardActor self, RoomMatchCompletion match)
    {
        foreach (var entry in match.Results)
        {
            if (Shared.Gameplay.VictoryPointAwards.GetPointsForRank(entry.Rank) <= 0)
                continue;

            var user = await _userStore.LoadAsync(entry.UserId).ConfigureAwait(false);
            if (user is not null)
                await RecordVictoryPointsAsync(self, new LeaderboardVictoryPointsRequest
                {
                    PlayerId = user.UserId,
                    VictoryPoints = user.VictoryPoints,
                    WinCount = user.WinCount
                }).ConfigureAwait(false);
        }
    }

    public async ValueTask RecordVictoryPointsAsync(LeaderboardActor self, LeaderboardVictoryPointsRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.PlayerId) || request.VictoryPoints <= 0)
        {
            return;
        }

        await ResetWeeklyIfNeededAsync(self, new LeaderboardResetRequest()).ConfigureAwait(false);
        var currentPeriod = LeaderboardPeriodPolicy.GetCurrentPeriodStartLocalDate(
            DateTime.UtcNow,
            self.LeaderboardTimeZone);
        await _leaderboards
            .UpsertPlayerAsync(
                currentPeriod,
                new LeaderboardPlayerState
                {
                    PlayerId = request.PlayerId,
                    VictoryPoints = Math.Max(0, request.VictoryPoints),
                    WinCount = Math.Max(0, request.WinCount)
                },
                CancellationToken.None)
            .ConfigureAwait(false);
    }
}
