using System.Reflection;
using Lakona.Rpc.Core;
using Lakona.Rpc.Transport.WebSocket;

namespace Lakona.Rpc.Transport.Tests;

internal static class FrameLimitTestAssertions
{
    public static void UsesDerivedLengthPrefixedBudgets(object transport)
    {
        var accumulator = GetAccumulator(transport);

        Assert.Equal(
            RpcProtocolLimits.DefaultMaxTransportFrameSize,
            GetPrivateField<int>(accumulator, "_maxFrameSize"));
        Assert.Equal(
            RpcProtocolLimits.DefaultMaxLengthPrefixedFrameSize,
            GetPrivateField<int>(accumulator, "_maxBufferedBytes"));
    }

    public static LengthPrefixedFrameAccumulator GetAccumulator(object transport)
    {
        transport = Unwrap(transport);
        // WebSocket's shared framing owner also coordinates receive/dispose.
        var framing = transport.GetType().GetField("_framing", BindingFlags.Instance | BindingFlags.NonPublic);
        return GetPrivateField<LengthPrefixedFrameAccumulator>(framing?.GetValue(transport) ?? transport, "_accumulator");
    }

    public static System.Net.WebSockets.WebSocket GetSocket(object transport) =>
        (System.Net.WebSockets.WebSocket)GetField(Unwrap(transport), "_webSocket");

    private static object Unwrap(object transport) =>
        transport is WsTransport ? GetField(transport, "_client") : transport;

    private static T GetPrivateField<T>(object instance, string name) => Assert.IsType<T>(GetField(instance, name));

    private static object GetField(object instance, string name)
    {
        var field = instance.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(field);
        return field.GetValue(instance)!;
    }
}
