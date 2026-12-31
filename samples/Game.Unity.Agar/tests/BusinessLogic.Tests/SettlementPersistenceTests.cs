using Dapper;
using Lakona.Game.Server.Actors;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Server.App.Rooms;
using Server.App.Routing;
using Server.App.Users;
using Server.Hotfix.Users;
using Xunit;

namespace Agar.Unity.Tests;

public sealed class SettlementPersistenceTests
{
    private static readonly DateTime MatchTime = DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds()).UtcDateTime;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Login_observes_committed_awards_once_with_a_cached_or_recreated_actor(bool recreate)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var provider = TestHotfix.CreateRootServiceProvider();
        var catalog = provider.GetRequiredService<ActorActivationCatalog>();
        var actors = provider.GetRequiredService<IActorRuntime>();
        var store = provider.GetRequiredService<PostgresUserStore>();
        var id = ActorIdentity.Create<UserActor, UserId>(new UserId("alice"));
        var login = new UserLoginAndAttachRequest { Password = "pw", ConnectionId = "control", ControlSessionId = "session" };
        await catalog.EnsureAsync<UserActor>(id, ct);
        await actors.AskAsync<UserActor, UserLoginResult>(id, (actor, _) => actor.LoginAndAttachAsync(login), ct);
        await TestPersistence.InsertUserAsync(provider, ExistingUser("bob"), ct);
        Assert.True((await store.CommitMatchAsync(Match(), ct)).Succeeded);
        if (recreate)
        {
            await catalog.DestroyAsync<UserActor>(id, ct);
            await catalog.EnsureAsync<UserActor>(id, ct);
        }
        Assert.True((await store.CommitMatchAsync(Match(), ct)).AlreadyApplied);
        var second = await actors.AskAsync<UserActor, UserLoginResult>(id, (actor, _) => actor.LoginAndAttachAsync(login), ct);
        Assert.Equal((1, 10), (second.WinCount, second.VictoryPoints));
        var persisted = await store.LoadAsync("alice", ct);
        Assert.Equal((1, 10), (persisted!.WinCount, persisted.VictoryPoints));
    }

    [Fact]
    public async Task Concurrent_different_matches_accumulate_credits_in_account_order()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var provider = TestPersistence.CreateProvider();
        var store = provider.GetRequiredService<PostgresUserStore>();
        await TestPersistence.InsertUserAsync(provider, ExistingUser("alice"), ct);
        await TestPersistence.InsertUserAsync(provider, ExistingUser("bob"), ct);
        var replies = await Task.WhenAll(Enumerable.Range(0, 8).Select(i =>
        {
            var match = Match();
            match.MatchId = $"match-{i}";
            match.RoomId = $"room-{i}";
            if (i % 2 != 0)
                match.Results.Reverse();
            return store.CommitMatchAsync(match, ct).AsTask();
        }));
        Assert.All(replies, receipt => Assert.True(receipt.Succeeded && !receipt.AlreadyApplied));
        var alice = await store.LoadAsync("alice", ct);
        var bob = await store.LoadAsync("bob", ct);
        Assert.Equal((11, 100), (alice!.WinCount, alice.VictoryPoints));
        Assert.Equal((3, 76), (bob!.WinCount, bob.VictoryPoints));
    }

    [Fact]
    public async Task An_award_requires_nonblank_match_and_room_ids()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var provider = TestPersistence.CreateProvider();
        var store = provider.GetRequiredService<PostgresUserStore>();
        var match = Match();
        match.MatchId = " ";
        await Assert.ThrowsAsync<ArgumentException>(() => store.CommitMatchAsync(match, ct).AsTask());
        match = Match();
        match.RoomId = " ";
        await Assert.ThrowsAsync<ArgumentException>(() => store.CommitMatchAsync(match, ct).AsTask());
    }

    [Fact]
    public async Task Only_the_first_committed_standings_can_credit_a_match()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var provider = TestPersistence.CreateProvider();
        var store = provider.GetRequiredService<PostgresUserStore>();
        await TestPersistence.InsertUserAsync(provider, ExistingUser("alice"), ct);
        await TestPersistence.InsertUserAsync(provider, ExistingUser("bob"), ct);

        var replies = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ =>
            store.CommitMatchAsync(Match(), ct).AsTask()));
        Assert.All(replies, receipt => Assert.True(receipt.Succeeded));
        Assert.Single(replies, receipt => !receipt.AlreadyApplied);

        var fresh = new PostgresUserStore(provider.GetRequiredService<NpgsqlDataSource>(),
            provider.GetRequiredService<Server.App.Leaderboard.LeaderboardCalendar>(),
            provider.GetRequiredService<Microsoft.Extensions.Configuration.IConfiguration>());
        var replay = Match();
        replay.Results.Reverse();
        replay.Results[0].Mass++;
        replay.FinishedAtUtc = replay.FinishedAtUtc.AddDays(8);
        var accepted = await fresh.CommitMatchAsync(replay, ct);
        Assert.True(accepted.AlreadyApplied);
        Assert.Equal(Match().FinishedAtUtc, accepted.UpdatedAtUtc);

        var changed = Match();
        changed.Results[1].Rank = 3;
        Assert.False((await fresh.CommitMatchAsync(changed, ct)).Succeeded);
        changed = Match();
        changed.WinnerUserId = "bob";
        Assert.False((await fresh.CommitMatchAsync(changed, ct)).Succeeded);
        changed = Match();
        changed.RoomId = "another-room";
        Assert.False((await fresh.CommitMatchAsync(changed, ct)).Succeeded);
        changed = Match();
        changed.Results.RemoveAt(1);
        Assert.False((await fresh.CommitMatchAsync(changed, ct)).Succeeded);

        var alice = await store.LoadAsync("alice", ct);
        var bob = await store.LoadAsync("bob", ct);
        Assert.Equal((4, 30), (alice!.WinCount, alice.VictoryPoints));
        Assert.Equal((3, 27), (bob!.WinCount, bob.VictoryPoints));
    }

    [Fact]
    public async Task A_failure_on_another_player_rolls_back_the_whole_match_including_its_claim()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var provider = TestPersistence.CreateProvider();
        var store = provider.GetRequiredService<PostgresUserStore>();
        await TestPersistence.InsertUserAsync(provider, ExistingUser("alice"), ct);
        await using var connection = await provider.GetRequiredService<NpgsqlDataSource>().OpenConnectionAsync(ct);
        var revision = await store.GetLeaderboardRevisionAsync(ct);
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.CommitMatchAsync(Match(), ct).AsTask());
        await TestPersistence.InsertUserAsync(provider, ExistingUser("bob"), ct);
        await connection.ExecuteAsync("ALTER TABLE agar_weekly_scores ADD CONSTRAINT reject_bob CHECK (user_id <> 'bob' OR victory_points <= 20)");
        var failure = await Assert.ThrowsAsync<PostgresException>(() => store.CommitMatchAsync(Match(), ct).AsTask());
        Assert.Equal(PostgresErrorCodes.CheckViolation, failure.SqlState);
        Assert.Equal(revision, await store.GetLeaderboardRevisionAsync(ct));
        Assert.Equal(0, await connection.ExecuteScalarAsync<int>("SELECT count(*) FROM agar_match_settlements"));
        Assert.Equal(0, await connection.ExecuteScalarAsync<int>("SELECT count(*) FROM agar_match_standings"));
        Assert.Equal(0, await connection.ExecuteScalarAsync<int>("SELECT count(*) FROM agar_user_settlements"));
        var alice = await store.LoadAsync("alice", ct);
        Assert.Equal((3, 20), (alice!.WinCount, alice.VictoryPoints));

        await connection.ExecuteAsync("ALTER TABLE agar_weekly_scores DROP CONSTRAINT reject_bob");
        Assert.True((await store.CommitMatchAsync(Match(), ct)).Succeeded);
        Assert.Equal(3, await connection.ExecuteScalarAsync<int>("SELECT count(*) FROM agar_user_settlements"));
    }

    [Fact]
    public async Task Legacy_frame_receipts_require_reconciliation_only_for_the_original_room()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var provider = TestPersistence.CreateProvider();
        var store = provider.GetRequiredService<PostgresUserStore>();
        await TestPersistence.InsertUserAsync(provider, ExistingUser("alice"), ct);
        await TestPersistence.InsertUserAsync(provider, ExistingUser("bob"), ct);
        await using var connection = await provider.GetRequiredService<NpgsqlDataSource>().OpenConnectionAsync(ct);
        await connection.ExecuteAsync("""
            INSERT INTO agar_user_settlements VALUES ('alice', 'settlement-room-1-2400:win');
            UPDATE agar_users SET win_count = 4 WHERE user_id = 'alice';
            """);

        var match = Match();
        var refused = await store.CommitMatchAsync(match, ct);
        Assert.False(refused.Succeeded);
        Assert.Contains("legacy", refused.Message, StringComparison.Ordinal);
        Assert.Equal(4, (await store.LoadAsync("alice", ct))!.WinCount);
        match.RoomId = "room-10";
        Assert.True((await store.CommitMatchAsync(match, ct)).Succeeded);
    }

    private static RoomMatchCompletion Match() => new()
    {
        RoomId = "room-1",
        MatchId = "match-1",
        WinnerUserId = "alice",
        FinishedAtUtc = MatchTime,
        Results =
        [
            new RoomSettlementEntry { UserId = "alice", Rank = 1, IsWinner = true },
            new RoomSettlementEntry { UserId = "bob", Rank = 2 }
        ]
    };

    private static PersistedUser ExistingUser(string id) => new()
    {
        UserId = id,
        PasswordHash = "hash",
        CreatedAtUtc = DateTime.UtcNow,
        LastLoginAtUtc = DateTime.UtcNow,
        WinCount = 3,
        VictoryPoints = 20
    };
}
