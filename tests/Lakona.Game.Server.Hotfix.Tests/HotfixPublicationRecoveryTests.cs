using Lakona.Game.Server.Hotfix.Abstractions;
using Lakona.Game.Server.Hotfix.Dispatch;
using Lakona.Game.Server.Hotfix.Loading;
using Lakona.Game.Server.Hotfix.Timers;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Xunit;

namespace Lakona.Game.Server.Hotfix.Tests;

public sealed class HotfixPublicationRecoveryTests
{
    [Theory]
    [InlineData("scope")]
    [InlineData("budget")]
    [InlineData("cancel")]
    [InlineData("retired")]
    public async Task ARejectedCandidateIsRetiredEvenWhenItsScopeCannotBeEntered(string fault)
    {
        var ct = TestContext.Current.CancellationToken;
        var options = new HostOptions();
        await using var root = new ServiceCollection().AddSingleton(Options.Create(options)).BuildServiceProvider();
        var participant = new Probe();
        await using var manager = new HotfixManager(
            new CurrentDirectoryHotfixAssemblySource(Path.GetTempPath(), "unused.dll"),
            rootServices: root, participants: [participant]);
        var initial = new Candidate(1);
        Assert.True((await initial.PublishAsync(manager, ct)).Succeeded);
        if (fault == "budget") options.ShutdownTimeout = TimeSpan.FromMilliseconds(-2);
        participant.CloseDuringPreparation = fault == "retired";
        var rejected = new Candidate(2, fault);
        var failed = rejected.PublishAsync(manager, ct).AsTask();
        if (fault == "cancel")
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => failed);
        else
        {
            var result = await failed;
            Assert.False(result.Succeeded);
            Assert.Contains(fault switch
            {
                "budget" => "HostOptions.ShutdownTimeout",
                "retired" => nameof(HotfixRuntimeSnapshot),
                _ => "scope failure #1"
            }, result.Diagnostics[0]);
        }

        Assert.Same(initial.Runtime, ((IHotfixRuntimeAccessor)manager).Current);
        Assert.Equal(fault == "budget" ? 0 : 1, rejected.Resolutions);
        Assert.Equal(1, rejected.Disposals);
        Assert.Equal(1, rejected.Unloads);
        Assert.Throws<ObjectDisposedException>(() => rejected.Runtime.AcquireLease());
        Assert.Equal(fault == "retired" ? 2 : 1, participant.Prepared);
        Assert.Equal(participant.Prepared, participant.Disposed);
        Assert.Equal(0, participant.Rollbacks);

        options.ShutdownTimeout = TimeSpan.FromSeconds(5);
        participant.CloseDuringPreparation = false;
        var retry = new Candidate(3);
        Assert.True((await retry.PublishAsync(manager, ct)).Succeeded);
        Assert.Equal(1, initial.Disposals);
        await manager.DisposeAsync();
        Assert.Equal(1, retry.Disposals);
        Assert.Equal(1, retry.Unloads);
    }

    private sealed class Candidate : IServiceProvider, IDisposable
    {
        private readonly string? fault;
        private readonly HotfixSnapshot snapshot;
        internal int Resolutions, Disposals, Unloads;
        internal HotfixRuntimeSnapshot Runtime { get; }

        internal Candidate(int version, string? fault = null)
        {
            this.fault = fault;
            var context = new HotfixAssemblyLoadContext(typeof(Candidate).Assembly.Location, []);
            context.Unloading += _ => Unloads++;
            var table = new HotfixDispatchTable(version, []);
            Runtime = new HotfixRuntimeSnapshot(new HotfixServiceInvoker(table), this, table, this,
                null, context, $"v{version}", null, true, null);
            snapshot = new HotfixSnapshot(Runtime.SourceVersion, null, DateTimeOffset.UtcNow,
                version, [], HotfixReloadStatus.Succeeded, null, null);
        }

        internal ValueTask<HotfixReloadResult> PublishAsync(HotfixManager manager, CancellationToken ct) =>
            manager.PublishCandidateAsync(Runtime, snapshot, ct);

        public object? GetService(Type serviceType)
        {
            if (serviceType != typeof(ILakonaTimerBackend)) return null;
            Resolutions++;
            if (fault == "cancel") throw new OperationCanceledException();
            if (fault == "scope") throw new InvalidOperationException($"scope failure #{Resolutions}");
            return null;
        }

        public void Dispose() => Disposals++;
    }

    private sealed class Probe : IHotfixRuntimePublicationParticipant, IHotfixRuntimePublicationTransaction
    {
        public bool CloseDuringPreparation;
        public int Prepared, Disposed, Rollbacks;
        public ValueTask<IHotfixRuntimePublicationTransaction> PrepareAsync(
            HotfixRuntimeSnapshot previous, HotfixRuntimeSnapshot candidate, CancellationToken cancellationToken)
        {
            Prepared++;
            if (CloseDuringPreparation) candidate.Retire();
            return ValueTask.FromResult<IHotfixRuntimePublicationTransaction>(this);
        }

        public ValueTask ActivateAsync(CancellationToken cancellationToken) => default;
        public ValueTask CommitAsync(CancellationToken cancellationToken) => default;
        public ValueTask RollbackAsync(CancellationToken cancellationToken) { Rollbacks++; return default; }
        public ValueTask DisposeAsync() { Disposed++; return default; }
    }
}
