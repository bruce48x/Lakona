using Lakona.Game.Cluster.Membership;
using MySqlConnector;
using Xunit;

namespace Lakona.Game.Cluster.Tests;

[Trait("Category", "MySqlIntegration")]
public sealed class MySqlMembershipTableTests : MembershipTableContractTests
{
    private const string ConnectionEnvironmentVariable = "LAKONA_TEST_MYSQL_CONNECTION";
    private string? adminConnectionString;
    private string? databaseName;

    private protected override async ValueTask<IMembershipTable?> CreateTableAsync() =>
        await CreateIsolatedTableAsync(applySchema: true);

    [Fact]
    public async Task MembershipSchemaCanBeAppliedMoreThanOnce()
    {
        var table = await CreateIsolatedTableAsync(applySchema: true);
        if (table is null) return;
        try
        {
            var first = await table.AllocateGenerationAsync("Release1", TestContext.Current.CancellationToken);
            await ApplyMembershipSchemaAsync();
            var next = await table.AllocateGenerationAsync("Release1", TestContext.Current.CancellationToken);
            Assert.Equal(first.Cluster, next.Cluster);
            Assert.Equal(first.Value + 1, next.Value);
        }
        finally
        {
            await DisposeTableAsync(table);
        }
    }

    [Fact]
    public async Task MissingSchemaFailsWithDeploymentInstructions()
    {
        var table = await CreateIsolatedTableAsync(applySchema: false);
        if (table is null) return;
        try
        {
            var exception = await Assert.ThrowsAsync<MembershipSchemaException>(() =>
                table.ReadOrCreateAsync(TestContext.Current.CancellationToken).AsTask());
            Assert.Contains("database/mysql/membership.sql", exception.Message, StringComparison.Ordinal);
        }
        finally
        {
            await DisposeTableAsync(table);
        }
    }

    [Theory]
    [InlineData("ordinary", false)]
    [InlineData("ordinary", true)]
    [InlineData("reversed", false)]
    [InlineData("reversed", true)]
    [InlineData("virtual", false)]
    [InlineData("case-insensitive", false)]
    [InlineData("wrong-column", false)]
    [InlineData("prefix", false)]
    [InlineData("composite", false)]
    [InlineData("not-unique", false)]
    public async Task LiveNodeDriftIsRejectedBeforeReinstallOrStartup(string fault, bool legacy)
    {
        var table = await CreateIsolatedTableAsync(applySchema: true);
        if (table is null) return;
        try
        {
            var ct = TestContext.Current.CancellationToken;
            var member = new MembershipTableManager(new NodeId("keep-me"), NodeIncarnationId.New(),
                new NodeEndpoint("tcp://127.0.0.1:21001"), new ClusterBuildTag("Release1"),
                table, new ClusterMembershipState());
            var original = await member.JoinAsync(ct);
            var isolated = new MySqlConnectionStringBuilder(adminConnectionString!) { Database = databaseName };
            await using var connection = new MySqlConnection(isolated.ConnectionString);
            await connection.OpenAsync(ct);
            await using var command = connection.CreateCommand();
            const string column = "VARCHAR(128) CHARACTER SET utf8mb4 COLLATE utf8mb4_bin";
            var replacement = fault switch
            {
                "ordinary" => column,
                "reversed" => column + " AS (CASE WHEN status = 3 THEN node_id ELSE NULL END) STORED",
                "virtual" => column + " AS (CASE WHEN status <> 3 THEN node_id ELSE NULL END) VIRTUAL",
                "case-insensitive" => "VARCHAR(128) CHARACTER SET utf8mb4 COLLATE utf8mb4_general_ci " +
                    "AS (CASE WHEN status <> 3 THEN node_id ELSE NULL END) STORED",
                _ => null
            };
            var fields = fault switch
            {
                "wrong-column" => "node_id",
                "prefix" => "live_node_id(10)",
                "composite" => "live_node_id, node_incarnation",
                _ => "live_node_id"
            };
            command.CommandText = "ALTER TABLE lakona_membership_member DROP INDEX ux_lakona_membership_live_node, " +
                (replacement is null ? "" : $"DROP COLUMN live_node_id, ADD COLUMN live_node_id {replacement}, ") +
                $"ADD {(fault == "not-unique" ? "" : "UNIQUE ")}INDEX ux_lakona_membership_live_node ({fields});";
            await command.ExecuteNonQueryAsync(ct);
            if (legacy)
            {
                command.CommandText = """
                    DROP TABLE lakona_membership_generation;
                    ALTER TABLE lakona_membership_cluster COMMENT = 'lakona-membership-schema:1';
                    """;
                await command.ExecuteNonQueryAsync(ct);
            }

            await using var fresh = new MySqlMembershipTable(new MySqlDataSource(isolated.ConnectionString));
            var startup = await Record.ExceptionAsync(() => fresh.AllocateGenerationAsync("Release1", ct).AsTask());
            var install = await Record.ExceptionAsync(ApplyMembershipSchemaAsync);
            command.CommandText = "SELECT node_incarnation FROM lakona_membership_member WHERE node_id = 'keep-me';";
            Assert.Equal(original.Incarnation.Value, Guid.Parse((await command.ExecuteScalarAsync(ct))!.ToString()!));
            command.CommandText = """
                SELECT COUNT(*) FROM information_schema.tables
                WHERE table_schema = DATABASE() AND table_name = 'lakona_membership_generation';
                """;
            Assert.Equal(legacy ? 0L : 1L, Convert.ToInt64(await command.ExecuteScalarAsync(ct)));
            command.CommandText = "SELECT next_generation FROM lakona_membership_cluster;";
            Assert.Equal(2L, await command.ExecuteScalarAsync(ct));
            Assert.IsType<MembershipSchemaException>(startup);
            Assert.Contains("ck_membership_compatible_schema", Assert.IsType<MySqlException>(install).Message);
        }
        finally
        {
            await DisposeTableAsync(table);
        }
    }

