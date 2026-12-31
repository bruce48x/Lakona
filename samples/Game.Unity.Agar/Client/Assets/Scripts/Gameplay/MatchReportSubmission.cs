#nullable enable

using System;
using System.Threading;
using System.Threading.Tasks;
using Shared.Interfaces;

namespace SampleClient.Gameplay
{
    internal enum MatchReportState
    {
        Pending,
        Sending,
        NotSent,
        Unknown,
        Rejected,
        Committed
    }

    // One instance per local match. Losing the response never authorizes a second send.
    internal sealed class MatchReportSubmission
    {
        private int _state;
        public MatchReportState State => (MatchReportState)Volatile.Read(ref _state);
        public Exception? Failure { get; private set; }

        public async Task SendAsync(IBattleService? service, string roomId, string matchId, FrameSyncMatchResult report)
        {
            if (Interlocked.CompareExchange(ref _state, (int)MatchReportState.Sending,
                    (int)MatchReportState.Pending) != (int)MatchReportState.Pending)
                return;

            if (service == null || string.IsNullOrWhiteSpace(roomId) || string.IsNullOrWhiteSpace(matchId) ||
                roomId != report.RoomId || matchId != report.MatchId)
            {
                Volatile.Write(ref _state, (int)MatchReportState.NotSent);
                return;
            }

            var state = MatchReportState.Unknown;
            try
            {
                var reply = await service.ReportMatchResultAsync(report).ConfigureAwait(false);
                if (reply != null && reply.RoomId == roomId && reply.MatchId == matchId)
                {
                    state = reply.Status switch
                    {
                        MatchReportStatus.Committed => MatchReportState.Committed,
                        MatchReportStatus.Rejected => MatchReportState.Rejected,
                        _ => MatchReportState.Unknown
                    };
                }
            }
            catch (Exception error)
            {
                // A timeout or disconnect does not tell us whether PostgreSQL committed.
                Failure = error;
            }

            Volatile.Write(ref _state, (int)state);
        }
    }
}
