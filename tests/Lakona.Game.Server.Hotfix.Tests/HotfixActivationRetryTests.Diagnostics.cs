using Lakona.Game.Server.Hotfix.Abstractions;
using Lakona.Game.Server.Hotfix.Loading;
using Lakona.Game.Server.HotfixAdmin;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Lakona.Game.Server.Hotfix.Tests;

public sealed partial class HotfixActivationRetryTests
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task BrokenLoggingAndExceptionFormattingCannotInterruptPublicationCleanup(
        bool reject, bool persistent)
    {
        var logger = new ThrowingHotfixLogger();
        await using var services = new ServiceCollection().AddLogging(b => b.AddProvider(logger)).BuildServiceProvider();
        var participant = new FailingCleanup();
        await using var fixture = await Fixture.CreateWithServicesAsync(services, participant);
        var accessor = (IHotfixRuntimeAccessor)fixture.Runtime;
        var old = accessor.Current;
        var notifications = 0;
        fixture.Runtime.Reloaded += (_, _) => notifications++;
        participant.Events.Clear();
        participant.Reject = reject;
        participant.Enabled = true;
        logger.ShouldFail = message => persistent ||
            (logger.Failures == 0 && message.Contains("Hotfix publication", StringComparison.Ordinal));
        var activate = fixture.BuiltInAdmin.ActivateAsync(new("v2", "v1", null), Token);
        if (reject)
        {
            var exception = await Assert.ThrowsAsync<HotfixAdminException>(() => activate);
            Assert.Contains("activation rejected", exception.Diagnostic.Diagnostics);
            Assert.Contains(exception.Diagnostic.Diagnostics, item => item.Contains("rollback failed"));
            Assert.Contains(exception.Diagnostic.Diagnostics, item => item.Contains("disposal failed"));
            Assert.Equal(["activate", "rollback", "dispose"], participant.Events);
            Assert.Equal(0, notifications);
            Assert.Same(old, accessor.Current);
            Assert.Equal(HotfixReloadStatus.Failed, fixture.Runtime.Current.LastReloadStatus);
            Assert.Throws<ObjectDisposedException>(() => participant.Candidate!.AcquireLease());
            await fixture.AssertStateAsync("v1", null, "v1");
        }
        else
        {
            var status = await activate;
            Assert.Equal("SucceededWithWarnings", status.LastReloadStatus);
            Assert.Contains(status.LastOperationWarnings, item =>
                item.Contains("commit failed") && item.Contains("message unavailable"));
            Assert.Contains(status.LastOperationWarnings, item => item.Contains("disposal failed"));
            Assert.Equal(["activate", "commit", "dispose"], participant.Events);
            Assert.Equal(1, notifications);
            Assert.Same(participant.Candidate, accessor.Current);
            Assert.Throws<ObjectDisposedException>(() => old.AcquireLease());
            await old.RetirementCompletion.WaitAsync(TimeSpan.FromSeconds(5), Token);
            await fixture.AssertStateAsync("v2", "v1", "v2");
        }
        Assert.True(persistent ? logger.Failures >= 4 : logger.Failures == 1);
    }

    private sealed class FailingCleanup : IHotfixRuntimePublicationParticipant, IHotfixRuntimePublicationTransaction
    {
        internal bool Enabled;
        internal bool Reject;
        internal readonly List<string> Events = [];
        internal HotfixRuntimeSnapshot? Candidate;

        public ValueTask<IHotfixRuntimePublicationTransaction> PrepareAsync(
            HotfixRuntimeSnapshot previous, HotfixRuntimeSnapshot candidate, CancellationToken cancellationToken)
        {
            Candidate = candidate;
            return ValueTask.FromResult<IHotfixRuntimePublicationTransaction>(this);
        }

        public ValueTask ActivateAsync(CancellationToken cancellationToken)
        {
            Events.Add("activate");
            if (Reject) throw new InvalidOperationException("activation rejected");
            return default;
        }

        public ValueTask CommitAsync(CancellationToken cancellationToken)
        {
            Events.Add("commit");
            if (Enabled) throw new UnreadableMessageException();
            return default;
        }

        public ValueTask RollbackAsync(CancellationToken cancellationToken)
        {
            Events.Add("rollback");
            throw new InvalidOperationException("rollback failed");
        }

        public ValueTask DisposeAsync()
        {
            Events.Add("dispose");
            if (Enabled) throw new InvalidOperationException("disposal failed");
            return default;
        }
    }

    [Fact]
    public async Task AProviderWithAnUnreadableDisposalErrorCannotPreventUnload()
    {
        var context = new HotfixAssemblyLoadContext(typeof(HotfixActivationRetryTests).Assembly.Location, []);
        var unloads = 0;
        context.Unloading += _ => unloads++;
        var failure = Assert.Single(await HotfixResourceCleanup.RunAsync(null, new FailingProvider(), context));
        Assert.IsType<UnreadableMessageException>(failure.InnerException);
        Assert.Contains("message unavailable", failure.Message);
        Assert.Equal(1, unloads);
    }

    private sealed class FailingProvider : IServiceProvider, IDisposable
    {
        public object? GetService(Type serviceType) => null;
        public void Dispose() => throw new UnreadableMessageException();
    }

    private sealed class UnreadableMessageException : Exception
    {
        public override string Message => throw new InvalidOperationException("Formatting failed.");
    }
}
