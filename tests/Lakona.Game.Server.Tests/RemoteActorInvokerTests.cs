using Lakona.Game.Cluster;
using Lakona.Game.Server.Actors;
using Xunit;

namespace Lakona.Game.Server.Tests;

public sealed class RemoteActorInvokerTests
{
    [Fact]
    public async Task AskAsync_delegates_the_typed_invocation_without_serializing_it()
    {
        var transport = new RecordingTransport
        {
            AskResult = RemoteActorInvocationResult.Replied("pong")
        };
        var invoker = new RemoteActorInvoker(transport);
        var request = new TestRequest("hello");
        var invocation = CreateInvocation<TestRequest, string>(request);

        var result = await invoker.AskAsync(
            invocation,
            TestContext.Current.CancellationToken);

        Assert.Same(invocation, transport.LastAsk);
        Assert.Same(request, transport.LastAsk!.GetRequest<TestRequest>());
        Assert.Equal(
            "pong",
            RemoteActorCall.GetReply<string>(
                result,
                invocation.ActorId,
                invocation.ActorName,
                invocation.MethodName,
                invocation.Node));
    }

    [Fact]
    public async Task TellAsync_delegates_the_typed_invocation()
    {
        var transport = new RecordingTransport();
        var invoker = new RemoteActorInvoker(transport);
        var invocation = CreateInvocation(new TestRequest("notice"));

        var result = await invoker.TellAsync(
            invocation,
            TestContext.Current.CancellationToken);

        Assert.Equal(RemoteActorStatus.Accepted, result.Status);
        Assert.Same(invocation, transport.LastTell);
    }

    [Fact]
    public async Task AskAsync_attaches_the_exact_activation_once_before_transport()
    {
        var cluster = new ClusterIncarnationId(
            Guid.Parse("40000000-0000-0000-0000-000000000000"));
        var owner = new NodeReference(
            cluster,
            new NodeId("node-b"),
            new NodeIncarnationId(
                Guid.Parse("40000000-0000-0000-0000-000000000002")));
        var directory = new TestActorDirectory();
        var activation = new ActorActivationId(
            Guid.Parse("40000000-0000-0000-0000-000000000003"));
        var acquired = await directory.AcquireAsync(
            ActorId.From("room/1001"),
            owner,
            activation,
            TestContext.Current.CancellationToken);
        var transport = new RecordingTransport
        {
            AskResult = RemoteActorInvocationResult.Replied("pong")
        };
        var cache = new InMemoryActorDirectoryCache();
        var invoker = new RemoteActorInvoker(transport, directory, cache);

        await invoker.AskAsync(
            CreateInvocation<TestRequest, string>(new TestRequest("hello")),
            TestContext.Current.CancellationToken);

        Assert.NotNull(transport.LastAsk);
        Assert.Equal(owner, transport.LastAsk.OwnerReference);
        Assert.Equal(activation, transport.LastAsk.ActivationId);
        Assert.True(cache.TryGetRecord(ActorId.From("room/1001"), out var cached));
        Assert.Equal(acquired.Record, cached);
    }

    [Fact]
    public async Task AskAsync_reresolves_and_retries_once_when_stale_activation_definitely_did_not_execute()
    {
        var cluster = new ClusterIncarnationId(Guid.NewGuid());
        var oldOwner = new NodeReference(cluster, new NodeId("node-b"), NodeIncarnationId.New());
        var newOwner = new NodeReference(cluster, new NodeId("node-c"), NodeIncarnationId.New());
        var actorId = ActorId.From("room/1001");
        var oldRecord = new ActorDirectoryRecord(actorId, oldOwner, ActorActivationId.New(), DateTimeOffset.UtcNow);
        var directory = new TestActorDirectory();
        await directory.AcquireAsync(actorId, newOwner, ActorActivationId.New(), TestContext.Current.CancellationToken);
        var cache = new InMemoryActorDirectoryCache();
        cache.Set(oldRecord);
        var transport = new RecordingTransport(
            RemoteActorInvocationResult.Failed(
                RemoteActorStatus.RouteNotFound,
                "stale activation",
                RemoteActorRetrySafety.DefinitelyNotExecuted),
            RemoteActorInvocationResult.Replied("pong"));
        var invoker = new RemoteActorInvoker(transport, directory, cache);

        var result = await invoker.AskAsync(
            CreateInvocation<TestRequest, string>(new TestRequest("hello")),
            TestContext.Current.CancellationToken);

        Assert.Equal("pong", result.Reply);
        Assert.Equal(2, transport.AskCalls.Count);
        Assert.Equal(oldOwner, transport.AskCalls[0].OwnerReference);
        Assert.Equal(newOwner, transport.AskCalls[1].OwnerReference);
        Assert.Equal(newOwner.Node, transport.AskCalls[1].Node);
    }

