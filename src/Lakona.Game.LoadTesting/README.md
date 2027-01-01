# Lakona.Game.LoadTesting

`Lakona.Game.LoadTesting` provides engine-neutral load-test primitives for
headless Lakona.Game clients.

The package owns virtual user scheduling, operation timing, failure grouping,
and summary formatting. Game-specific login, matchmaking, room, chat, or other
business flows belong in the application or generated Console client that
references this package.

`LoadRunner.RunAsync` waits for every started user, including scenario cleanup,
before completing. Planned expiry returns a summary; caller cancellation stops
new starts and throws cancellation only after existing users finish. Scenarios
must cooperate with cancellation and await their own resource cleanup.

User starts target absolute offsets from one monotonic origin. Slow synchronous
work consumes ramp time. Overdue starts catch up only until the planned end.
Ramp and duration together must fit a TimeSpan. Long waits use bounded timers.
A measured cancellation while the run is active counts as a failed operation.
The runner records the same escaping exception once. Planned cancellation
counts separately. A returned summary alone does not establish business success.

For each operation and exception type, the first 64 distinct messages are
tracked. The sample displays up to five by frequency within that set.
`ErrorOmissions` counts occurrences outside the tracked set separately from
tracked occurrences left out of the sample. Total failure counts stay exact.

Latency percentiles cover the entire run with fixed memory per operation name.
See the [latency summary contract](https://github.com/bruce48x/Lakona/blob/main/docs/performance.md#loadtesting-latency-summaries)
for precision, memory bounds, concurrent recording behavior, and the 0.2.0
migration to 64-bit operation counts (consumers must recompile).
