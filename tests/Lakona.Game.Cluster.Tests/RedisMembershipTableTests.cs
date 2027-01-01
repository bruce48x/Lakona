using Lakona.Game.Cluster.Membership;
using StackExchange.Redis;
using Xunit;

namespace Lakona.Game.Cluster.Tests;

[Trait("Category", "RedisIntegration")]
public sealed class RedisMembershipTableTests : MembershipTableContractTests
{
    private const string ConnectionEnvironmentVariable = "LAKONA_TEST_REDIS_CONNECTION";
    private IConnectionMultiplexer? connection;
    private string? key;

    [Fact]
    public async Task LazyConnectionSupportsMembershipOperationsAndRejectsUseAfterDisposal()
    {
        var connectionString = MembershipIntegrationTestEnvironment.RequireConnectionString(
            ConnectionEnvironmentVariable);
        await using var cleanup = await ConnectionMultiplexer.ConnectAsync(connectionString);
        var tableKey = $"lakona:{{membership-test}}:{Guid.NewGuid():N}";
        await using var table = new RedisMembershipTable(connectionString, tableKey);
        try
        {
            var generation = await table.AllocateGenerationAsync("Release1", TestContext.Current.CancellationToken);
            var snapshot = await table.ReadOrCreateAsync(TestContext.Current.CancellationToken);
            Assert.Equal(generation.Cluster, snapshot.Cluster);
            Assert.Equal("Release1", snapshot.BuildTag);
            await table.DisposeAsync();
            await Assert.ThrowsAsync<ObjectDisposedException>(() =>
                table.ReadOrCreateAsync(TestContext.Current.CancellationToken).AsTask());
        }
        finally
        {
            await cleanup.GetDatabase().KeyDeleteAsync(tableKey);
        }
    }

    [Fact]
    public async Task Cancellation_after_redis_commit_neither_rolls_back_nor_resubmits_the_generation()
    {
        var real = await CreateTableAsync();
        if (real is null) return;
        var token = TestContext.Current.CancellationToken;
        var committed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reply = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var proxy = RedisMembershipConnectionTests.ConnectionStub.Create();
        var stub = (RedisMembershipConnectionTests.ConnectionStub)proxy;
        stub.Commands.Script = async (script, keys, arguments) =>
        {
            var result = await connection!.GetDatabase().ScriptEvaluateAsync(script, keys, arguments);
            committed.SetResult();
            await reply.Task;
            return result;
        };
        var table = new RedisMembershipTable(proxy, key!);
        try
        {
            using var caller = CancellationTokenSource.CreateLinkedTokenSource(token);
            var allocating = table.AllocateGenerationAsync("Release1", caller.Token).AsTask();
            var first = await Task.WhenAny(committed.Task, allocating).WaitAsync(TimeSpan.FromSeconds(10), token);
            if (first == allocating) await allocating;
            caller.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => allocating);
            var shutdown = table.DisposeAsync().AsTask();
            Assert.False(shutdown.IsCompleted);
            Assert.Equal("Release1", (await real.ReadOrCreateAsync(token)).BuildTag);
            reply.SetResult();
            await shutdown.WaitAsync(TimeSpan.FromSeconds(5), token);
            Assert.Equal(2, (await real.AllocateGenerationAsync("Release1", token)).Value);
        }
        finally
        {
            reply.TrySetResult();
            await table.DisposeAsync();
            await DisposeTableAsync(real);
        }
    }

    [Fact]
    public async Task MembershipKeyNeverExpires()
    {
        var table = await CreateTableAsync();
        if (table is null) return;
        try
        {
            await table.AllocateGenerationAsync("Release1", TestContext.Current.CancellationToken);
            Assert.Null(await connection!.GetDatabase().KeyTimeToLiveAsync(key!));
        }
        finally
        {
            await DisposeTableAsync(table);
        }
    }

    [Fact]
    public Task UpgradePreservesGenerationAfterCleanup() =>
        VerifyGenerationUpgradeAsync(async ct =>
        {
            var database = connection!.GetDatabase();
            var history = Assert.Single(await database.HashKeysAsync(key!),
                field => field.ToString().StartsWith("h|", StringComparison.Ordinal));
            Assert.True(await database.HashDeleteAsync(key!, history));
            await database.HashSetAsync(key!, "schema", 1);
        }, UpgradeAsync);

    [Theory]
    [InlineData("missing-generation")]
    [InlineData("partial-upgrade")]
    [InlineData("unknown-marker")]
    public async Task InvalidUpgradeDoesNotMarkTheKeyAsMigrated(string fault)
    {
        var table = await CreateTableAsync();
        if (table is null) return;
        try
        {
            await table.AllocateGenerationAsync("Release1", TestContext.Current.CancellationToken);
            var database = connection!.GetDatabase();
            await database.HashSetAsync(key!, "schema", fault == "unknown-marker" ? "99" : "1");
            if (fault == "missing-generation")
                await database.HashSetAsync(key!, $"p|c2xvdA:{Guid.NewGuid():N}", "{}");
            if (fault == "partial-upgrade")
                await database.HashSetAsync(key!, "h|c2xvdA", "17");
            var before = await database.HashGetAllAsync(key!);

            await Assert.ThrowsAsync<RedisServerException>(UpgradeAsync);
            Assert.Equal(before.OrderBy(e => e.Name.ToString()),
                (await database.HashGetAllAsync(key!)).OrderBy(e => e.Name.ToString()));
        }
        finally
        {
            await DisposeTableAsync(table);
        }
    }

    private async Task UpgradeAsync()
    {
        var script = await MembershipIntegrationTestEnvironment.ReadInstallerAsync(
            "Redis", "redis/upgrade-membership-v1.lua", TestContext.Current.CancellationToken);
        await connection!.GetDatabase().ScriptEvaluateAsync(script, [key!]);
    }

    [Fact]
    public async Task IncompatibleSchemaMarkerFailsWithoutOverwritingData()
    {
        var table = await CreateTableAsync();
        if (table is null) return;
        try
        {
            await connection!.GetDatabase().HashSetAsync(key!, "schema", "99");

            var exception = await Assert.ThrowsAsync<MembershipSchemaException>(() =>
                table.ReadOrCreateAsync(TestContext.Current.CancellationToken).AsTask());

            Assert.Contains("incompatible schema marker", exception.Message, StringComparison.OrdinalIgnoreCase);
            Assert.Equal("99", await connection.GetDatabase().HashGetAsync(key!, "schema"));
        }
        finally
        {
            await DisposeTableAsync(table);
        }
    }

    [Fact]
    public void IncompatibleSchemaMarkerUsesFailFastException()
    {
        var exception = Assert.Throws<MembershipSchemaException>(() =>
            RedisMembershipTable.EnsureSchema(0, "99"));

        Assert.Contains("incompatible schema marker", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    private protected override async ValueTask<IMembershipTable?> CreateTableAsync()
    {
        var connectionString = MembershipIntegrationTestEnvironment.RequireConnectionString(
            ConnectionEnvironmentVariable);

        connection = await ConnectionMultiplexer.ConnectAsync(connectionString);
        key = $"lakona:{{membership-test}}:{Guid.NewGuid():N}";
        return new RedisMembershipTable(connection, key);
    }

    private protected override async ValueTask DisposeTableAsync(IMembershipTable table)
    {
        if (connection is not null && key is not null)
        {
            await connection.GetDatabase().KeyDeleteAsync(key);
        }
        await base.DisposeTableAsync(table);
        connection = null;
        key = null;
    }
}
