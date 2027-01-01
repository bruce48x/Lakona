using System.Runtime.CompilerServices;
using Lakona.Rpc.Server;

namespace Lakona.Rpc.Tests;

public sealed class RpcPublicationLifetimeTests
{
    [Theory]
    [InlineData("success")]
    [InlineData("failure")]
    [InlineData("cancellation")]
    [InlineData("abandoned")]
    public async Task A_retained_scope_releases_callbacks_on_every_exit(string outcome)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var scope = new RpcResponsePublicationScope("origin");
        var writes = new List<int>();
        var first = Register(writes, 1);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        RpcResponsePublicationScope.Register((_, token) => new ValueTask(release.Task.WaitAsync(token)));
        var last = Register(writes, 2);
        ForceCollection();
        Assert.True(first.IsAlive);
        Assert.True(last.IsAlive);
        if (outcome == "abandoned")
            scope.Dispose();
        else
        {
            var waiting = scope.WaitAsync(deadline.Token).AsTask();
            try
            {
                Assert.False(waiting.IsCompleted);
                Assert.Equal([1], writes);
                ForceCollection();
                Assert.False(first.IsAlive);
                Assert.True(last.IsAlive);
                if (outcome == "failure")
                {
                    release.SetException(new IOException());
                    await Assert.ThrowsAsync<IOException>(() => waiting);
                }
                else if (outcome == "cancellation")
                {
                    await deadline.CancelAsync();
                    await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting);
                }
                else
                {
                    release.SetResult();
                    await waiting;
                }
            }
            finally { release.TrySetResult(); }
        }

        Assert.True(scope.IsClosed);
        Assert.Equal(outcome switch { "success" => new[] { 1, 2 }, "abandoned" => [], _ => [1] }, writes);
        // A completing worker can still root the callback after the await resumes.
        // Keep the scope alive across a bounded number of collection attempts.
        ForceCollection();
        for (var attempt = 0; (first.IsAlive || last.IsAlive) && attempt < 6; attempt++)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(10 << attempt));
            ForceCollection();
        }
        Assert.False(first.IsAlive);
        Assert.False(last.IsAlive);
        GC.KeepAlive(scope);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference Register(List<int> writes, byte sequence)
    {
        var bytes = new[] { sequence };
        RpcResponsePublicationScope.Register((_, _) =>
        {
            writes.Add(bytes[0]);
            return default;
        });
        return new WeakReference(bytes);
    }

    private static void ForceCollection() =>
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true);
}
