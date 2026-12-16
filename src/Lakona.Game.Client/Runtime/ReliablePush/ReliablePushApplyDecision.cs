namespace Lakona.Game.Client.ReliablePush
{
    public readonly struct ReliablePushApplyDecision
    {
        public ReliablePushApplyDecision(
            long sequence,
            bool shouldApply,
            bool isDuplicate,
            bool isGap = false)
        {
            Sequence = sequence;
            ShouldApply = shouldApply;
            IsDuplicate = isDuplicate;
            IsGap = isGap;
        }

        public long Sequence { get; }

        public bool ShouldApply { get; }

        public bool IsDuplicate { get; }

        public bool IsGap { get; }
    }
}
