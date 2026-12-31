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
}