    [Fact]
    public async Task AskAsync_does_not_retry_when_execution_is_indeterminate()
    {
        var cluster = new ClusterIncarnationId(Guid.NewGuid());
        var owner = new NodeReference(cluster, new NodeId("node-b"), NodeIncarnationId.New());
        var actorId = ActorId.From("room/1001");
        var directory = new TestActorDirectory();
        await directory.AcquireAsync(actorId, owner, ActorActivationId.New(), TestContext.Current.CancellationToken);
        var transport = new RecordingTransport(RemoteActorInvocationResult.Failed(
            RemoteActorStatus.NodeUnavailable,
            "delivery outcome unknown",
            RemoteActorRetrySafety.Indeterminate));
        var invoker = new RemoteActorInvoker(transport, directory, new InMemoryActorDirectoryCache());

        var result = await invoker.AskAsync(
            CreateInvocation<TestRequest, string>(new TestRequest("hello")),
            TestContext.Current.CancellationToken);

        Assert.Equal(RemoteActorStatus.NodeUnavailable, result.Status);
        Assert.Single(transport.AskCalls);
    }

    [Fact]
    public async Task TellAsync_preserves_an_explicit_activation_without_directory_lookup()
    {
        var cluster = new ClusterIncarnationId(
            Guid.Parse("50000000-0000-0000-0000-000000000000"));
        var owner = new NodeReference(
            cluster,
            new NodeId("node-b"),
            new NodeIncarnationId(
                Guid.Parse("50000000-0000-0000-0000-000000000002")));
        var activation = new ActorActivationId(
            Guid.Parse("50000000-0000-0000-0000-000000000003"));
        var directory = new ThrowingDirectory();
        var transport = new RecordingTransport();
        var invoker = new RemoteActorInvoker(transport, directory);
        var invocation = RemoteActorInvocation.Create(
            owner.Node,
            ActorId.From("room/1001"),
            "room",
            "notify",
            methodId: 7,
            new TestRequest("hello"),
            DateTimeOffset.UtcNow.AddMinutes(1),
            ownerReference: owner,
            activationId: activation);

        await invoker.TellAsync(invocation, TestContext.Current.CancellationToken);

        Assert.Same(invocation, transport.LastTell);
    }

    [Fact]
    public async Task Directory_exact_owner_replaces_a_stale_node_hint()
    {
        var directory = new TestActorDirectory();
        await directory.AcquireAsync(
            ActorId.From("room/1001"),
            new NodeReference(
                new ClusterIncarnationId(Guid.Parse("53000000-0000-0000-0000-000000000000")),
                new NodeId("node-c"),
                new NodeIncarnationId(Guid.Parse("54000000-0000-0000-0000-000000000000"))),
            ActorActivationId.New(),
            TestContext.Current.CancellationToken);
        var transport = new RecordingTransport();
        var invoker = new RemoteActorInvoker(
            transport,
            directory,
            new InMemoryActorDirectoryCache());
        var invocation = CreateInvocation(new TestRequest("hello"));

        await invoker.TellAsync(invocation, TestContext.Current.CancellationToken);

        Assert.NotSame(invocation, transport.LastTell);
        Assert.Equal(new NodeId("node-c"), transport.LastTell!.Node);
        Assert.NotNull(transport.LastTell.OwnerReference);
        Assert.NotNull(transport.LastTell.ActivationId);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task Pending_directory_lookup_and_stale_refresh_share_the_invocation_deadline(
        bool stale, bool cancelCaller)
    {
        var clock = new Microsoft.Extensions.Time.Testing.FakeTimeProvider(DateTimeOffset.UtcNow);
        var invocation = RemoteActorInvocation.Create<TestRequest, string>(
            new NodeId("node-b"), ActorId.From("room/1001"), "room", "ping", 8, new TestRequest("hello"),
            clock.GetUtcNow().AddSeconds(10));
        var directory = new BlockingDirectory();
        var cache = new InMemoryActorDirectoryCache();
        if (stale)
        {
            var owner = new NodeReference(new ClusterIncarnationId(Guid.NewGuid()), invocation.Node, NodeIncarnationId.New());
            cache.Set(new ActorDirectoryRecord(invocation.ActorId, owner, ActorActivationId.New(), clock.GetUtcNow()));
        }
        var transport = new RecordingTransport(RemoteActorInvocationResult.Failed(
            RemoteActorStatus.RouteNotFound, "stale", RemoteActorRetrySafety.DefinitelyNotExecuted))
        {
            OnAsk = () => clock.Advance(TimeSpan.FromSeconds(6))
        };
        var invoker = new RemoteActorInvoker(transport, directory, cache, clock);
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var pending = invoker.AskAsync(invocation, caller.Token).AsTask();
        try
        {
            Assert.True(directory.Entered);
            clock.Advance(TimeSpan.FromSeconds(stale ? 3 : 9));
            Assert.False(pending.IsCompleted);
            if (cancelCaller) caller.Cancel();
            else clock.Advance(TimeSpan.FromSeconds(1));
            var result = await pending.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);
            Assert.Equal(cancelCaller ? RemoteActorStatus.Cancelled : RemoteActorStatus.Timeout, result.Status);
            Assert.Equal(RemoteActorRetrySafety.DefinitelyNotExecuted, result.RetrySafety);
            Assert.Equal(stale ? 1 : 0, transport.AskCalls.Count);
        }
        finally { caller.Cancel(); }
    }

