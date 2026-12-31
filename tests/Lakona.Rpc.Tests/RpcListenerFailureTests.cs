using System.Threading.Channels;
using Lakona.Rpc.Core;
using Lakona.Rpc.Server;
using Lakona.Rpc.Serializer.Json;

namespace Lakona.Rpc.Tests;

public sealed class RpcListenerFailureTests
{
    private static readonly TimeSpan Guard = TimeSpan.FromSeconds(5);

    [Theory]
    [InlineData("io", false)]
    [InlineData("canceled", false)]
    [InlineData("closed", false)]
    [InlineData("io", true)]
    [InlineData("canceled", true)]
    [InlineData("closed", true)]
    public async Task Unexpected_first_accept_failure_survives_observer_stop_and_cleanup(
        string kind, bool stopInObserver)
    {
        using var stop = new CancellationTokenSource();
        Exception failure = kind switch
        {
            "io" => new IOException("listener failed"),
            "canceled" => new OperationCanceledException("independent listener cancellation"),
            _ => new ChannelClosedException(new IOException("channel ended"))
        };
        var listener = new Listener(failure, stopInObserver ? stop : null)
        {
            DisposeFailure = stopInObserver ? new IOException("listener cleanup failed") : null
        };
        var error = await Record.ExceptionAsync(() => RunAsync(listener, stop.Token).WaitAsync(Guard));
        Assert.Same(failure, Assert.Single(listener.Failures));
        Assert.Same(failure, error);
        Assert.Equal(1, listener.Disposals);
        Assert.Equal(0, listener.DisposalsWhenFailed);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Requested_stop_does_not_report_a_listener_failure(bool closed)
    {
        using var stop = new CancellationTokenSource();
        var listener = new Listener { CloseOnStop = closed };
        var running = RunAsync(listener, stop.Token);
        await listener.Waiting.Task.WaitAsync(Guard);
        stop.Cancel();
        await running.WaitAsync(Guard);
        Assert.Empty(listener.Failures);
        Assert.Equal(1, listener.Disposals);
    }

    [Fact]
    public async Task A_failing_cancellation_callback_cannot_skip_listener_cleanup_or_replace_the_accept_error()
    {
        var failure = new IOException("primary");
        var listener = new Listener(failure) { FailCancellation = true };
        var error = await Record.ExceptionAsync(() => RunAsync(listener, default).WaitAsync(Guard));
        Assert.Same(failure, error);
        Assert.Equal(1, listener.Callbacks);
        Assert.Equal(1, listener.Disposals);
    }

    private static Task RunAsync(Listener listener, CancellationToken ct) =>
        RpcServerHostBuilder.Create()
            .UseSerializer(new JsonRpcSerializer())
            .UseAcceptor(listener)
            .UseServerLifecycleObserver(listener)
            .ConfigureServices(_ => { })
            .Build().RunAsync(ct).AsTask();

    private sealed class Listener(Exception? failure = null, CancellationTokenSource? stop = null)
        : IRpcConnectionAcceptor, IRpcServerLifecycleObserver
    {
        public string ListenAddress => "test://listener";
        public TaskCompletionSource Waiting { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool CloseOnStop { get; init; }
        public bool FailCancellation { get; init; }
        public Exception? DisposeFailure { get; init; }
        public List<Exception> Failures { get; } = [];
        public int Disposals;
        public int DisposalsWhenFailed;
        public int Callbacks;

        public async ValueTask<RpcAcceptedConnection> AcceptAsync(CancellationToken ct = default)
        {
            if (FailCancellation) ct.Register(() =>
            {
                Callbacks++;
                throw new InvalidOperationException("listener cancellation callback failed");
            });
            if (failure is not null) throw failure;

            Waiting.TrySetResult();
            try { await Task.Delay(Timeout.Infinite, ct); }
            catch (OperationCanceledException) when (CloseOnStop) { throw new ChannelClosedException(); }
            throw new InvalidOperationException();
        }

        public ValueTask OnListeningAsync(RpcServerListeningContext context, CancellationToken cancellationToken = default) => default;

        public void OnListenerFailed(RpcServerListeningContext context, Exception exception)
        {
            DisposalsWhenFailed = Disposals;
            Failures.Add(exception);
            stop?.Cancel();
        }

        public ValueTask DisposeAsync()
        {
            Disposals++;
            return DisposeFailure is null ? default : ValueTask.FromException(DisposeFailure);
        }
    }
}
