using System.Data;
using System.Text.Json;
using Npgsql;
using NpgsqlTypes;

namespace Lakona.Game.Cluster.Membership;

internal sealed class PostgresMembershipTable : IMembershipTable, IAsyncDisposable
{
    private const string SchemaMarker = "lakona-membership-schema:2";
    private const string ValidateSchemaSql = """
        SELECT singleton, incarnation, build_tag, version, next_generation
        FROM lakona_membership_cluster
        WHERE FALSE;

        SELECT node_id, node_incarnation, generation, status, entry_version,
               i_am_alive, payload
        FROM lakona_membership_member
        WHERE FALSE;

        SELECT cluster_incarnation, node_id, generation
        FROM lakona_membership_generation WHERE FALSE;
        """;

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private readonly NpgsqlDataSource dataSource;
    private readonly SemaphoreSlim schemaGate = new(1, 1);
    private volatile bool schemaValidated;

    public PostgresMembershipTable(NpgsqlDataSource dataSource) =>
        this.dataSource = dataSource ?? throw new ArgumentNullException(nameof(dataSource));

    public async ValueTask<MembershipTableGeneration> AllocateGenerationAsync(
        string buildTag,
        CancellationToken cancellationToken = default)
    {
        buildTag = new ClusterBuildTag(buildTag).Value;
        await ValidateSchemaAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await using (var create = new NpgsqlCommand(
            "INSERT INTO lakona_membership_cluster(singleton, incarnation, build_tag, version, next_generation) VALUES (TRUE, $1, NULL, 0, 1) ON CONFLICT (singleton) DO NOTHING;",
            connection,
            transaction))
        {
            create.Parameters.AddWithValue(Guid.NewGuid());
            await create.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        string? clusterBuildTag;
        await using (var metadata = new NpgsqlCommand(
            "SELECT build_tag FROM lakona_membership_cluster WHERE singleton FOR UPDATE;",
            connection,
            transaction))
        {
            var value = await metadata.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
            clusterBuildTag = value is null or DBNull ? null : (string)value;
        }

        if (clusterBuildTag is null)
        {
            await using var liveMembers = new NpgsqlCommand(
                "SELECT EXISTS (SELECT 1 FROM lakona_membership_member WHERE status <> 3);",
                connection,
                transaction);
            if (await liveMembers.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is true)
            {
                throw new ClusterMembershipFencedException(
                    $"Membership metadata has no BuildTag while live members exist; node BuildTag '{buildTag}' cannot claim this cluster.");
            }

            await using var establish = new NpgsqlCommand(
                "UPDATE lakona_membership_cluster SET build_tag = $1 WHERE singleton;",
                connection,
                transaction);
            establish.Parameters.AddWithValue(buildTag);
            await establish.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
        else if (!string.Equals(clusterBuildTag, buildTag, StringComparison.Ordinal))
        {
            throw new ClusterMembershipFencedException(
                $"Node BuildTag '{buildTag}' cannot join cluster BuildTag '{clusterBuildTag}'. " +
                "Deploy incompatible BuildTags to separate environments.");
        }

        await using var allocate = new NpgsqlCommand(
            "UPDATE lakona_membership_cluster SET next_generation = next_generation + 1 WHERE singleton AND next_generation < 9223372036854775807 RETURNING incarnation, next_generation - 1;",
            connection,
            transaction);
        await using var reader = await allocate.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            throw new InvalidOperationException("Membership generation is exhausted.");
        }

        var result = new MembershipTableGeneration(
            new ClusterIncarnationId(reader.GetGuid(0)),
            reader.GetInt64(1));
        await reader.DisposeAsync().ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return result;
    }

    public async ValueTask<MembershipTableSnapshot> ReadOrCreateAsync(
        CancellationToken cancellationToken = default)
    {
        await ValidateSchemaAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken).ConfigureAwait(false);

        await using (var create = new NpgsqlCommand(
            "INSERT INTO lakona_membership_cluster(singleton, incarnation, build_tag, version, next_generation) VALUES (TRUE, $1, NULL, 0, 1) ON CONFLICT (singleton) DO NOTHING;",
            connection,
            transaction))
        {
            create.Parameters.AddWithValue(Guid.NewGuid());
            await create.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        ClusterIncarnationId cluster;
        string? buildTag;
        MembershipViewId version;
        await using (var metadata = new NpgsqlCommand(
            "SELECT incarnation, build_tag, version FROM lakona_membership_cluster WHERE singleton FOR SHARE;",
            connection,
            transaction))
        {
            await using var reader = await metadata.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                throw new InvalidOperationException("Membership cluster metadata disappeared during a transactional read.");
            }

            cluster = new ClusterIncarnationId(reader.GetGuid(0));
            buildTag = reader.IsDBNull(1) ? null : reader.GetString(1);
            version = new MembershipViewId(reader.GetInt64(2));
        }

        var entries = new List<MembershipTableEntry>();
        await using (var rows = new NpgsqlCommand(
            "SELECT node_id, node_incarnation, status, entry_version, i_am_alive, payload::text, generation FROM lakona_membership_member ORDER BY node_id, node_incarnation;",
            connection,
            transaction))
        {
            await using var reader = await rows.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                entries.Add(DeserializeEntry(cluster, reader));
            }
        }

        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return new MembershipTableSnapshot(cluster, buildTag, version, entries);
    }

    public async ValueTask<bool> TryInsertAsync(
        MembershipTableEntry entry,
        MembershipViewId expectedVersion,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(entry);
        if (entry.Version != 1 || entry.Status != MembershipTableStatus.Joining)
        {
            return false;
        }

        await ValidateSchemaAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!await TryAdvanceVersionAsync(
                    connection,
                    transaction,
                    entry.Reference.Cluster,
                    expectedVersion,
                    cancellationToken).ConfigureAwait(false))
            {
                await transaction.RollbackAsync(cancellationToken).ConfigureAwait(false);
                return false;
            }

            await using var command = new NpgsqlCommand(
                "INSERT INTO lakona_membership_member(node_id, node_incarnation, status, entry_version, i_am_alive, payload, generation) VALUES ($1, $2, $3, $4, $5, $6, $7);",
                connection,
                transaction);
            AddEntryParameters(command, entry);
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            await RecordGenerationAsync(connection, transaction, entry, cancellationToken).ConfigureAwait(false);
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (PostgresException exception) when (exception.SqlState == PostgresErrorCodes.UniqueViolation)
        {
            await transaction.RollbackAsync(cancellationToken).ConfigureAwait(false);
            return false;
        }
    }

    public async ValueTask<bool> TryUpdateAsync(
        MembershipTableEntry entry,
        long expectedEntryVersion,
        MembershipViewId expectedVersion,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(entry);
        if (expectedEntryVersion == long.MaxValue || entry.Version != expectedEntryVersion + 1)
        {
            return false;
        }

        await ValidateSchemaAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        if (!await TryAdvanceVersionAsync(
                connection,
                transaction,
                entry.Reference.Cluster,
                expectedVersion,
                cancellationToken).ConfigureAwait(false))
        {
            await transaction.RollbackAsync(cancellationToken).ConfigureAwait(false);
            return false;
        }

        await using var command = new NpgsqlCommand(
            """
            UPDATE lakona_membership_member
            SET status = $3, entry_version = $4, payload = $6
            WHERE node_id = $1 AND node_incarnation = $2
              AND generation = $7 AND entry_version = $8
              AND ($3 <> 3 OR i_am_alive = $5)
              AND ((status = 0 AND $3 IN (0, 1, 3))
                OR (status = 1 AND $3 IN (1, 2, 3))
                OR (status = 2 AND $3 IN (2, 3)));
            """,
            connection,
            transaction);
        AddEntryParameters(command, entry);
        command.Parameters.AddWithValue(expectedEntryVersion);
        if (await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) != 1)
        {
            await transaction.RollbackAsync(cancellationToken).ConfigureAwait(false);
            return false;
        }

        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return true;
    }

    public async ValueTask<bool> TryReplaceAsync(
        NodeReference previous,
        long expectedPreviousVersion,
        MembershipTableEntry replacement,
        MembershipViewId expectedVersion,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(previous);
        ArgumentNullException.ThrowIfNull(replacement);
        if (previous.Cluster != replacement.Reference.Cluster
            || previous.Node != replacement.Reference.Node
            || previous == replacement.Reference
            || expectedPreviousVersion == long.MaxValue
            || replacement.Version != 1
            || replacement.Status != MembershipTableStatus.Joining)
        {
            return false;
        }

        await ValidateSchemaAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!await TryAdvanceVersionAsync(
                    connection,
                    transaction,
                    replacement.Reference.Cluster,
                    expectedVersion,
                    cancellationToken).ConfigureAwait(false))
            {
                await transaction.RollbackAsync(cancellationToken).ConfigureAwait(false);
                return false;
            }

            await using (var fence = new NpgsqlCommand(
                "UPDATE lakona_membership_member SET status = 3, entry_version = entry_version + 1 WHERE node_id = $1 AND node_incarnation = $2 AND entry_version = $3 AND generation < $4 AND status <> 3;",
                connection,
                transaction))
            {
                fence.Parameters.AddWithValue(previous.Node.Value);
                fence.Parameters.AddWithValue(previous.Incarnation.Value);
                fence.Parameters.AddWithValue(expectedPreviousVersion);
                fence.Parameters.AddWithValue(replacement.Generation);
                if (await fence.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) != 1)
                {
                    await transaction.RollbackAsync(cancellationToken).ConfigureAwait(false);
                    return false;
                }
            }

            await using (var insert = new NpgsqlCommand(
                "INSERT INTO lakona_membership_member(node_id, node_incarnation, status, entry_version, i_am_alive, payload, generation) VALUES ($1, $2, $3, $4, $5, $6, $7);",
                connection,
                transaction))
            {
                AddEntryParameters(insert, replacement);
                await insert.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            await RecordGenerationAsync(connection, transaction, replacement, cancellationToken).ConfigureAwait(false);
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (PostgresException exception) when (exception.SqlState == PostgresErrorCodes.UniqueViolation)
        {
            await transaction.RollbackAsync(cancellationToken).ConfigureAwait(false);
            return false;
        }
    }

    public async ValueTask<bool> TryUpdateIAmAliveAsync(
        NodeReference reference,
        DateTimeOffset timestamp,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(reference);
        await ValidateSchemaAsync(cancellationToken).ConfigureAwait(false);
        await using var command = dataSource.CreateCommand(
            """
            UPDATE lakona_membership_member SET i_am_alive = $3
            WHERE node_id = $1 AND node_incarnation = $2 AND status <> 3 AND i_am_alive < $3
              AND EXISTS (SELECT 1 FROM lakona_membership_cluster WHERE singleton AND incarnation = $4);
            """);
        command.Parameters.AddWithValue(reference.Node.Value);
        command.Parameters.AddWithValue(reference.Incarnation.Value);
        command.Parameters.AddWithValue(timestamp);
        command.Parameters.AddWithValue(reference.Cluster.Value);
        return await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) == 1;
    }

    public async ValueTask<int> CleanupDefunctAsync(
        DateTimeOffset before,
        int maximumRows,
        CancellationToken cancellationToken = default)
    {
        if (maximumRows <= 0) throw new ArgumentOutOfRangeException(nameof(maximumRows));
        await ValidateSchemaAsync(cancellationToken).ConfigureAwait(false);
        await using var command = dataSource.CreateCommand(
            """
            DELETE FROM lakona_membership_member
            WHERE ctid IN (
                SELECT ctid
                FROM lakona_membership_member
                WHERE status = 3 AND i_am_alive < $1
                ORDER BY i_am_alive
                LIMIT $2
                FOR UPDATE SKIP LOCKED
            );
            """);
        command.Parameters.AddWithValue(before);
        command.Parameters.AddWithValue(maximumRows);
        return await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private async ValueTask ValidateSchemaAsync(CancellationToken cancellationToken)
    {
        if (schemaValidated) return;
        await schemaGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (schemaValidated) return;
            await using var connection = await dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                // Check data access before metadata. An inaccessible object may
                // be absent from the catalog returned to the runtime account.
                await using (var command = new NpgsqlCommand(ValidateSchemaSql, connection))
                {
                    await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                }
                await using var marker = new NpgsqlCommand(
                    "SELECT obj_description('lakona_membership_cluster'::regclass, 'pg_class');",
                    connection);
                var value = await marker.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
                if (!string.Equals(value as string, SchemaMarker, StringComparison.Ordinal))
                {
                    throw new MembershipSchemaException(
                        "Lakona PostgreSQL Membership schema marker is missing or incompatible. " +
                        $"Expected '{SchemaMarker}'. Verify the target schema and inspect " +
                        "database/postgresql/membership.sql before upgrading offline.",
                        new InvalidOperationException("Membership schema marker mismatch."));
                }
                schemaValidated = true;
            }
            catch (PostgresException exception) when (exception.SqlState == PostgresErrorCodes.InsufficientPrivilege)
            {
                throw new MembershipSchemaException(
                    "Lakona PostgreSQL Membership access denied. Check the runtime account's schema USAGE and table grants. " +
                    "It needs SELECT, INSERT and UPDATE on the three Membership tables and DELETE on lakona_membership_member.",
                    exception);
            }
            catch (PostgresException exception) when (exception.SqlState is
                PostgresErrorCodes.UndefinedTable or PostgresErrorCodes.UndefinedColumn)
            {
                throw new MembershipSchemaException(
                    "A required Lakona PostgreSQL Membership table or column is missing. " +
                    "Check the selected schema and search path before applying database/postgresql/membership.sql offline with a deployment account.",
                    exception);
            }
        }
        finally
        {
            schemaGate.Release();
        }
    }

    // The view, replacement and generation record commit in one transaction.
    private static async ValueTask RecordGenerationAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        MembershipTableEntry entry,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            """
            INSERT INTO lakona_membership_generation(cluster_incarnation, node_id, generation)
            VALUES ($1, $2, $3)
            ON CONFLICT (cluster_incarnation, node_id) DO UPDATE
            SET generation = EXCLUDED.generation
            WHERE lakona_membership_generation.generation < EXCLUDED.generation;
            """, connection, transaction);
        command.Parameters.AddWithValue(entry.Reference.Cluster.Value);
        command.Parameters.AddWithValue(entry.Reference.Node.Value);
        command.Parameters.AddWithValue(entry.Generation);
        if (await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) != 1)
            throw new ClusterMembershipFencedException(
                $"Node '{entry.Reference.Node.Value}' has already committed this or a newer generation.");
    }

    private static async ValueTask<bool> TryAdvanceVersionAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        ClusterIncarnationId cluster,
        MembershipViewId expectedVersion,
        CancellationToken cancellationToken)
    {
        if (expectedVersion.Value == long.MaxValue)
        {
            throw new InvalidOperationException("Membership table version is exhausted.");
        }

        await using var command = new NpgsqlCommand(
            "UPDATE lakona_membership_cluster SET version = version + 1 WHERE singleton AND incarnation = $1 AND version = $2;",
            connection,
            transaction);
        command.Parameters.AddWithValue(cluster.Value);
        command.Parameters.AddWithValue(expectedVersion.Value);
        return await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) == 1;
    }

    private static void AddEntryParameters(NpgsqlCommand command, MembershipTableEntry entry)
    {
        command.Parameters.AddWithValue(entry.Reference.Node.Value);
        command.Parameters.AddWithValue(entry.Reference.Incarnation.Value);
        command.Parameters.AddWithValue((short)entry.Status);
        command.Parameters.AddWithValue(entry.Version);
        command.Parameters.AddWithValue(entry.IAmAliveTime);
        command.Parameters.AddWithValue(NpgsqlDbType.Jsonb, JsonSerializer.Serialize(ToPayload(entry), JsonOptions));
        command.Parameters.AddWithValue(entry.Generation);
    }

    private static MembershipTableEntry DeserializeEntry(ClusterIncarnationId cluster, NpgsqlDataReader reader)
    {
        var payload = JsonSerializer.Deserialize<EntryPayload>(reader.GetString(5), JsonOptions)
            ?? throw new InvalidOperationException("Membership row payload is empty.");
        return new MembershipTableEntry(
            new NodeReference(cluster, new NodeId(reader.GetString(0)), new NodeIncarnationId(reader.GetGuid(1))),
            (MembershipTableStatus)reader.GetInt16(2),
            new NodeEndpoint(payload.Endpoint, payload.EndpointMetadata),
            reader.GetInt64(3),
            reader.GetFieldValue<DateTimeOffset>(4),
            payload.Labels,
            payload.ActorHosts.Select(static value => new NodeActorHostDescriptor(value.Actor, value.PolicyHash, value.HotfixVersion, value.Metadata)).ToArray(),
            payload.StartupActors.Select(static value => new StartupActorDescriptor(value.Actor, value.PolicyHash, value.HotfixVersion, value.Metadata)).ToArray(),
            payload.SuspectVotes.Select(value => new MembershipSuspectVote(
                new NodeReference(cluster, new NodeId(value.NodeId), new NodeIncarnationId(value.Incarnation)), value.Timestamp)).ToArray(),
            payload.StartTime,
            reader.GetInt64(6));
    }

    private static EntryPayload ToPayload(MembershipTableEntry entry) => new()
    {
        Endpoint = entry.ClusterEndpoint.Address,
        StartTime = entry.StartTime,
        EndpointMetadata = entry.ClusterEndpoint.Metadata,
        Labels = entry.Labels,
        ActorHosts = entry.ActorHosts.Select(static value => new ActorPayload(value.Actor, value.PolicyHash, value.HotfixVersion, value.Metadata)).ToArray(),
        StartupActors = entry.StartupActors.Select(static value => new ActorPayload(value.Actor, value.PolicyHash, value.HotfixVersion, value.Metadata)).ToArray(),
        SuspectVotes = entry.SuspectVotes.Select(static value => new VotePayload(value.Observer.Node.Value, value.Observer.Incarnation.Value, value.Timestamp)).ToArray()
    };

    public ValueTask DisposeAsync() => dataSource.DisposeAsync();

    private sealed class EntryPayload
    {
        public string Endpoint { get; set; } = "";
        public DateTimeOffset StartTime { get; set; }
        public IReadOnlyDictionary<string, string> EndpointMetadata { get; set; } = new Dictionary<string, string>();
        public IReadOnlyDictionary<string, string> Labels { get; set; } = new Dictionary<string, string>();
        public IReadOnlyList<ActorPayload> ActorHosts { get; set; } = [];
        public IReadOnlyList<ActorPayload> StartupActors { get; set; } = [];
        public IReadOnlyList<VotePayload> SuspectVotes { get; set; } = [];
    }

    private sealed record ActorPayload(string Actor, string PolicyHash, string HotfixVersion, IReadOnlyDictionary<string, string> Metadata);
    private sealed record VotePayload(string NodeId, Guid Incarnation, DateTimeOffset Timestamp);
}
