namespace Lakona.Game.Client.ReliablePush
{
    public readonly struct ReliablePushProcessResult
    {
        public ReliablePushProcessResult(
            ReliablePushApplyDecision decision)
        {
            Decision = decision;
        }

        public ReliablePushApplyDecision Decision { get; }
    }
}