    [Fact]
    public void RemoteActorInvocation_keeps_the_typed_request_until_wire_encoding()
    {
        var request = new TestRequest("original");
        var invocation = CreateInvocation(request);

        Assert.Same(request, invocation.GetRequest<TestRequest>());
        Assert.Null(typeof(RemoteActorInvocation).GetProperty("Payload"));
        Assert.Null(typeof(RemoteActorInvocation).GetProperty("Metadata"));
        Assert.Null(typeof(RemoteActorInvocation).GetProperty("CorrelationId"));
    }

    [Fact]
    public void RemoteActorOptions_only_exposes_actor_call_options()
    {
        Assert.NotNull(
            typeof(RemoteActorOptions).GetProperty(
                nameof(RemoteActorOptions.DefaultTimeout)));
        Assert.Null(typeof(RemoteActorOptions).GetProperty("ClusterName"));
        Assert.Null(typeof(RemoteActorOptions).GetProperty("EndpointName"));
    }

    [Fact]
    public void RemoteActorException_preserves_structured_failure_fields()
    {
        var exception = new RemoteActorException(
            RemoteActorStatus.RouteNotFound,
            ActorId.From("room/1001"),
            "room",
            "join",
            "The route was not found.",
            new NodeId("node-a"),
            "corr-1");

        Assert.Equal(RemoteActorStatus.RouteNotFound, exception.Status);
        Assert.Equal(ActorId.From("room/1001"), exception.ActorId);
        Assert.Equal("room", exception.ActorName);
        Assert.Equal("join", exception.MethodName);
        Assert.Equal(new NodeId("node-a"), exception.Node);
        Assert.Equal("corr-1", exception.CorrelationId);
    }

    private static RemoteActorInvocation CreateInvocation<TRequest>(TRequest request)
    {
        return RemoteActorInvocation.Create(
            new NodeId("node-b"),
            ActorId.From("room/1001"),
            "room",
            "notify",
            methodId: 7,
            request,
            DateTimeOffset.UtcNow.AddMinutes(1));
    }

    private static RemoteActorInvocation CreateInvocation<TRequest, TResult>(
        TRequest request)
    {
        return RemoteActorInvocation.Create<TRequest, TResult>(
            new NodeId("node-b"),
            ActorId.From("room/1001"),
            "room",
            "ping",
            methodId: 8,
            request,
            DateTimeOffset.UtcNow.AddMinutes(1));
    }

    private sealed record TestRequest(string Value);

    private sealed class RecordingTransport : IClusterActorTransport
    {
        private readonly Queue<RemoteActorInvocationResult> askResults;
        public Action? OnAsk { get; init; }

        public RecordingTransport(params RemoteActorInvocationResult[] askResults)
        {
            this.askResults = new Queue<RemoteActorInvocationResult>(askResults);
        }

        public RemoteActorInvocationResult AskResult { get; init; } =
            RemoteActorInvocationResult.Accepted();

        public RemoteActorInvocation? LastAsk { get; private set; }

        public RemoteActorInvocation? LastTell { get; private set; }

        public List<RemoteActorInvocation> AskCalls { get; } = [];

        public ValueTask<RemoteActorInvocationResult> AskAsync(
            RemoteActorInvocation invocation,
            CancellationToken cancellationToken)
        {
            LastAsk = invocation;
            AskCalls.Add(invocation);
            OnAsk?.Invoke();
            return new ValueTask<RemoteActorInvocationResult>(askResults.Count > 0 ? askResults.Dequeue() : AskResult);
        }

        public ValueTask<RemoteActorInvocationResult> TellAsync(
            RemoteActorInvocation invocation,
            CancellationToken cancellationToken)
        {
            LastTell = invocation;
            return new ValueTask<RemoteActorInvocationResult>(RemoteActorInvocationResult.Accepted());
        }
    }

    private sealed class BlockingDirectory : ThrowingDirectory
    {
        public bool Entered { get; private set; }

        public override async ValueTask<ActorDirectoryRecord?> ResolveAsync(
            ActorId actorId, CancellationToken cancellationToken = default)
        {
            Entered = true;
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return null;
        }
    }

    private class ThrowingDirectory : IActorDirectory
    {
        public virtual ValueTask<ActorDirectoryRecord?> ResolveAsync(
            ActorId actorId,
            CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("Directory must not be queried.");

        public ValueTask<ActorActivationAcquireResult> AcquireAsync(
            ActorId actorId,
            NodeReference proposedOwner,
            ActorActivationId proposedActivation,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public ValueTask<bool> ReleaseAsync(
            ActorId actorId,
            ActorActivationId expectedActivation,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }
}