    [Fact]
    public async Task PreflightReportsMissingColumnsAndPreservesTheProviderCause()
    {
        var table = await CreateIsolatedTableAsync(applySchema: true);
        if (table is null) return;
        try
        {
            var ct = TestContext.Current.CancellationToken;
            var isolated = new MySqlConnectionStringBuilder(adminConnectionString!) { Database = databaseName };
            await using var connection = new MySqlConnection(isolated.ConnectionString);
            await connection.OpenAsync(ct);
            await using var command = connection.CreateCommand();
            command.CommandText = "ALTER TABLE lakona_membership_member DROP COLUMN payload;";
            await command.ExecuteNonQueryAsync(ct);
            var failure = await Assert.ThrowsAsync<MembershipSchemaException>(() =>
                table.ReadOrCreateAsync(ct).AsTask());
            Assert.Contains("database/mysql/membership.sql", failure.Message, StringComparison.Ordinal);
            Assert.Equal(MySqlErrorCode.BadFieldError, Assert.IsType<MySqlException>(failure.InnerException).ErrorCode);
        }
        finally
        {
            await DisposeTableAsync(table);
        }
    }

    [Fact]
    public async Task PreflightLockTimeoutKeepsItsProviderErrorAndCanBeRetried()
    {
        var table = await CreateIsolatedTableAsync(applySchema: true);
        if (table is null) return;
        try
        {
            var ct = TestContext.Current.CancellationToken;
            var isolated = new MySqlConnectionStringBuilder(adminConnectionString!) { Database = databaseName, Pooling = false };
            await using var runtime = new MySqlMembershipTable(new MySqlDataSourceBuilder(isolated.ConnectionString)
                .UseConnectionOpenedCallback(async (context, token) =>
                {
                    await using var limit = new MySqlCommand("SET SESSION lock_wait_timeout = 1;", context.Connection);
                    await limit.ExecuteNonQueryAsync(token);
                }).Build());
            await using (var blocker = new MySqlConnection(isolated.ConnectionString))
            {
                await blocker.OpenAsync(ct);
                await using var command = new MySqlCommand("LOCK TABLES lakona_membership_member WRITE;", blocker);
                await command.ExecuteNonQueryAsync(ct);
                var failure = await Assert.ThrowsAsync<MySqlException>(() => runtime.ReadOrCreateAsync(ct).AsTask());
                Assert.Equal(MySqlErrorCode.LockWaitTimeout, failure.ErrorCode);
            }
            Assert.Empty((await runtime.ReadOrCreateAsync(ct)).Entries);
        }
        finally
        {
            await DisposeTableAsync(table);
        }
    }

    [Fact]
    public Task HeartbeatRechecksMetadataAfterClusterChange() =>
        VerifyHeartbeatAfterClusterChangeAsync(async (cluster, ct) =>
        {
            var isolated = new MySqlConnectionStringBuilder(adminConnectionString!) { Database = databaseName };
            await using var connection = new MySqlConnection(isolated.ConnectionString);
            await connection.OpenAsync(ct);
            await using var command = new MySqlCommand("UPDATE lakona_membership_cluster SET incarnation = @id;", connection);
            command.Parameters.AddWithValue("@id", cluster.ToString("D"));
            Assert.Equal(1, await command.ExecuteNonQueryAsync(ct));
        });

