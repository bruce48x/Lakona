using Lakona.Game.Abstractions;
using Lakona.Game.Client.ReliablePush;
using Xunit;

namespace Lakona.Game.Client.Tests;

public sealed class ReliablePushInboxTests
{
    [Fact]
    public async Task ReceiptAdvancesWhileBusinessIsSuspendedAndFailureDoesNotRewindCursor()
    {
        var inbox = new ReliablePushInbox();
        inbox.StartSession("session-a");
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = inbox.ProcessAsync(ReliablePushSequence.From(1), "first", async (_, _) =>
        {
            await release.Task;
            throw new InvalidOperationException("Business failed after receipt.");
        }, TestContext.Current.CancellationToken).AsTask();
        await inbox.ProcessAsync(ReliablePushSequence.From(2), "second", (_, _) => default, TestContext.Current.CancellationToken);
        Assert.Equal(2, inbox.LastReceivedSequence);
        release.SetResult();
        await Assert.ThrowsAsync<InvalidOperationException>(() => first);
        Assert.True(inbox.Decide(ReliablePushSequence.From(1)).IsDuplicate);
        Assert.Equal(2, inbox.LastReceivedSequence);
    }

    [Fact]
    public void RejectedQueueAdmissionDoesNotAdvance()
    {
        var inbox = new ReliablePushInbox();
        inbox.StartSession("session-a");
        Assert.Throws<InvalidOperationException>(() => inbox.ReceiveAsync(
            new ReliablePushMetadata("session-a", ReliablePushSequence.From(1), "notification"),
            () => throw new InvalidOperationException("Queue closed."),
            TestContext.Current.CancellationToken));
        Assert.Equal(0, inbox.LastReceivedSequence);
    }

    [Fact]
    public async Task OnlyContiguousNewSequencesAreAdmittedAndStored()
    {
        var ct = TestContext.Current.CancellationToken;
        var store = new InMemoryReliablePushCursorStore();
        var inbox = new ReliablePushInbox(store);
        inbox.StartSession("session-a");
        var applied = new List<int>();
        ValueTask<ReliablePushProcessResult> Receive(int n) =>
            inbox.ProcessAsync(ReliablePushSequence.From(n), n, (v, _) => { applied.Add(v); return default; }, ct);

        Assert.True((await Receive(1)).Decision.ShouldApply);
        Assert.True((await Receive(1)).Decision.IsDuplicate);
        Assert.True((await Receive(3)).Decision.IsGap);
        Assert.False((await Receive(2)).Decision.ShouldApply);
        Assert.Equal(1, Assert.Single(applied));
        Assert.Equal(1, await store.LoadAsync("session-a", ct));
    }

    [Fact]
    public async Task NewSessionUsesIsolatedCursor()
    {
        var store = new InMemoryReliablePushCursorStore();
        var first = "session-a";
        var second = "session-b";
        await store.SaveAsync(first, 10, TestContext.Current.CancellationToken);
        var inbox = new ReliablePushInbox(store);

        await inbox.StartSessionAsync(second, TestContext.Current.CancellationToken);

        Assert.Equal(0, inbox.LastReceivedSequence);
    }

    [Fact]
    public async Task MetadataForDifferentSessionIsRejectedBeforeApply()
    {
        var inbox = new ReliablePushInbox();
        var applyCount = 0;
        inbox.StartSession("session-a");
        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await inbox.ProcessAsync(new ReliablePushMetadata("session-b", ReliablePushSequence.From(1), "notification"),
                _ => { applyCount++; return default; }, TestContext.Current.CancellationToken));
        Assert.Equal(0, applyCount);
        Assert.Equal(0, inbox.LastReceivedSequence);
    }

    [Fact]
    public void NonPositiveSequenceCannotBeCreated()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => ReliablePushSequence.From(0));
    }
}
