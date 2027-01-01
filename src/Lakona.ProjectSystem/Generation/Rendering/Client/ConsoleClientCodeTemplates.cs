using Lakona.ProjectSystem.Generation.Domain;

namespace Lakona.ProjectSystem.Generation.Rendering.Client;

internal static class ConsoleClientCodeTemplates
{
    public static string RenderProgram(LakonaProjectSpec spec)
    {
        var webSocket = spec.Transport == TransportKind.WebSocket;
        return $$"""
        using System;
        using Client.ClientRuntime;
        using Client.LoadScenarios;
        using Client.Generated;
        using Shared.Contracts.Game;
        using System.Threading.Channels;

        if (args.Length == 0)
        {
            PrintUsage();
            return 1;
        }

        try
        {
            switch (args[0])
            {
                case "smoke":
                    return await RunSmokeAsync(args[1..]);
                case "load":
                    return await RunLoadAsync(args[1..]);
                default:
                    return PrintUsageAndReturnError();
            }
        }
        catch (OperationCanceledException) when (args[0] == "smoke")
        {
            Console.Error.WriteLine("Smoke timed out. Check connectivity, world updates and server disconnect detection.");
            return 3;
        }
        catch (ArgumentException ex)
        {
            Console.Error.WriteLine(ex.Message);
            PrintUsage();
            return 1;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Unexpected failure: {ex.Message}");
            return 3;
        }

        static async Task<int> RunSmokeAsync(string[] args)
        {
            var settings = ParseClientSettings(args, allowLoadOptions: false);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            var ct = timeout.Token;
            var run = Guid.NewGuid().ToString("N")[..8];
            var updates = new SmokeUpdates();
            await using var observer = GameClientFactory.Create(settings, updates);
            var first = await JoinAsync(observer, "watch-" + run, ct);
            await observer.Api.Shared.Game.SubmitInputAsync(new PlayerInput { DirectionX = 1f });
            long tick;
            long peerId;
            await using (var peer = GameClientFactory.Create(settings))
            {
                var second = await JoinAsync(peer, "guest-" + run, ct);
                peerId = second.PlayerId;
                tick = await updates.WaitForPlayerAsync(peerId, first.World.Tick, ct);
            }

            // Check live pushes after the peer closes, then exercise the listener again.
            tick = await updates.WaitForPlayerAsync(first.PlayerId, tick, ct, departed: peerId);
            await using var newcomer = GameClientFactory.Create(settings);
            var third = await JoinAsync(newcomer, "next-" + run, ct);
            tick = await updates.WaitForPlayerAsync(third.PlayerId, tick, ct);
            Console.WriteLine($"Smoke succeeded. player={first.PlayerId} tick={tick} joined={third.PlayerId}");
            return 0;
        }

        static async Task<LoginReply> JoinAsync(LakonaGameClient client, string name, CancellationToken ct)
        {
            await client.ConnectAsync(ct);
            var reply = await client.Api.Shared.Game.LoginAsync(new LoginRequest { PlayerName = name });
            if (!reply.Success) throw new InvalidOperationException(reply.Error);
            return reply;
        }

        static async Task<int> RunLoadAsync(string[] args)
        {
            var options = ParseLoadOptions(args);
            var scenario = new GameLoadScenario(new GameLoadScenarioOptions(options.ClientSettings, options.InputRatePerUser));
            var runner = new Lakona.Game.LoadTesting.LoadRunner();
            var summary = await runner.RunAsync(scenario, new Lakona.Game.LoadTesting.LoadRunOptions(options.Users, options.RampUp, options.Duration));
            Console.WriteLine(Lakona.Game.LoadTesting.LoadRunSummaryFormatter.Format(summary));
            if (summary.FailedOperations > 0 || summary.FailedUsers > 0)
            {
                return 2;
            }
            if (!summary.Latencies.Any(item => item.OperationName == "login" && item.Count > 0))
            {
                Console.Error.WriteLine("No successful login was observed during the run.");
                return 3;
            }

            return 0;
        }

        static ConsoleClientSettings ParseClientSettings(string[] args, bool allowLoadOptions)
        {
            var host = "127.0.0.1";
            var port = {{spec.ServerPort}};
            {{(webSocket ? """var path = "/ws";""" : string.Empty)}}
            for (var index = 0; index < args.Length; index++)
            {
                switch (args[index])
                {
                    case "--host":
                        host = ReadValue(args, ref index, "--host");
                        break;
                    case "--port":
                        port = int.Parse(ReadValue(args, ref index, "--port"), System.Globalization.CultureInfo.InvariantCulture);
                        break;
                    {{(webSocket ? """case "--path": path = ReadValue(args, ref index, "--path"); break;""" : string.Empty)}}
                    case "--users":
                    case "--ramp-up":
                    case "--duration":
                    case "--input-rate":
                        if (!allowLoadOptions)
                        {
                            throw new ArgumentException($"Unsupported option '{args[index]}'.");
                        }

                        index++;
                        break;
                    default:
                        throw new ArgumentException($"Unsupported option '{args[index]}'.");
                }
            }

            return new ConsoleClientSettings(host, port{{(webSocket ? ", path" : string.Empty)}});
        }

        static LoadCommandOptions ParseLoadOptions(string[] args)
        {
            var settings = ParseClientSettings(args, allowLoadOptions: true);
            int? users = null;
            TimeSpan rampUp = TimeSpan.Zero;
            TimeSpan? duration = null;
            var messageRate = 10;
            for (var index = 0; index < args.Length; index++)
            {
                switch (args[index])
                {
                    case "--host":
                    case "--port":
                    {{(webSocket ? """case "--path":""" : string.Empty)}}
                        index++;
                        break;
                    case "--users":
                        users = int.Parse(ReadValue(args, ref index, "--users"), System.Globalization.CultureInfo.InvariantCulture);
                        break;
                    case "--ramp-up":
                        rampUp = ParseDuration(ReadValue(args, ref index, "--ramp-up"));
                        break;
                    case "--duration":
                        duration = ParseDuration(ReadValue(args, ref index, "--duration"));
                        break;
                    case "--input-rate":
                        messageRate = int.Parse(ReadValue(args, ref index, "--input-rate"), System.Globalization.CultureInfo.InvariantCulture);
                        break;
                    default:
                        throw new ArgumentException($"Unsupported option '{args[index]}'.");
                }
            }

            if (users is null || users <= 0)
            {
                throw new ArgumentException("--users is required and must be greater than zero.");
            }

            if (duration is null || duration <= TimeSpan.Zero)
            {
                throw new ArgumentException("--duration is required and must be greater than zero.");
            }

            if (rampUp < TimeSpan.Zero)
            {
                throw new ArgumentException("--ramp-up must be zero or positive.");
            }

            if (messageRate < 0)
            {
                throw new ArgumentException("--input-rate must be zero or positive.");
            }

            return new LoadCommandOptions(settings, users.Value, rampUp, duration.Value, messageRate);
        }

        static string ReadValue(string[] args, ref int index, string option)
        {
            if (index + 1 >= args.Length)
            {
                throw new ArgumentException($"{option} requires a value.");
            }

            return args[++index];
        }

        static TimeSpan ParseDuration(string value)
        {
            var suffixes = new[] { "ms", "s", "m", "h" };
            foreach (var suffix in suffixes)
            {
                if (!value.EndsWith(suffix, StringComparison.Ordinal))
                {
                    continue;
                }

                var numberText = value[..^suffix.Length];
                var number = int.Parse(numberText, System.Globalization.CultureInfo.InvariantCulture);
                return suffix switch
                {
                    "ms" => TimeSpan.FromMilliseconds(number),
                    "s" => TimeSpan.FromSeconds(number),
                    "m" => TimeSpan.FromMinutes(number),
                    "h" => TimeSpan.FromHours(number),
                    _ => throw new ArgumentOutOfRangeException(nameof(value))
                };
            }

            throw new ArgumentException($"Invalid duration '{value}'. Use ms, s, m, or h.");
        }

        static int PrintUsageAndReturnError()
        {
            PrintUsage();
            return 1;
        }

        static void PrintUsage()
        {
            Console.Error.WriteLine("Usage:");
            Console.Error.WriteLine("  dotnet run -- smoke [--host 127.0.0.1] [--port {{spec.ServerPort}}]{{(webSocket ? " [--path /ws]" : string.Empty)}}");
            Console.Error.WriteLine("  dotnet run -- load --users 100 --duration 5m [--ramp-up 30s] [--input-rate 10]");
        }

        internal sealed record LoadCommandOptions(
            ConsoleClientSettings ClientSettings,
            int Users,
            TimeSpan RampUp,
            TimeSpan Duration,
            int InputRatePerUser);

        sealed class SmokeUpdates : IGameCallback
        {
            private readonly Channel<WorldSnapshot> _updates = Channel.CreateBounded<WorldSnapshot>(
                new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropOldest });

            public void OnWorldUpdated(WorldSnapshot snapshot) => _updates.Writer.TryWrite(snapshot);

            public async Task<long> WaitForPlayerAsync(long id, long after, CancellationToken ct, long? departed = null)
            {
                while (true)
                {
                    var snapshot = await _updates.Reader.ReadAsync(ct);
                    if (snapshot.Tick > after && snapshot.Players.Any(player => player.PlayerId == id) &&
                        (!departed.HasValue || snapshot.Players.All(player => player.PlayerId != departed.Value)))
                        return snapshot.Tick;
                }
            }
        }
        """;
    }

