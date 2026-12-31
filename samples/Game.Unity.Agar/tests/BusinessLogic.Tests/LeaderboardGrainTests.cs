using Server.App.Leaderboard;
using Server.App.Users;
using Lakona.Game.Server;
using Lakona.Game.Server.Actors;
using Microsoft.Extensions.DependencyInjection;
using Server.Hotfix.Leaderboard;
using Server.Hotfix.Users;
using Xunit;

namespace Agar.Unity.Tests;

public sealed class LeaderboardActorTests
{
    private static readonly TimeZoneInfo ChinaTimeZone = FindChinaTimeZone();

    [Fact]
    public void RankedEntriesSortByVictoryPointsWinsThenPlayerId()
    {
        var players = new[]
        {
            new LeaderboardPlayerState { PlayerId = "delta", VictoryPoints = 20, WinCount = 1 },
            new LeaderboardPlayerState { PlayerId = "bravo", VictoryPoints = 20, WinCount = 3 },
            new LeaderboardPlayerState { PlayerId = "alpha", VictoryPoints = 20, WinCount = 3 },
            new LeaderboardPlayerState { PlayerId = "charlie", VictoryPoints = 0, WinCount = 99 },
            new LeaderboardPlayerState { PlayerId = "echo", VictoryPoints = 10, WinCount = 10 }
        };

        var ranked = LeaderboardRankingPolicy.GetRankedEntries(players);

        Assert.Collection(
            ranked,
            entry =>
            {
                Assert.Equal("alpha", entry.PlayerId);
                Assert.Equal(1, entry.Rank);
            },
            entry =>
            {
                Assert.Equal("bravo", entry.PlayerId);
                Assert.Equal(2, entry.Rank);
            },
            entry =>
            {
                Assert.Equal("delta", entry.PlayerId);
                Assert.Equal(3, entry.Rank);
            },
            entry =>
            {
                Assert.Equal("echo", entry.PlayerId);
                Assert.Equal(4, entry.Rank);
            });
    }

    [Fact]
    public void PeriodStartUsesLeaderboardLocalMondayInsteadOfUtcMonday()
    {
        var utcNow = new DateTime(2026, 5, 3, 16, 30, 0, DateTimeKind.Utc);

        var periodStart = LeaderboardPeriodPolicy.GetCurrentPeriodStartLocalDate(utcNow, ChinaTimeZone);

        Assert.Equal("2026-05-04", periodStart);
    }

    [Fact]
    public void NextResetUsesLeaderboardLocalMidnight()
    {
        var utcNow = new DateTime(2026, 5, 3, 15, 30, 0, DateTimeKind.Utc);

        var nextResetUtc = LeaderboardPeriodPolicy.GetNextPeriodStartUtc(utcNow, ChinaTimeZone);

        Assert.Equal(new DateTime(2026, 5, 3, 16, 0, 0, DateTimeKind.Utc), nextResetUtc);
    }

    [Fact]
    public async Task QueryWithZeroTopNUsesActorClampMinimum()
    {
        await TestHotfix.LoadCurrentAsync(TestContext.Current.CancellationToken);

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddLakonaGameServer();
        services.AddGeneratedActorSelectorTestDependencies();

        await using var provider = services.BuildReadyServiceProvider(
            TestContext.Current.CancellationToken);
        var actors = provider.GetRequiredService<IActorRuntime>();
        var hosting = provider.GetRequiredService<ActorActivationCatalog>();
        var cancellationToken = TestContext.Current.CancellationToken;

        await hosting.EnsureAsync<LeaderboardActor>(ActorId.From("current"), cancellationToken);
        await TestPersistence.SeedLeaderboardAsync(provider, ActorId.From("current"), ("player-a", 20, 1), ("player-b", 10, 1));

        var snapshot = await actors.AskAsync<LeaderboardActor, LeaderboardSnapshot>(
            ActorId.From("current"),
            (actor, _) => actor.GetLeaderboardAsync(new LeaderboardQueryRequest { TopN = 0 }),
            cancellationToken);

        var entry = Assert.Single(snapshot.Entries);
        Assert.Equal("player-a", entry.PlayerId);
    }

    private static TimeZoneInfo FindChinaTimeZone()
    {
        try
        {
            return TimeZoneInfo.FindSystemTimeZoneById("China Standard Time");
        }
        catch (TimeZoneNotFoundException)
        {
            return TimeZoneInfo.FindSystemTimeZoneById("Asia/Shanghai");
        }
    }

}
