using Dapper;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Server.App.Leaderboard;
using Server.App.Rooms;
using Server.App.Users;
using Server.Hotfix.Leaderboard;
using Server.Hotfix.Users;
using Xunit;

namespace Agar.Unity.Tests;

public sealed class WeeklySettlementTests
{
    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now = new(2026, 5, 3, 23, 59, 59, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task Query_order_and_missing_redis_entries_cannot_change_this_weeks_points(
        bool queryFirst, bool publishedLastWeek)
    {
        var ct = TestContext.Current.CancellationToken;
        var clock = new Clock();
        var services = new ServiceCollection();
        services.AddSingleton<TimeProvider>(clock);
        services.AddSingleton<IConfiguration>(Settings());
        TestPersistence.AddServices(services);
        await using var provider = services.BuildServiceProvider();
        var store = provider.GetRequiredService<PostgresUserStore>();
        var redis = provider.GetRequiredService<RedisLeaderboardStore>();
        var leaderboard = new LeaderboardBehavior(redis, store);
        var actor = new LeaderboardActor();
        var query = new LeaderboardQueryRequest { TopN = 10 };
        await TestPersistence.InsertUserAsync(provider, new PersistedUser
        {
            UserId = "alice", WinCount = 3, VictoryPoints = 20, PasswordHash = "hash",
            CreatedAtUtc = store.UtcNow, LastLoginAtUtc = store.UtcNow
        }, ct);
        var previous = Match("previous", store.UtcNow, 1);
        if (publishedLastWeek)
            await leaderboard.PublishMatchAsync(actor, previous);

        clock.Now = clock.Now.AddSeconds(1);
        if (queryFirst)
        {
            Assert.Empty((await leaderboard.GetLeaderboardAsync(actor, query)).Entries);
            Assert.Equal(0, (await store.LoadAsync("alice", ct))!.VictoryPoints);
        }

        var current = Match("current", store.UtcNow, 2);
        Assert.True((await store.CommitMatchAsync(current, ct)).Succeeded);
        await leaderboard.PublishMatchAsync(actor, current);
        Assert.Equal(7, (await store.LoadAsync("alice", ct))!.VictoryPoints);
        Assert.True((await store.CommitMatchAsync(previous, ct)).Succeeded);
        await leaderboard.PublishMatchAsync(actor, previous);

        // A late report and a retry received on another Monday keep their original award periods.
        previous.FinishedAtUtc = store.UtcNow;
        Assert.True((await store.CommitMatchAsync(previous, ct)).AlreadyApplied);
        var snapshot = await leaderboard.GetLeaderboardAsync(actor, query);
        var entry = Assert.Single(snapshot.Entries);
        Assert.Equal("2026-05-04", snapshot.PeriodStartLocalDate);
        Assert.Equal((7, 4), (entry.VictoryPoints, entry.WinCount));
        Assert.Equal(30, Assert.Single(await store.ReadStandingsAsync("2026-04-27", null, ct)).VictoryPoints);
        Assert.Equal(7, (await store.LoadAsync("alice", ct))!.VictoryPoints);

        clock.Now = clock.Now.AddDays(7);
        current.FinishedAtUtc = store.UtcNow;
        Assert.True((await store.CommitMatchAsync(current, ct)).AlreadyApplied);
        await leaderboard.PublishMatchAsync(actor, current);
        Assert.Empty((await leaderboard.GetLeaderboardAsync(actor, query)).Entries);
        var profile = await store.LoadAsync("alice", ct);
        Assert.Equal((0, 4), (profile!.VictoryPoints, profile.WinCount));
        Assert.Equal(7, Assert.Single(await store.ReadStandingsAsync("2026-05-04", null, ct)).VictoryPoints);
    }

    [Fact]
    public async Task A_second_node_cannot_assign_a_different_calendar_to_the_same_scores()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var provider = TestPersistence.CreateProvider();
        var source = provider.GetRequiredService<NpgsqlDataSource>();
        await new PostgresUserStore(source, provider.GetRequiredService<LeaderboardCalendar>(), Settings()).StartAsync(ct);
        var other = new PostgresUserStore(source, provider.GetRequiredService<LeaderboardCalendar>(), Settings("Asia/Shanghai"));
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => other.StartAsync(ct).AsTask());
        Assert.Contains("TimeZone", error.Message, StringComparison.Ordinal);
        await new PostgresUserStore(source, provider.GetRequiredService<LeaderboardCalendar>(), Settings()).StartAsync(ct);
    }

    [Fact]
    public async Task Legacy_conversion_requires_a_verified_monday_and_cannot_replay_at_restart()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var provider = TestPersistence.CreateProvider();
        var source = provider.GetRequiredService<NpgsqlDataSource>();
        var clock = new Clock();
        var initial = new PostgresUserStore(source, provider.GetRequiredService<LeaderboardCalendar>(), Settings(), clock);
        await initial.StartAsync(ct);
        await using var connection = await source.OpenConnectionAsync(ct);
        await connection.ExecuteAsync("""
            DELETE FROM agar_leaderboard_calendar;
            INSERT INTO agar_users (user_id, password_hash, login_count, created_at_utc, last_login_at_utc, win_count, victory_points)
            VALUES ('alice', 'hash', 1, now(), now(), 3, 20);
            """);
        await Assert.ThrowsAsync<InvalidOperationException>(() => initial.StartAsync(ct).AsTask());
        var invalid = new PostgresUserStore(source, provider.GetRequiredService<LeaderboardCalendar>(), Settings(legacy: "2026-04-28"), clock);
        await Assert.ThrowsAsync<InvalidOperationException>(() => invalid.StartAsync(ct).AsTask());
        Assert.Equal(0, await connection.ExecuteScalarAsync<int>("SELECT count(*) FROM agar_weekly_scores"));
        var upgraded = new PostgresUserStore(source, provider.GetRequiredService<LeaderboardCalendar>(), Settings(legacy: "2026-04-27"), clock);
        await upgraded.StartAsync(ct);
        Assert.Equal(20, (await upgraded.LoadAsync("alice", ct))!.VictoryPoints);
        clock.Now = clock.Now.AddDays(1);
        await initial.StartAsync(ct);
        Assert.Equal(0, (await initial.LoadAsync("alice", ct))!.VictoryPoints);
        Assert.Equal(1, await connection.ExecuteScalarAsync<int>("SELECT count(*) FROM agar_weekly_scores"));
    }

    private static IConfiguration Settings(string zone = "UTC", string? legacy = null) =>
        new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Agar:Leaderboard:TimeZone"] = zone, ["Agar:Leaderboard:LegacyPeriodStart"] = legacy
        }).Build();

    private static RoomMatchCompletion Match(string id, DateTime utc, int rank) => new()
    {
        RoomId = $"room-{id}", MatchId = id, FinishedAtUtc = utc,
        WinnerUserId = rank == 1 ? "alice" : "AI01",
        Results = [new RoomSettlementEntry { UserId = "alice", Rank = rank, IsWinner = rank == 1 }]
    };
}