    public static string RenderConsoleClientSettings(LakonaProjectSpec spec)
    {
        return $$"""
        namespace Client.ClientRuntime;

        public sealed record ConsoleClientSettings(string Host, int Port{{(spec.Transport == TransportKind.WebSocket ? ", string Path" : string.Empty)}});
        """;
    }

    public static string RenderGameClientFactory(LakonaProjectSpec spec)
    {
        return $$"""
        using Lakona.Game.Client;
        using Lakona.Rpc.Client;
        using Lakona.Rpc.Core;
        using Microsoft.Extensions.Logging;
        using Client.Generated;
        using Shared.Contracts.Game;
        {{RenderSerializerUsing(spec.Serializer)}}
        {{RenderTransportUsing(spec.Transport)}}

        namespace Client.ClientRuntime;

        public static class GameClientFactory
        {
            // Replace this provider to use Serilog or another project-specific logger.
            private static readonly ILoggerFactory ClientLoggerFactory = LoggerFactory.Create(static logging =>
            {
                logging.AddSimpleConsole(options =>
                {
                    options.SingleLine = true;
                    options.TimestampFormat = "HH:mm:ss ";
                });
                logging.SetMinimumLevel(LogLevel.Information);
            });

            public static LakonaGameClient Create(ConsoleClientSettings settings, IGameCallback? callback = null)
            {
                var options = new LakonaGameClientOptions(
                    {{RenderTransportExpression(spec.Transport)}},
                    {{RenderSerializerExpression(spec.Serializer)}})
                {
                    LoggerFactory = ClientLoggerFactory
                };
                return new LakonaGameClient(
                    options.UseSecurity(ConfigureTransportSecurity),
                    callback ?? new ConsoleGameCallback());
            }

            {{ClientTransportTemplates.PathHelper(spec.Transport)}}

            private static void ConfigureTransportSecurity(TransportSecurityConfig security)
            {
                security.EnableCompression = false;
                security.CompressionThresholdBytes = 1024;
                security.EnableEncryption = false;
                security.EncryptionKeyBase64 = null;
            }

            private sealed class ConsoleGameCallback : IGameCallback
            {
                public void OnWorldUpdated(WorldSnapshot snapshot)
                {
                }
            }
        }
        """;
    }

