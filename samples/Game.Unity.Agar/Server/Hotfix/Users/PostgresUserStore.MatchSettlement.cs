using Dapper;
using Npgsql;
using Server.App.Rooms;
using Shared.Gameplay;

namespace Server.Hotfix.Users;

public sealed partial class PostgresUserStore
{
    // The header is the concurrency gate. A competing INSERT waits for commit or rollback.
    private const string ClaimMatchSql = """
        INSERT INTO agar_match_settlements (match_id, room_id, winner_id, finished_at_utc)
        SELECT @MatchId, @RoomId, @WinnerUserId, @FinishedAtUtc
        WHERE NOT EXISTS (
            SELECT 1 FROM agar_user_settlements
            WHERE settlement_id LIKE 'settlement-%'
              AND substring(settlement_id from '^settlement-(.+)-[0-9]+:(win|points)$') = @RoomId)
        ON CONFLICT (match_id) DO NOTHING
        RETURNING finished_at_utc;
        """;

    private const string ReadMatchSql = """
        SELECT m.room_id, m.winner_id, m.finished_at_utc, s.user_id, s.placement
        FROM agar_match_settlements m JOIN agar_match_standings s USING (match_id)
        WHERE m.match_id = @MatchId;
        """;

    // Lock accounts in one order even when overlapping matches arrive in opposite rank order.
    // A missing account or duplicate operation aborts the entire transaction, including the header.
    private const string ApplyMatchSql = """
        WITH awards AS (
            INSERT INTO agar_match_standings (match_id, user_id, placement, awarded_points)
            SELECT @MatchId, u.user_id, r.placement, r.points
            FROM unnest(@Ids, @Placements, @Points) AS r(id, placement, points)
            JOIN agar_users u ON u.user_id = r.id
            ORDER BY u.user_id COLLATE "C" FOR UPDATE OF u
            RETURNING user_id, awarded_points
        ), receipts AS (
            INSERT INTO agar_user_settlements (user_id, settlement_id)
            SELECT user_id, 'match:' || @MatchId || ':win' FROM awards WHERE user_id = @WinnerUserId
            UNION ALL
            SELECT user_id, 'match:' || @MatchId || ':points' FROM awards WHERE awarded_points > 0
        ), weekly AS (
            INSERT INTO agar_weekly_scores (period_start, user_id, victory_points)
            SELECT CAST(@Period AS date), user_id, awarded_points FROM awards WHERE awarded_points > 0
            ON CONFLICT (period_start, user_id) DO UPDATE
            SET victory_points = agar_weekly_scores.victory_points + EXCLUDED.victory_points
        ), invalidate AS (
            -- Lifetime wins can break ties in another week, so rotate one shared board revision.
            UPDATE agar_leaderboard_calendar SET revision = gen_random_uuid()
            WHERE singleton AND EXISTS (SELECT 1 FROM awards WHERE awarded_points > 0)
        )
        UPDATE agar_users u
        SET win_count = GREATEST(0, u.win_count) + CASE WHEN u.user_id = @WinnerUserId THEN 1 ELSE 0 END,
            updated_at_utc = CURRENT_TIMESTAMP
        FROM awards a WHERE u.user_id = a.user_id;
        """;

    internal async ValueTask<RoomSettlementResult> CommitMatchAsync(
        RoomMatchCompletion match, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(match.MatchId);
        ArgumentException.ThrowIfNullOrWhiteSpace(match.RoomId);
        if (match.Results.Count == 0)
            throw new ArgumentException("A match requires human participants.", nameof(match));

        var receipt = new RoomSettlementResult
        {
            RoomId = match.RoomId,
            SettlementId = $"match:{match.MatchId}",
            WinnerUserId = match.WinnerUserId
        };
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        CommandDefinition Command(string sql, object args) =>
            new(sql, args, transaction, cancellationToken: cancellationToken);

        var committedAt = await connection.QuerySingleOrDefaultAsync<DateTime?>(Command(ClaimMatchSql, new
        {
            match.MatchId, match.RoomId, match.WinnerUserId, match.FinishedAtUtc
        })).ConfigureAwait(false);
        if (committedAt is null)
        {
            // Use a fresh READ COMMITTED snapshot after a concurrent insert wins.
            var rows = (await connection.QueryAsync<(string Room, string Winner, DateTime Finished, string User, int Rank)>(
                Command(ReadMatchSql, new { match.MatchId })).ConfigureAwait(false)).AsList();
            if (rows.Count == 0)
            {
                receipt.Message = "A legacy settlement requires reconciliation.";
                return receipt;
            }

            var committed = rows[0];
            // Frames, mass and report time are not part of the award decision.
            if (committed.Room != match.RoomId || committed.Winner != match.WinnerUserId ||
                !rows.Select(row => (row.User, row.Rank)).OrderBy(row => row.User, StringComparer.Ordinal)
                    .SequenceEqual(match.Results.Select(r => (r.UserId, r.Rank)).OrderBy(r => r.UserId, StringComparer.Ordinal)))
            {
                receipt.Message = "The reported standings conflict with the committed match.";
                return receipt;
            }

            receipt.AlreadyApplied = true;
            receipt.UpdatedAtUtc = committed.Finished;
        }
        else
        {
            var affected = await connection.ExecuteAsync(Command(ApplyMatchSql, new
            {
                match.MatchId,
                match.WinnerUserId,
                Period = PeriodAt(committedAt.Value),
                Ids = match.Results.Select(r => r.UserId).ToArray(),
                Placements = match.Results.Select(r => r.Rank).ToArray(),
                Points = match.Results.Select(r => VictoryPointAwards.GetPointsForRank(r.Rank)).ToArray()
            })).ConfigureAwait(false);
            if (affected != match.Results.Count)
                throw new InvalidOperationException("A match participant no longer has an account.");
            receipt.UpdatedAtUtc = committedAt.Value;
        }

        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        receipt.Succeeded = true;
        return receipt;
    }
}
