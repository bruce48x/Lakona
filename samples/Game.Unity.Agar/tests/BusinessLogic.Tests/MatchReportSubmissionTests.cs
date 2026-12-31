using SampleClient.Gameplay;
using Shared.Interfaces;
using Xunit;

namespace Agar.Unity.Tests;

public sealed class MatchReportSubmissionTests
{
    private static FrameSyncMatchResult Report() => new() { RoomId = "room", MatchId = "match" };

    [Fact]
    public async Task A_missing_service_or_different_binding_never_sends_or_confirms()
    {
        var service = new Battle();
        foreach (var binding in new (IBattleService? Service, string Room, string Match)[]
                 { (null, "room", "match"), (service, "other", "match"), (service, "room", "other") })
        {
            var submission = new MatchReportSubmission();
            await submission.SendAsync(binding.Service, binding.Room, binding.Match, Report());
            Assert.Equal(MatchReportState.NotSent, submission.State);
        }
        Assert.Equal(0, service.Calls);
    }

    [Theory]
    [InlineData(MatchReportStatus.Committed, "match", "Committed")]
    [InlineData(MatchReportStatus.Committed, "previous", "Unknown")]
    [InlineData(MatchReportStatus.Rejected, "match", "Rejected")]
    [InlineData(MatchReportStatus.Unknown, "match", "Unknown")]
    [InlineData((MatchReportStatus)99, "match", "Unknown")]
    public async Task A_matching_explicit_receipt_is_required_for_success(
        MatchReportStatus status, string match, string expected)
    {
        var service = new Battle();
        var submission = new MatchReportSubmission();
        var pending = submission.SendAsync(service, "room", "match", Report());
        Assert.Equal(MatchReportState.Sending, submission.State);
        await submission.SendAsync(service, "room", "match", Report());
        service.Completion.SetResult(new MatchReportReply { RoomId = "room", MatchId = match, Status = status });
        await pending;
        Assert.Equal(expected, submission.State.ToString());
        Assert.Equal(1, service.Calls);
    }

    [Fact]
    public async Task A_lost_reply_is_unknown_and_never_retried_implicitly()
    {
        var service = new Battle();
        var submission = new MatchReportSubmission();
        var pending = submission.SendAsync(service, "room", "match", Report());
        service.Completion.SetException(new TimeoutException());
        await pending;
        Assert.Equal(MatchReportState.Unknown, submission.State);
        Assert.IsType<TimeoutException>(submission.Failure);
        await submission.SendAsync(service, "room", "match", Report());
        Assert.Equal(1, service.Calls);
    }

    private sealed class Battle : IBattleService
    {
        public int Calls { get; private set; }
        public TaskCompletionSource<MatchReportReply> Completion { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public ValueTask<MatchReportReply> ReportMatchResultAsync(FrameSyncMatchResult req)
        {
            Calls++;
            return new(Completion.Task);
        }

        public ValueTask<RealtimeAttachReply> AttachRealtimeAsync(RealtimeAttachRequest req) => throw new NotSupportedException();
        public ValueTask SubmitInputAsync(InputMessage req) => throw new NotSupportedException();
        public ValueTask SubmitMatchResultAsync(FrameSyncMatchResult req) => throw new NotSupportedException();
    }
}
