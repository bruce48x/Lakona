using Dapper;
using Lakona.Game.Server.Actors;
using Server.App.Leaderboard;
using Server.App.Rooms;
using Lakona.Game.Server.Hotfix;
using Lakona.Game.Server.Configuration;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Server.App.Infrastructure.Redis;
using Server.App.Users;
using Server.Hotfix.Users;
using Server.Hotfix.Leaderboard;
using Xunit;

[assembly: AssemblyFixture(typeof(Agar.Unity.Tests.AgarPersistenceFixture))]

namespace Agar.Unity.Tests;

// These tests exercise the real stores. Supply dedicated PostgreSQL/Redis endpoints;
// each provider gets its own schema and Redis prefix, with cleanup owned by the fixture.
public sealed class AgarPersistenceFixture : IAsyncDisposable
{
    internal static readonly List<ServiceProvider> Providers = [];
    internal static readonly List<string> Schemas = [];
    internal static readonly List<string> Prefixes = [];
    internal static string Postgres => Environment.GetEnvironmentVariable("AGAR_TEST_POSTGRES")
        ?? "Host=127.0.0.1;Port=5432;Database=lakona-game;Username=lakona-game;Password=lakona-game_dev_password";
    internal static string Redis => Environment.GetEnvironmentVariable("AGAR_TEST_REDIS")
        ?? "127.0.0.1:6379,password=lakona-game_redis_dev_password";

    public async ValueTask DisposeAsync()
    {
        foreach (var provider in Providers) await provider.DisposeAsync();
        if (Schemas.Count != 0)
        {
            await using var connection = new NpgsqlConnection(Postgres);
            await connection.OpenAsync();
            foreach (var schema in Schemas)
                await connection.ExecuteAsync($"DROP SCHEMA IF EXISTS {schema} CASCADE;");
        }
        if (Prefixes.Count != 0)
        {
            using var connection = await StackExchange.Redis.ConnectionMultiplexer.ConnectAsync(Redis);
            foreach (var endpoint in connection.GetEndPoints())
            foreach (var prefix in Prefixes)
            {
                var server = connection.GetServer(endpoint);
                await foreach (var key in server.KeysAsync(pattern: prefix + ":*"))
                    await connection.GetDatabase().KeyDeleteAsync(key);
            }
        }
    }
}

internal static class TestPersistence
{
    public static async Task InsertUserAsync(IServiceProvider provider, PersistedUser user, CancellationToken cancellationToken)
    {
        const string sql = """
            INSERT INTO agar_users (user_id, password_hash, login_count, created_at_utc, last_login_at_utc, win_count, victory_points)
            VALUES (@UserId, @PasswordHash, @LoginCount, @CreatedAtUtc, @LastLoginAtUtc, @WinCount, 0);
            INSERT INTO agar_weekly_scores (user_id, period_start, victory_points)
            SELECT @UserId, CAST(@Period AS date), @VictoryPoints WHERE @VictoryPoints > 0;
            """;
        await using var connection = await provider.GetRequiredService<NpgsqlDataSource>().OpenConnectionAsync(cancellationToken);
        var store = provider.GetRequiredService<PostgresUserStore>();
        var parameters = new DynamicParameters(user);
        parameters.Add("Period", store.PeriodAt(store.UtcNow));
        await connection.ExecuteAsync(new CommandDefinition(sql, parameters, cancellationToken: cancellationToken));
    }

    public static async Task SeedLeaderboardAsync(
        IServiceProvider provider, ActorId actorId, params (string Id, int Points, int Wins)[] players)
    {
        var ct = TestContext.Current.CancellationToken;
        var store = provider.GetRequiredService<PostgresUserStore>();
        var match = new RoomMatchCompletion();
        foreach (var player in players)
        {
            await InsertUserAsync(provider, new PersistedUser
            {
                UserId = player.Id, PasswordHash = "hash", WinCount = player.Wins, VictoryPoints = player.Points,
                CreatedAtUtc = store.UtcNow, LastLoginAtUtc = store.UtcNow
            }, ct);
            match.Results.Add(new RoomSettlementEntry { UserId = player.Id });
        }
        await provider.GetRequiredService<IActorRuntime>().TellAsync<LeaderboardActor>(
            actorId, (actor, _) => actor.PublishMatchAsync(match), ct);
    }

    public static void AddServices(IServiceCollection services)
    {
        var id = "test_" + Guid.NewGuid().ToString("N");
        var previous = services.LastOrDefault(item => item.ServiceType == typeof(IConfiguration))?.ImplementationInstance as IConfiguration;
        var configuration = new ConfigurationBuilder()
            .AddConfiguration(previous ?? new ConfigurationBuilder().Build())
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:AgarGamePostgres"] = AgarPersistenceFixture.Postgres,
                ["ConnectionStrings:AgarGameRedis"] = AgarPersistenceFixture.Redis,
                ["Agar:Persistence:Redis:ConnectionStringName"] = "AgarGameRedis",
                ["Agar:Persistence:Redis:KeyPrefix"] = id
            }).Build();
        AgarPersistenceFixture.Prefixes.Add(id);
        services.AddSingleton<IConfiguration>(configuration);
        services.AddSingleton(_ =>
        {
            using var connection = new NpgsqlConnection(AgarPersistenceFixture.Postgres);
            connection.Open();
            connection.Execute($"CREATE SCHEMA {id};");
            AgarPersistenceFixture.Schemas.Add(id);
            return NpgsqlDataSource.Create(new NpgsqlConnectionStringBuilder(AgarPersistenceFixture.Postgres)
            {
                SearchPath = id,
                Pooling = false
            }.ConnectionString);
        });
        ComponentStateRegistration.Register(services, [typeof(RedisLeaderboardState).Assembly]);
        // Direct Behavior tests manually activate actual components; DLL tests use generated registration and framework hooks.
        services.AddSingleton(provider =>
        {
            var store = new PostgresUserStore(provider.GetRequiredService<NpgsqlDataSource>(),
                provider.GetRequiredService<LeaderboardCalendar>(), configuration, provider.GetService<TimeProvider>());
            store.StartAsync(TestContext.Current.CancellationToken).AsTask().GetAwaiter().GetResult();
            return store;
        });
        services.AddSingleton(provider =>
        {
            var store = new RedisLeaderboardStore(provider.GetRequiredService<RedisLeaderboardState>(), configuration);
            store.StartAsync(TestContext.Current.CancellationToken).AsTask().GetAwaiter().GetResult();
            return store;
        });
    }

    public static ServiceProvider CreateProvider()
    {
        var services = new ServiceCollection();
        AddServices(services);
        var provider = services.BuildServiceProvider();
        AgarPersistenceFixture.Providers.Add(provider);
        return provider;
    }
}
