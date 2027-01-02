using System;
using System.Threading;
using System.Threading.Tasks;
using Lakona.Rpc.Core;

namespace Lakona.Game.Client
{
    /// <summary>Provides the monotonic retry schedule used by generated game clients.</summary>
    public interface IGameSessionRecoveryScheduler
    {
        DateTimeOffset GetUtcNow();

        TimeSpan GetDelay(int attempt);

        ValueTask DelayAsync(TimeSpan delay, CancellationToken cancellationToken = default);
    }

    /// <summary>Identifies a retry or the independent end of the recovery window.</summary>
    public enum GameSessionRecoveryWaitKind
    {
        Retry,
        Deadline
    }

    /// <summary>Optional scheduling capability for recovery waits on the GetUtcNow timeline.</summary>
    public interface IGameSessionDeadlineScheduler : IGameSessionRecoveryScheduler
    {
        /// <summary>Register the supplied instant without rebasing it. Complete immediately
        /// if already due, and honor cancellation while waiting.</summary>
        ValueTask DelayUntilAsync(DateTimeOffset due, GameSessionRecoveryWaitKind kind,
            CancellationToken cancellationToken = default);
    }

    internal static class RecoveryWait
    {
        internal static ValueTask RetryAsync(IGameSessionRecoveryScheduler scheduler, DateTimeOffset deadline,
            int attempt, CancellationToken token)
        {
            var now = scheduler.GetUtcNow().ToUniversalTime();
            var remaining = deadline - now;
            if (remaining <= TimeSpan.Zero) return default;
            var delay = scheduler.GetDelay(attempt);
            if (delay > remaining) delay = remaining;
            // Legacy schedulers can use even a zero delay as a retry barrier.
            if (!(scheduler is IGameSessionDeadlineScheduler deadlines))
                return scheduler.DelayAsync(delay, token);
            return deadlines.DelayUntilAsync(now + delay, GameSessionRecoveryWaitKind.Retry, token);
        }

        internal static ValueTask DeadlineAsync(IGameSessionRecoveryScheduler scheduler, DateTimeOffset deadline,
            CancellationToken token)
        {
            if (scheduler is IGameSessionDeadlineScheduler deadlines)
                return deadlines.DelayUntilAsync(deadline, GameSessionRecoveryWaitKind.Deadline, token);
            var remaining = deadline - scheduler.GetUtcNow();
            return remaining <= TimeSpan.Zero ? default : scheduler.DelayAsync(remaining, token);
        }
    }

    /// <summary>Default bounded exponential recovery scheduler with jitter.</summary>
    public sealed class GameSessionRecoveryScheduler : IGameSessionDeadlineScheduler
    {
        private readonly object _gate = new object();
        private readonly Random _random = new Random();
        private readonly RpcClientScheduler _scheduler;

        public GameSessionRecoveryScheduler() : this(RpcClientScheduler.Default) { }

        internal GameSessionRecoveryScheduler(RpcClientScheduler scheduler) => _scheduler = scheduler;

        public DateTimeOffset GetUtcNow()
        {
            return _scheduler.UtcNow;
        }

        public TimeSpan GetDelay(int attempt)
        {
            var exponent = Math.Min(Math.Max(attempt, 0), 5);
            var baseMilliseconds = Math.Min(100d * Math.Pow(2d, exponent), 2000d);
            double jitter;
            lock (_gate)
            {
                jitter = 0.8d + (_random.NextDouble() * 0.4d);
            }

            return TimeSpan.FromMilliseconds(baseMilliseconds * jitter);
        }

        public ValueTask DelayAsync(TimeSpan delay, CancellationToken cancellationToken = default)
        {
            return new ValueTask(_scheduler.DelayAsync(delay, cancellationToken));
        }

        public ValueTask DelayUntilAsync(DateTimeOffset due, GameSessionRecoveryWaitKind kind,
            CancellationToken cancellationToken = default) =>
            new ValueTask(_scheduler.DelayUntilAsync(due, cancellationToken));
    }
}
