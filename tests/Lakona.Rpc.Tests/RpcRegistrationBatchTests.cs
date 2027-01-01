using Lakona.Rpc.Server;

namespace Lakona.Rpc.Tests;

public sealed class RpcRegistrationBatchTests
{
    [Fact]
    public void FailedBatchDoesNotPublishNamesMethodsOrPerConnectionScopes()
    {
        var registry = new RpcServiceRegistry();
        registry.RegisterRaw(7, 1, (_, _, _, _) => default);
        Assert.Throws<InvalidOperationException>(() => registry.RegisterBatch(staged =>
        {
            var service = staged.RegisterPerConnection(1, (_, _) => new object());
            service.RegisterNotificationName(3, "rollback");
            service.Register<int>(1, (_, _, _) => default);
            Assert.False(registry.TryGetDescriptor(1, 1, out _));
            Assert.Equal("1:3", registry.ResolveNotificationName(1, 3));
            staged.RegisterRaw(7, 1, (_, _, _, _) => default);
        }));
        Assert.True(registry.TryGetDescriptor(7, 1, out _));
        Assert.False(registry.TryGetDescriptor(1, 1, out _));
        Assert.Equal("1:3", registry.ResolveNotificationName(1, 3));

        registry.RegisterBatch(staged =>
        {
            var service = staged.RegisterPerConnection(1, (_, _) => new object());
            service.RegisterNotificationName(3, "published");
            service.Register<int>(1, (_, _, _) => default);
        });
        Assert.True(registry.TryGetDescriptor(1, 1, out _));
        Assert.Equal("published", registry.ResolveNotificationName(1, 3));
    }

    [Fact]
    public void ACompetingRegistrationCannotBeReplacedByAnOlderSnapshot()
    {
        var registry = new RpcServiceRegistry();
        Assert.Throws<InvalidOperationException>(() => registry.RegisterBatch(staged =>
        {
            staged.RegisterRaw(1, 1, (_, _, _, _) => default);
            registry.RegisterRaw(2, 1, (_, _, _, _) => default);
        }));
        Assert.True(registry.TryGetDescriptor(2, 1, out _));
        Assert.False(registry.TryGetDescriptor(1, 1, out _));
    }
}
