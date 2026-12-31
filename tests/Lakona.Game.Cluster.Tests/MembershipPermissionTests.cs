using System.Data.Common;
using System.Security.Cryptography;
using Lakona.Game.Cluster.Membership;
using MySqlConnector;
using Npgsql;
using Xunit;

namespace Lakona.Game.Cluster.Tests;

// These tests need an isolated instance with permission to manage temporary
// accounts. They are separate from the regular provider contract.
[Trait("Category", "MembershipPermissions")]
public sealed class MembershipPermissionTests
{
    [Fact]
    public Task PostgreSQL_runtime_grants() => VerifyGrantsAsync(mysql: false);

    [Fact]
    public Task MySQL_runtime_grants() => VerifyGrantsAsync(mysql: true);

    private static async Task VerifyGrantsAsync(bool mysql)
    {
        if (Environment.GetEnvironmentVariable("LAKONA_TEST_MEMBERSHIP_PERMISSIONS") != "true")
            Assert.Skip("Enable LAKONA_TEST_MEMBERSHIP_PERMISSIONS on disposable database instances only.");
        var connection = MembershipIntegrationTestEnvironment.RequireConnectionString(
            mysql ? "LAKONA_TEST_MYSQL_CONNECTION" : "LAKONA_TEST_POSTGRES_CONNECTION");
        var ct = TestContext.Current.CancellationToken;
        var role = "lk" + Guid.NewGuid().ToString("N")[..24];
        var area = "membership_" + role;
        var password = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        var account = mysql ? $"'{role}'@'%'" : role;
        var create = mysql ? $"CREATE USER {account} IDENTIFIED BY '{password}'"
            : $"CREATE ROLE {account} LOGIN PASSWORD '{password}'";
        var storage = mysql ? "DATABASE" : "SCHEMA";
        await using DbConnection admin = mysql ? new MySqlConnection(connection) : new NpgsqlConnection(connection);
        await admin.OpenAsync(ct);
        await ExecuteAsync(admin, create, ct);
        try
        {
            await ExecuteAsync(admin, $"CREATE {storage} {area};", ct);
            try
            {
                var isolated = mysql
                    ? new MySqlConnectionStringBuilder(connection) { Database = area, Pooling = false }.ConnectionString
                    : new NpgsqlConnectionStringBuilder(connection) { SearchPath = area, Pooling = false }.ConnectionString;
                var script = await MembershipIntegrationTestEnvironment.ReadInstallerAsync(
                    mysql ? "MySql" : "Postgres", mysql ? "mysql/membership.sql" : "postgresql/membership.sql", ct);
                await using DbConnection deployment = mysql ? new MySqlConnection(isolated) : new NpgsqlConnection(isolated);
                await deployment.OpenAsync(ct);
                await ExecuteAsync(deployment, script, ct);
                if (!mysql) await ExecuteAsync(admin, $"GRANT USAGE ON SCHEMA {area} TO {account};", ct);
                await ExecuteAsync(admin, $"GRANT SELECT ON {area}.lakona_membership_member TO {account};", ct);

                IMembershipTable runtime = mysql
                    ? new MySqlMembershipTable(new MySqlDataSource(new MySqlConnectionStringBuilder(isolated)
                        { UserID = role, Password = password }.ConnectionString))
                    : new PostgresMembershipTable(NpgsqlDataSource.Create(new NpgsqlConnectionStringBuilder(isolated)
                        { Username = role, Password = password }.ConnectionString));
                await using var lifetime = (IAsyncDisposable)runtime;
                var denied = await Assert.ThrowsAsync<MembershipSchemaException>(() =>
                    runtime.ReadOrCreateAsync(ct).AsTask());
                Assert.Contains("access denied", denied.Message, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain("membership.sql", denied.Message);
                if (mysql)
                    Assert.Equal(MySqlErrorCode.TableAccessDenied, Assert.IsType<MySqlException>(denied.InnerException).ErrorCode);
                else
                    Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, Assert.IsType<PostgresException>(denied.InnerException).SqlState);

                foreach (var table in new[] { "cluster", "member", "generation" })
                {
                    var grants = "SELECT, INSERT, UPDATE" + (table == "member" ? ", DELETE" : "");
                    await ExecuteAsync(admin, $"GRANT {grants} ON {area}.lakona_membership_{table} TO {account};", ct);
                }

                var manager = new MembershipTableManager(new NodeId("restricted"), NodeIncarnationId.New(),
                    new NodeEndpoint("tcp://127.0.0.1:21001"), new ClusterBuildTag("Test"),
                    runtime, new ClusterMembershipState());
                await manager.JoinAsync(ct);
                await manager.ActivateAsync(null, [], [], ct);
                await manager.UpdateIAmAliveAsync(ct);
                await manager.MarkStoppingAsync(ct);
                await manager.MarkDeadAsync(ct);
                Assert.Equal(1, await runtime.CleanupDefunctAsync(DateTimeOffset.UtcNow.AddDays(1), 1, ct));
                Assert.Empty((await runtime.ReadOrCreateAsync(ct)).Entries);
            }
            finally
            {
                await ExecuteAsync(admin, $"DROP {storage} {area}" + (mysql ? ";" : " CASCADE;"), CancellationToken.None);
            }
        }
        finally
        {
            await ExecuteAsync(admin, $"DROP USER {account};", CancellationToken.None);
        }
    }

    private static async Task ExecuteAsync(DbConnection connection, string sql, CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync(ct);
    }
}
