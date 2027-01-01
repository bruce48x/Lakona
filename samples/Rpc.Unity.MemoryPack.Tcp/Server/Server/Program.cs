using Lakona.Rpc.Server;
using Lakona.Rpc.Serializer.MemoryPack;
using Lakona.Rpc.Transport.Tcp;
using Samples.Server;

var builder = RpcServerHostBuilder.Create()
    .UseSerializer(new MemoryPackRpcSerializer())
    .UseKeepAlive(TimeSpan.FromSeconds(15), TimeSpan.FromSeconds(45))
    .UseCommandLine(args);

return await SampleServer.RunAsync(builder, "TCP",
    (port, _) => new(new TcpConnectionAcceptor(port)));