    public static string RenderGameLoadScenario()
    {
        return """
        using Client.ClientRuntime;
        using Lakona.Game.LoadTesting;
        using Shared.Contracts.Game;

        namespace Client.LoadScenarios;

        public sealed class GameLoadScenario : ILoadScenario
        {
            private readonly GameLoadScenarioOptions options;

            public GameLoadScenario(GameLoadScenarioOptions options)
            {
                this.options = options;
            }

            public string Name => "arena-game";

            public async ValueTask RunUserAsync(LoadUserContext context, CancellationToken cancellationToken)
            {
                await using var client = GameClientFactory.Create(options.ClientSettings);
                await context.MeasureAsync("connect", token => client.ConnectAsync(token), cancellationToken);
                var game = client.Api.Shared.Game;
                await context.MeasureAsync("login", async token =>
                {
                    token.ThrowIfCancellationRequested();
                    var reply = await game.LoginAsync(new LoginRequest { PlayerName = context.UserName });
                    if (reply == null || !reply.Success)
                    {
                        throw new InvalidOperationException(reply?.Error ?? "Login did not return a reply.");
                    }
                }, cancellationToken);

                if (options.InputRatePerUser == 0)
                {
                    await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                    return;
                }

                var delay = TimeSpan.FromSeconds(1.0 / options.InputRatePerUser);
                var inputIndex = 0;
                while (!cancellationToken.IsCancellationRequested)
                {
                    await context.MeasureAsync("input", async token =>
                    {
                        token.ThrowIfCancellationRequested();
                        var angle = inputIndex++ * 0.25;
                        await game.SubmitInputAsync(new PlayerInput
                        {
                            DirectionX = (float)Math.Cos(angle),
                            DirectionY = (float)Math.Sin(angle)
                        });
                    }, cancellationToken);
                    await Task.Delay(delay, cancellationToken);
                }
            }
        }
        """;
    }