    [Fact]
    public Task UpgradePreservesGenerationAfterCleanup() =>
        VerifyGenerationUpgradeAsync(async ct =>
        {
            var isolated = new MySqlConnectionStringBuilder(adminConnectionString!) { Database = databaseName };
            await using var connection = new MySqlConnection(isolated.ConnectionString);
            await connection.OpenAsync(ct);
            await using var command = connection.CreateCommand();
            command.CommandText = """
                DROP TABLE lakona_membership_generation;
                ALTER TABLE lakona_membership_cluster COMMENT = 'lakona-membership-schema:1';
                """;
            await command.ExecuteNonQueryAsync(ct);
        }, ApplyMembershipSchemaAsync);

    [Theory]
    [InlineData("partial")]
    [InlineData("missing-index")]
    [InlineData("missing-generation")]
    [InlineData("unknown-marker")]
    public async Task IncompatibleInstallationIsRejectedWithoutChangingStoredData(string fault)
    {
        var partial = fault == "partial";
        var table = await CreateIsolatedTableAsync(applySchema: !partial);
        if (table is null) return;
        try
        {
            var isolated = new MySqlConnectionStringBuilder(adminConnectionString!) { Database = databaseName };
            await using var connection = new MySqlConnection(isolated.ConnectionString);
            var ct = TestContext.Current.CancellationToken;
            await connection.OpenAsync(ct);
            await using var command = connection.CreateCommand();
            if (!partial)
            {
                await table.AllocateGenerationAsync("Release1", ct);
                command.CommandText = fault switch
                {
                    "missing-index" => "DROP INDEX ux_lakona_membership_live_node ON lakona_membership_member;",
                    "missing-generation" => "DROP TABLE lakona_membership_generation;",
                    _ => "ALTER TABLE lakona_membership_cluster COMMENT = 'unknown-format';"
                };
            }
            else
            {
                command.CommandText = """
                    CREATE TABLE lakona_membership_cluster (cluster_id varchar(64) PRIMARY KEY);
                    INSERT INTO lakona_membership_cluster VALUES ('keep-me');
                    """;
            }
            await command.ExecuteNonQueryAsync(ct);

            var error = await Assert.ThrowsAsync<MySqlException>(ApplyMembershipSchemaAsync);
            Assert.Contains("ck_membership_compatible_schema", error.Message);
            command.CommandText = partial
                ? "SELECT cluster_id FROM lakona_membership_cluster;"
                : "SELECT build_tag FROM lakona_membership_cluster;";
            Assert.Equal(partial ? "keep-me" : "Release1", await command.ExecuteScalarAsync(ct));
            if (fault == "unknown-marker")
            {
                command.CommandText = "SELECT table_comment FROM information_schema.tables WHERE table_schema = DATABASE() AND table_name = 'lakona_membership_cluster';";
                Assert.Equal("unknown-format", await command.ExecuteScalarAsync(ct));
            }
        }
        finally
        {
            await DisposeTableAsync(table);
        }
    }

    private async ValueTask<MySqlMembershipTable?> CreateIsolatedTableAsync(bool applySchema)
    {
        adminConnectionString = MembershipIntegrationTestEnvironment.RequireConnectionString(
            ConnectionEnvironmentVariable);

        databaseName = $"lakona_membership_test_{Guid.NewGuid():N}";
        await using (var connection = new MySqlConnection(adminConnectionString))
        {
            await connection.OpenAsync(TestContext.Current.CancellationToken);
            await using var command = new MySqlCommand(
                $"CREATE DATABASE `{databaseName}` CHARACTER SET utf8mb4 COLLATE utf8mb4_bin;",
                connection);
            await command.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
        }

        var isolated = new MySqlConnectionStringBuilder(adminConnectionString) { Database = databaseName };
        var table = new MySqlMembershipTable(new MySqlDataSource(isolated.ConnectionString));
        if (applySchema) await ApplyMembershipSchemaAsync();
        return table;
    }

    private async Task ApplyMembershipSchemaAsync()
    {
        var isolated = new MySqlConnectionStringBuilder(adminConnectionString!) { Database = databaseName };
        var sql = await MembershipIntegrationTestEnvironment.ReadInstallerAsync(
            "MySql", "mysql/membership.sql", TestContext.Current.CancellationToken);
        await using var connection = new MySqlConnection(isolated.ConnectionString);
        await connection.OpenAsync(TestContext.Current.CancellationToken);
        await using var command = new MySqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
    }

    private protected override async ValueTask DisposeTableAsync(IMembershipTable table)
    {
        await base.DisposeTableAsync(table);
        if (adminConnectionString is null || databaseName is null) return;
        await using var connection = new MySqlConnection(adminConnectionString);
        await connection.OpenAsync(CancellationToken.None);
        await using var command = new MySqlCommand($"DROP DATABASE `{databaseName}`;", connection);
        await command.ExecuteNonQueryAsync(CancellationToken.None);
    }
}
