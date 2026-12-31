using Dapper;
using Lakona.Game.Server;
using Lakona.Game.Server.Hotfix.Abstractions;
using Npgsql;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Server.App.Leaderboard;
using Server.App.Users;

namespace Server.Hotfix.Users;

[HotfixComponent]
[NodeRole("data")]
public sealed partial class PostgresUserStore(
    NpgsqlDataSource dataSource, LeaderboardCalendar calendar, IConfiguration configuration, TimeProvider? clock = null)
{
    [ComponentConfigureServices]
    public static void ConfigureServices(IServiceCollection services, IConfiguration configuration)
    {
        var name = configuration["Agar:Persistence:Postgres:ConnectionStringName"] ?? "AgarGamePostgres";
        var connectionString = configuration.GetConnectionString(name);
        if (string.IsNullOrWhiteSpace(connectionString))
            throw new InvalidOperationException($"ConnectionStrings:{name} is required on data nodes.");
        services.TryAddSingleton(_ => NpgsqlDataSource.Create(connectionString));
    }

    private const string EnsureSchemaSql =
        """
        CREATE TABLE IF NOT EXISTS agar_users (
            user_id varchar(128) PRIMARY KEY,
            password_hash varchar(128) NOT NULL,
            login_count integer NOT NULL,
            created_at_utc timestamp with time zone NOT NULL,
            last_login_at_utc timestamp with time zone NOT NULL,
            win_count integer NOT NULL,
            victory_points integer NOT NULL,
            updated_at_utc timestamp with time zone NOT NULL DEFAULT CURRENT_TIMESTAMP
        );
        CREATE TABLE IF NOT EXISTS agar_user_settlements (
            user_id varchar(128) NOT NULL REFERENCES agar_users(user_id) ON DELETE CASCADE,
            settlement_id text NOT NULL,
            PRIMARY KEY (user_id, settlement_id)
        );
        CREATE INDEX IF NOT EXISTS agar_legacy_settlement_rooms
            ON agar_user_settlements ((substring(settlement_id from '^settlement-(.+)-[0-9]+:(win|points)$')))
            WHERE settlement_id LIKE 'settlement-%';
        CREATE TABLE IF NOT EXISTS agar_match_settlements (
            match_id text PRIMARY KEY,
            room_id text NOT NULL,
            winner_id text NOT NULL,
            finished_at_utc timestamptz NOT NULL
        );
        CREATE TABLE IF NOT EXISTS agar_match_standings (
            match_id text NOT NULL REFERENCES agar_match_settlements(match_id),
            user_id varchar(128) NOT NULL,
            placement int NOT NULL CHECK (placement > 0),
            awarded_points int NOT NULL CHECK (awarded_points >= 0),
            PRIMARY KEY (match_id, user_id),
            UNIQUE (match_id, placement)
        );
        CREATE TABLE IF NOT EXISTS agar_leaderboard_calendar (
            singleton boolean PRIMARY KEY CHECK (singleton),
            zone_id text NOT NULL
        );
        ALTER TABLE agar_leaderboard_calendar
            ADD COLUMN IF NOT EXISTS revision uuid NOT NULL DEFAULT gen_random_uuid();
        CREATE TABLE IF NOT EXISTS agar_weekly_scores (
            period_start date NOT NULL CHECK (EXTRACT(isodow FROM period_start) = 1),
            user_id varchar(128) NOT NULL REFERENCES agar_users(user_id) ON DELETE CASCADE,
            victory_points integer NOT NULL CHECK (victory_points > 0),
            PRIMARY KEY (period_start, user_id)
        );
        """;

    private const string LoadSql =
        """
        SELECT u.user_id AS "UserId",
               password_hash AS "PasswordHash",
               login_count AS "LoginCount",
               created_at_utc AS "CreatedAtUtc",
               last_login_at_utc AS "LastLoginAtUtc",
               win_count AS "WinCount",
               COALESCE(s.victory_points, 0) AS "VictoryPoints"
        FROM agar_users u LEFT JOIN agar_weekly_scores s
            ON s.user_id = u.user_id AND s.period_start = CAST(@Period AS date)
        WHERE u.user_id = @UserId;
        """;

    private const string SaveLoginSql = """
        INSERT INTO agar_users (
            user_id, password_hash, login_count, created_at_utc, last_login_at_utc,
            win_count, victory_points, updated_at_utc)
        VALUES (@UserId, @PasswordHash, 1, @ObservedAtUtc, @ObservedAtUtc, 0, 0, CURRENT_TIMESTAMP)
        ON CONFLICT (user_id) DO UPDATE
        SET login_count = agar_users.login_count + 1,
            last_login_at_utc = GREATEST(agar_users.last_login_at_utc, EXCLUDED.last_login_at_utc),
            updated_at_utc = GREATEST(agar_users.updated_at_utc, CURRENT_TIMESTAMP)
        WHERE agar_users.password_hash = EXCLUDED.password_hash
        RETURNING login_count, last_login_at_utc, win_count;
        """;

    [ComponentStart]
    public async ValueTask StartAsync(CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        // Serialize schema initialization and the one-time conversion across data nodes.
        await connection.ExecuteAsync(new CommandDefinition(
            "SELECT pg_advisory_xact_lock(hashtext(current_schema()), hashtext('agar-schema'));",
            transaction: transaction, cancellationToken: cancellationToken)).ConfigureAwait(false);
        await connection.ExecuteAsync(new CommandDefinition(
            EnsureSchemaSql, transaction: transaction, cancellationToken: cancellationToken)).ConfigureAwait(false);
        var zone = configuration["Agar:Leaderboard:TimeZone"] is { Length: > 0 } id
            ? TimeZoneInfo.FindSystemTimeZoneById(id)
            : TimeZoneInfo.Local;
        await InitializeCalendarAsync(connection, transaction, zone, cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        calendar.Zone = zone;
    }

    public async ValueTask<PersistedUser?> LoadAsync(
        string userId,
        CancellationToken cancellationToken = default)
    {
        ValidateUserId(userId);
        await using var connection = await dataSource
            .OpenConnectionAsync(cancellationToken)
            .ConfigureAwait(false);
        return await connection.QuerySingleOrDefaultAsync<PersistedUser>(
            new CommandDefinition(
                LoadSql,
                new { UserId = userId, Period = PeriodAt(UtcNow) },
                cancellationToken: cancellationToken)).ConfigureAwait(false);
    }

    internal async ValueTask<UserLoginResult> CommitLoginAsync(
        string userId, string passwordHash, DateTime observedAtUtc, CancellationToken cancellationToken = default)
    {
        ValidateUserId(userId);
        ArgumentException.ThrowIfNullOrWhiteSpace(passwordHash);
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var accepted = await connection.QuerySingleOrDefaultAsync<(int Count, DateTime LastLogin, int Wins)?>(
            new CommandDefinition(SaveLoginSql, new
            {
                UserId = userId, PasswordHash = passwordHash, ObservedAtUtc = observedAtUtc
            }, transaction, cancellationToken: cancellationToken)).ConfigureAwait(false);
        if (accepted is not { } account)
            throw new InvalidOperationException("Invalid password.");

        // A concurrent award may have committed while the upsert waited on this account.
        // Read fresh points while our row lock still excludes the next settlement.
        const string scoreSql = """
            SELECT victory_points FROM agar_weekly_scores
            WHERE user_id = @UserId AND period_start = CAST(@Period AS date);
            """;
        var points = await connection.QuerySingleOrDefaultAsync<int>(new CommandDefinition(
            scoreSql, new { UserId = userId, Period = PeriodAt(UtcNow) }, transaction,
            cancellationToken: cancellationToken)).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return new UserLoginResult
        {
            UserId = userId,
            LoginCount = account.Count,
            LastLoginAtUtc = account.LastLogin,
            WinCount = Math.Max(0, account.Wins),
            VictoryPoints = points
        };
    }

    private static void ValidateUserId(string userId)
    {
        if (string.IsNullOrWhiteSpace(userId))
        {
            throw new ArgumentException("User id is required.", nameof(userId));
        }

        if (userId.Length > PersistedUser.MaximumUserIdLength)
        {
            throw new ArgumentOutOfRangeException(
                nameof(userId),
                $"User id cannot exceed {PersistedUser.MaximumUserIdLength} characters.");
        }
    }
}
