using System.Data.Common;
using System.Net;
using System.Net.Sockets;
using Lakona.Game.Cluster.Membership;
using MySqlConnector;
using Npgsql;
using Xunit;

namespace Lakona.Game.Cluster.Tests;

public sealed class RelationalMembershipPreflightTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Refused_connections_keep_the_provider_error_and_preflight_is_cancelable(bool mysql)
    {
        using var endpoint = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        endpoint.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        // Keep the port reserved, without listening or depending on any database.
        var port = ((IPEndPoint)endpoint.LocalEndPoint!).Port;
        IMembershipTable table = mysql
            ? new MySqlMembershipTable(new MySqlDataSource(new MySqlConnectionStringBuilder
            {
                Server = "127.0.0.1", Port = (uint)port, UserID = "test", Pooling = false, ConnectionTimeout = 2
            }.ConnectionString))
            : new PostgresMembershipTable(NpgsqlDataSource.Create(new NpgsqlConnectionStringBuilder
            {
                Host = "127.0.0.1", Port = port, Username = "test", Pooling = false, Timeout = 2
            }.ConnectionString));
        await using var lifetime = (IAsyncDisposable)table;

        using var canceled = new CancellationTokenSource();
        canceled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            table.AllocateGenerationAsync("Release1", canceled.Token).AsTask());
        var error = await Assert.ThrowsAnyAsync<DbException>(() =>
            table.AllocateGenerationAsync("Release1", TestContext.Current.CancellationToken).AsTask());
        if (mysql) Assert.IsType<MySqlException>(error);
        else Assert.IsType<NpgsqlException>(error);
        Assert.True(error.IsTransient);
        Assert.DoesNotContain("membership.sql", error.Message, StringComparison.OrdinalIgnoreCase);
    }
}
