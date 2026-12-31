using System.Net.Sockets;
using Lakona.Rpc.Core;
using Lakona.Rpc.Server;

namespace Samples.Server;

internal sealed class SampleServer : IRpcServerLifecycleObserver
{
    private bool listening;

    public static async Task<int> RunAsync(RpcServerHostBuilder builder, string transport,
        Func<int, CancellationToken, ValueTask<IRpcConnectionAcceptor>> bind)
    {
        var port = builder.ResolvePort(20000);
        var observer = new SampleServer();
        builder.UseAcceptor(token => bind(port, token)).UseServerLifecycleObserver(observer);

        using var shutdown = new CancellationTokenSource();
        void Cancel(object? sender, ConsoleCancelEventArgs args)
        {
            args.Cancel = true;
            shutdown.Cancel();
        }

        Console.CancelKeyPress += Cancel;
        try
        {
            await builder.RunAsync(shutdown.Token);
            return 0;
        }
        catch (Exception ex) when (!observer.listening &&
            ex.GetBaseException() is SocketException { SocketErrorCode: SocketError.AddressAlreadyInUse })
        {
            Console.Error.WriteLine($"{transport} port {port} is already in use. " +
                "Stop the previous server in its terminal or select a different -Port.");
            return 1;
        }
        finally
        {
            Console.CancelKeyPress -= Cancel;
        }
    }

    public ValueTask OnListeningAsync(RpcServerListeningContext context, CancellationToken cancellationToken)
    {
        listening = true;
        Console.WriteLine($"Listening on {context.ListenAddress}");
        return default;
    }
}
