using Lakona.Rpc.Server;
using Lakona.Rpc.Serializer.MemoryPack;
using Lakona.Rpc.Transport.Kcp;
using Samples.Server;

var builder = RpcServerHostBuilder.Create()
    .UseCommandLine(args)
    .UseSerializer(new MemoryPackRpcSerializer());

return await SampleServer.RunAsync(builder, "KCP",
    (port, _) => new(new KcpConnectionAcceptor(port, builder.Limits.MaxPendingAcceptedConnections)));
