using Lakona.Rpc.Server;
using Lakona.Rpc.Serializer.Json;
using Lakona.Rpc.Transport.WebSocket;
using Samples.Server;

var builder = RpcServerHostBuilder.Create()
    .UseCommandLine(args)
    .UseSerializer(new JsonRpcSerializer())
    .UseKeepAlive(TimeSpan.FromSeconds(15), TimeSpan.FromSeconds(45));

return await SampleServer.RunAsync(builder, "WebSocket",
    async (port, token) => await WsConnectionAcceptor.CreateAsync(
        port, "/ws", "127.0.0.1", builder.Limits.MaxPendingAcceptedConnections, token));