    public static string RenderGameLoadScenarioOptions()
    {
        return """
        using Client.ClientRuntime;

        namespace Client.LoadScenarios;

        public sealed record GameLoadScenarioOptions(ConsoleClientSettings ClientSettings, int InputRatePerUser);
        """;
    }

    private static string RenderTransportUsing(TransportKind transport) => transport switch
    {
        TransportKind.Tcp => "using Lakona.Rpc.Transport.Tcp;",
        TransportKind.WebSocket => "using Lakona.Rpc.Transport.WebSocket;",
        TransportKind.Kcp => "using Lakona.Rpc.Transport.Kcp;",
        _ => throw new ArgumentOutOfRangeException(nameof(transport), transport, null)
    };

    private static string RenderSerializerUsing(SerializerKind serializer) => serializer switch
    {
        SerializerKind.Json => "using Lakona.Rpc.Serializer.Json;",
        SerializerKind.MemoryPack => "using Lakona.Rpc.Serializer.MemoryPack;",
        _ => throw new ArgumentOutOfRangeException(nameof(serializer), serializer, null)
    };

    private static string RenderTransportExpression(TransportKind transport) => transport switch
    {
        TransportKind.Tcp => "new TcpTransport(settings.Host, settings.Port)",
        TransportKind.WebSocket => "new WsTransport($\"ws://{settings.Host}:{settings.Port}{NormalizePath(settings.Path)}\")",
        TransportKind.Kcp => "new KcpTransport(settings.Host, settings.Port)",
        _ => throw new ArgumentOutOfRangeException(nameof(transport), transport, null)
    };

    private static string RenderSerializerExpression(SerializerKind serializer) => serializer switch
    {
        SerializerKind.Json => "new JsonRpcSerializer()",
        SerializerKind.MemoryPack => "new MemoryPackRpcSerializer()",
        _ => throw new ArgumentOutOfRangeException(nameof(serializer), serializer, null)
    };
}
