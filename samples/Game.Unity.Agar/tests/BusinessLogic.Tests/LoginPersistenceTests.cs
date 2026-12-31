using System.Diagnostics;
using Server.App.Rooms;
using Dapper;
using Lakona.Game.Server.Actors;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Server.App.Routing;
using Server.App.Sessions;
using Server.App.Users;
using Server.Hotfix.Users;
using Xunit;

namespace Agar.Unity.Tests;

public sealed class LoginPersistenceTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_rejected_save_cannot_publish_a_profile_or_replace_an_existing_session(bool existing)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var provider = TestHotfix.CreateRootServiceProvider();
        var store = provider.GetRequiredService<PostgresUserStore>();
        var actors = provider.GetRequiredService<IActorRuntime>();
        var id = ActorIdentity.Create<UserActor, UserId>(new UserId("alice"));
        await provider.GetRequiredService<ActorActivationCatalog>().EnsureAsync<UserActor>(id, ct);
        ValueTask<UserLoginResult> Login(string connection) => actors.AskAsync<UserActor, UserLoginResult>(id,
            (actor, _) => actor.LoginAndAttachAsync(new UserLoginAndAttachRequest
            {
                Password = "test", ConnectionId = connection, ControlSessionId = $"session-{connection}"
            }), ct);
        ValueTask<PlayerSessionSnapshot> Snapshot() => actors.AskAsync<UserActor, PlayerSessionSnapshot>(id,
            (actor, _) => actor.GetSnapshotAsync(new PlayerSessionSnapshotRequest()), ct);

        if (existing)
            await Login("first");
        var before = await Snapshot();
        await using var connection = await provider.GetRequiredService<NpgsqlDataSource>().OpenConnectionAsync(ct);
        await connection.ExecuteAsync("ALTER TABLE agar_users ADD CONSTRAINT reject_login CHECK (false) NOT VALID");
        var rejected = await Assert.ThrowsAsync<PostgresException>(() => Login("rejected").AsTask());
        Assert.Equal(PostgresErrorCodes.CheckViolation, rejected.SqlState);
        var after = await Snapshot();
        Assert.Equal(before.SessionToken, after.SessionToken);
        Assert.Equal(before.ControlSessionId, after.ControlSessionId);
        Assert.Equal(before.ConnectionId, after.ConnectionId);
        Assert.Equal(existing ? 1 : 0, (await store.LoadAsync("alice", ct))?.LoginCount ?? 0);

        await connection.ExecuteAsync("ALTER TABLE agar_users DROP CONSTRAINT reject_login");
        var accepted = await Login("retry");
        Assert.Equal(existing ? 2 : 1, accepted.LoginCount);
        Assert.Equal(accepted.LoginCount, (await store.LoadAsync("alice", ct))!.LoginCount);
        Assert.Equal(accepted.SessionToken, (await Snapshot()).SessionToken);
        Assert.Equal("session-retry", (await Snapshot()).ControlSessionId);
    }

    [Fact]
    public async Task Concurrent_account_creation_cannot_replace_the_first_credentials()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var provider = TestPersistence.CreateProvider();
        var store = provider.GetRequiredService<PostgresUserStore>();
        var now = store.UtcNow;
        var first = store.CommitLoginAsync("alice", "first", now, ct).AsTask();
        var second = store.CommitLoginAsync("alice", "second", now, ct).AsTask();
        await Assert.ThrowsAsync<InvalidOperationException>(() => Task.WhenAll(first, second));
        var profile = await store.LoadAsync("alice", ct);
        Assert.Equal(1, profile!.LoginCount);
        Assert.Equal(first.IsCompletedSuccessfully ? "first" : "second", profile.PasswordHash);

        var logins = await Task.WhenAll(Enumerable.Range(0, 8).Select(i =>
            store.CommitLoginAsync("alice", profile.PasswordHash, now.AddSeconds(i), ct).AsTask()));
        Assert.Equal(Enumerable.Range(2, 8), logins.Select(result => result.LoginCount).Order());
        Assert.Equal(9, (await store.LoadAsync("alice", ct))!.LoginCount);
    }

    [Fact]
    public async Task A_late_login_cannot_overwrite_a_newer_process()
    {
        const string writerSchema = "AGAR_TEST_LOGIN_WRITER_SCHEMA";
        var ct = TestContext.Current.CancellationToken;
        var instant = new DateTime(2026, 1, 5, 12, 0, 0, DateTimeKind.Utc);
        if (Environment.GetEnvironmentVariable(writerSchema) is { } schema)
        {
            // This branch runs in the second process against the parent's isolated schema.
            Assert.Matches("^test_[0-9a-f]{32}$", schema);
            var services = new ServiceCollection();
            TestPersistence.AddServices(services);
            services.AddSingleton(_ => NpgsqlDataSource.Create(new NpgsqlConnectionStringBuilder(AgarPersistenceFixture.Postgres)
            {
                SearchPath = schema, Pooling = false
            }.ConnectionString));
            await using var child = services.BuildServiceProvider();
            var writer = child.GetRequiredService<PostgresUserStore>();
            Assert.Equal(2, (await writer.CommitLoginAsync("alice", "original", instant.AddMinutes(2), ct)).LoginCount);
            Assert.Equal(3, (await writer.CommitLoginAsync("alice", "original", instant.AddMinutes(3), ct)).LoginCount);
            await using var connection = await child.GetRequiredService<NpgsqlDataSource>().OpenConnectionAsync(ct);
            await connection.ExecuteAsync("UPDATE agar_users SET password_hash = 'changed' WHERE user_id = 'bob'");
            Assert.True((await writer.CommitMatchAsync(new RoomMatchCompletion
            {
                MatchId = "match-1", RoomId = "room-1", WinnerUserId = "alice", FinishedAtUtc = writer.UtcNow,
                Results =
                [
                    new RoomSettlementEntry { UserId = "alice", Rank = 1, IsWinner = true },
                    new RoomSettlementEntry { UserId = "bob", Rank = 2 }
                ]
            }, ct)).Succeeded);
            return;
        }

        await using var parent = TestPersistence.CreateProvider();
        var store = parent.GetRequiredService<PostgresUserStore>();
        await store.CommitLoginAsync("alice", "original", instant, ct);
        await store.CommitLoginAsync("bob", "original", instant, ct);
        var previous = await store.LoadAsync("alice", ct);
        var source = parent.GetRequiredService<NpgsqlDataSource>();
        var start = new ProcessStartInfo("dotnet")
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true,
            ArgumentList =
            {
                typeof(LoginPersistenceTests).Assembly.Location, "-method",
                $"{typeof(LoginPersistenceTests).FullName}.{nameof(A_late_login_cannot_overwrite_a_newer_process)}"
            }
        };
        start.Environment[writerSchema] = new NpgsqlConnectionStringBuilder(source.ConnectionString).SearchPath;
        using var process = Process.Start(start) ?? throw new InvalidOperationException("Could not start login writer.");
        var output = process.StandardOutput.ReadToEndAsync(ct);
        var errors = process.StandardError.ReadToEndAsync(ct);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(45));
        try
        {
            await process.WaitForExitAsync(timeout.Token);
        }
        finally
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync(CancellationToken.None);
            }
        }
        Assert.True(process.ExitCode == 0, await output + await errors);
        Assert.Equal(3, (await store.LoadAsync("alice", ct))!.LoginCount);

        var late = await store.CommitLoginAsync("alice", previous!.PasswordHash, instant.AddMinutes(1), ct);
        Assert.Equal(4, late.LoginCount);
        Assert.Equal(instant.AddMinutes(3), late.LastLoginAtUtc);
        Assert.Equal((1, 10), (late.WinCount, late.VictoryPoints));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            store.CommitLoginAsync("bob", "original", instant.AddMinutes(1), ct).AsTask());
        var bob = await store.LoadAsync("bob", ct);
        Assert.Equal(("changed", 1, instant, 7), (bob!.PasswordHash, bob.LoginCount, bob.LastLoginAtUtc, bob.VictoryPoints));
    }
}
