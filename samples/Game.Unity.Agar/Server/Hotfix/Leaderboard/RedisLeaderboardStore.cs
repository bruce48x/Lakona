using System.Text.Json;
using StackExchange.Redis;
using Lakona.Game.Server;
using Lakona.Game.Server.Hotfix.Abstractions;
using Microsoft.Extensions.Configuration;
using Server.App.Infrastructure.Redis;
using Server.App.Leaderboard;

namespace Server.Hotfix.Leaderboard;

[HotfixComponent]
[NodeRole("data")]
public sealed class RedisLeaderboardStore(RedisLeaderboardState state, IConfiguration configuration)
{
    private IDatabase Database => (state.Connection
        ?? throw new InvalidOperationException("Leaderboard component has not started.")).GetDatabase();

    [ComponentStart]
    public async ValueTask StartAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var name = configuration["Agar:Persistence:Redis:ConnectionStringName"] ?? "AgarGameRedis";
        var connectionString = configuration.GetConnectionString(name);
        if (string.IsNullOrWhiteSpace(connectionString))
            throw new InvalidOperationException($"ConnectionStrings:{name} is required on data nodes.");
        var options = ConfigurationOptions.Parse(connectionString);
        options.AbortOnConnectFail = true;
        ConnectionMultiplexer? candidate = null;
        try
        {
            // ConnectAsync has its own finite timeout. Await completion so cancellation cannot orphan a connection.
            candidate = await ConnectionMultiplexer.ConnectAsync(options).ConfigureAwait(false);
            _ = await candidate.GetDatabase().PingAsync().ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            var prefix = configuration["Agar:Persistence:Redis:KeyPrefix"];
            state.KeyPrefix = string.IsNullOrWhiteSpace(prefix) ? "agar" : prefix.Trim();
            state.Connection = candidate;
            candidate = null;
        }
        catch (Exception startupError)
        {
            try { candidate?.Dispose(); }
            catch (Exception cleanupError)
            {
                throw new AggregateException("Redis startup and candidate cleanup failed.", startupError, cleanupError);
            }
            throw;
        }
    }

    [ComponentStop]
    public async ValueTask StopAsync(CancellationToken cancellationToken)
    {
        if (state.Connection is { } connection)
            await connection.CloseAsync(allowCommandsToComplete: true).ConfigureAwait(false);
        // The stable state owns final disposal, after all component Stop hooks.
    }

    // Revisions isolate delayed writers. Expiration bounds storage for superseded views.
    internal string SnapshotKey(string period, Guid revision) =>
        $"{state.KeyPrefix}:leaderboard:weekly:{period}:{revision:N}";

    internal async Task<LeaderboardSnapshot?> TryReadAsync(string period, Guid revision)
    {
        var value = await Database.StringGetAsync(SnapshotKey(period, revision)).ConfigureAwait(false);
        if (!value.HasValue)
            return null;
        var snapshot = JsonSerializer.Deserialize<LeaderboardSnapshot>((byte[])value!);
        if (snapshot?.PeriodStartLocalDate != period || snapshot?.Entries == null ||
            snapshot.Entries.Count > LeaderboardRankingPolicy.MaximumEntries ||
            snapshot.Entries.Where((entry, index) => entry is null || entry.Rank != index + 1 ||
                string.IsNullOrWhiteSpace(entry.PlayerId) || entry.VictoryPoints <= 0 || entry.WinCount < 0).Any())
            return null;
        return snapshot;
    }

    internal async Task WriteAsync(Guid revision, LeaderboardSnapshot snapshot)
    {
        await Database.StringSetAsync(
            SnapshotKey(snapshot.PeriodStartLocalDate, revision),
            JsonSerializer.SerializeToUtf8Bytes(snapshot),
            expiry: TimeSpan.FromMinutes(1)).ConfigureAwait(false);
    }
}
