using System.Globalization;
using Dapper;
using Npgsql;
using Server.Hotfix.Leaderboard;
using Server.App.Leaderboard;

namespace Server.Hotfix.Users;

public sealed partial class PostgresUserStore
{
    internal TimeZoneInfo LeaderboardTimeZone => calendar.Zone
        ?? throw new InvalidOperationException("Leaderboard calendar has not started.");

    internal DateTime UtcNow => (clock ?? TimeProvider.System).GetUtcNow().UtcDateTime;

    internal string PeriodAt(DateTime utc) =>
        LeaderboardPeriodPolicy.GetCurrentPeriodStartLocalDate(utc, LeaderboardTimeZone);

    private async Task InitializeCalendarAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, TimeZoneInfo timeZone, CancellationToken cancellationToken)
    {
        CommandDefinition Command(string sql, object? args = null) =>
            new(sql, args, transaction, cancellationToken: cancellationToken);
        var zone = await connection.QuerySingleOrDefaultAsync<string>(
            Command("SELECT zone_id FROM agar_leaderboard_calendar WHERE singleton;")).ConfigureAwait(false);
        if (zone != null)
        {
            if (!string.Equals(zone, timeZone.Id, StringComparison.Ordinal))
                throw new InvalidOperationException(
                    $"Agar leaderboard uses '{zone}'. Set Agar:Leaderboard:TimeZone consistently on all data nodes.");
            return;
        }

        // Old user rows have no week. A Redis key or the day of deployment cannot determine it.
        if (await connection.ExecuteScalarAsync<bool>(Command(
            "SELECT EXISTS (SELECT 1 FROM agar_users WHERE victory_points > 0);")).ConfigureAwait(false))
        {
            var legacy = configuration["Agar:Leaderboard:LegacyPeriodStart"];
            if (!DateOnly.TryParseExact(legacy, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None,
                    out var start) || start.DayOfWeek != DayOfWeek.Monday)
                throw new InvalidOperationException(
                    "Verify legacy scores and set Agar:Leaderboard:LegacyPeriodStart to the original Monday (yyyy-MM-dd).");
            await connection.ExecuteAsync(Command("""
                INSERT INTO agar_weekly_scores (period_start, user_id, victory_points)
                SELECT CAST(@Period AS date), user_id, victory_points FROM agar_users WHERE victory_points > 0;
                """, new { Period = legacy })).ConfigureAwait(false);
        }
        await connection.ExecuteAsync(Command(
            "INSERT INTO agar_leaderboard_calendar (singleton, zone_id) VALUES (true, @Zone);",
            new { Zone = timeZone.Id })).ConfigureAwait(false);
    }

    internal async Task<Guid> GetLeaderboardRevisionAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        return await connection.QuerySingleAsync<Guid>(new CommandDefinition(
            "SELECT revision FROM agar_leaderboard_calendar WHERE singleton;",
            cancellationToken: cancellationToken)).ConfigureAwait(false);
    }

    internal async Task<(Guid Revision, IReadOnlyList<LeaderboardPlayerState> Players)> ReadStandingsAsync(
        string period, CancellationToken cancellationToken = default)
    {
        // Read the revision and its rows in one statement snapshot, including an empty week.
        const string sql = """
            SELECT c.revision, s.user_id, s.victory_points, u.win_count
            FROM agar_leaderboard_calendar c
            LEFT JOIN agar_weekly_scores s ON s.period_start = CAST(@Period AS date)
            LEFT JOIN agar_users u USING (user_id)
            WHERE c.singleton;
            """;
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        var rows = (await connection.QueryAsync<(Guid Revision, string? Id, int? Points, int? Wins)>(
            new CommandDefinition(sql, new { Period = period }, cancellationToken: cancellationToken))
            .ConfigureAwait(false)).AsList();
        return (rows[0].Revision, rows.Where(row => row.Id != null).Select(row => new LeaderboardPlayerState
        {
            PlayerId = row.Id!, VictoryPoints = row.Points!.Value, WinCount = row.Wins!.Value
        }).ToArray());
    }
}
