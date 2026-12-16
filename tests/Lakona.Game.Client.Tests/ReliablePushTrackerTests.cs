using Lakona.Game.Client.ReliablePush;
using Xunit;

namespace Lakona.Game.Client.Tests;

public sealed class ReliablePushTrackerTests
{
    [Fact]
    public void NewPositiveSequenceShouldBeApplied()
    {
        var tracker = new ReliablePushTracker();

        var decision = tracker.Decide(1);

        Assert.Equal(1, decision.Sequence);
        Assert.True(decision.ShouldApply);
        Assert.False(decision.IsDuplicate);
    }

    [Fact]
    public void DuplicateSequenceIsIgnored()
    {
        var tracker = new ReliablePushTracker();
        tracker.MarkReceived(10);

        var decision = tracker.Decide(10);

        Assert.False(decision.ShouldApply);
        Assert.True(decision.IsDuplicate);
    }

    [Fact]
    public void Gap_sequence_is_neither_applied_nor_acknowledged()
    {
        var tracker = new ReliablePushTracker();
        tracker.MarkReceived(3);

        var decision = tracker.Decide(5);

        Assert.True(decision.IsGap);
        Assert.False(decision.ShouldApply);
        Assert.Equal(3, tracker.LastReceivedSequence);
    }

    [Fact]
    public void Gap_poisons_the_generation_until_reset()
    {
        var tracker = new ReliablePushTracker();
        tracker.MarkReceived(3);

        Assert.True(tracker.Decide(5).IsGap);
        var lateMissingSequence = tracker.Decide(4);

        Assert.True(lateMissingSequence.IsGap);
        Assert.False(lateMissingSequence.ShouldApply);
        Assert.Equal(3, tracker.LastReceivedSequence);

        tracker.Reset();
        tracker.MarkReceived(3);
        Assert.True(tracker.Decide(4).ShouldApply);
    }

    [Fact]
    public void NonPositiveSequenceShouldApplyWithoutAdvancing()
    {
        var tracker = new ReliablePushTracker();

        var decision = tracker.Decide(0);

        Assert.True(decision.ShouldApply);
        Assert.False(decision.IsDuplicate);
    }

    [Fact]
    public void MarkReceivedOnlyMovesSequenceForward()
    {
        var tracker = new ReliablePushTracker();

        tracker.MarkReceived(8);
        tracker.MarkReceived(3);

        Assert.Equal(8, tracker.LastReceivedSequence);
    }

    [Fact]
    public void ResetClearsAppliedSequence()
    {
        var tracker = new ReliablePushTracker();
        tracker.MarkReceived(8);

        tracker.Reset();

        Assert.Equal(0, tracker.LastReceivedSequence);
    }
}
