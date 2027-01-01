using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Lakona.Game.Server.Sessions;
using Lakona.Game.Server.Configuration;

namespace Lakona.Game.Server.ReliablePush;

public static class ReliablePushServiceCollectionExtensions
{
    public static IServiceCollection AddLakonaGameServerReliablePush(
        this IServiceCollection services,
        Action<ReliablePushOptions>? configure = null)
        => Register(services, new ReliablePushOptions(), configure);

    public static IServiceCollection AddLakonaGameServerReliablePush(
        this IServiceCollection services,
        IConfiguration configuration,
        Action<ReliablePushOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        return Register(services, ReliablePushOptions.FromConfiguration(
            configuration.GetSection("Lakona:ReliablePush")), configure);
    }

    internal static void AddRuntimeReliablePush(this IServiceCollection services)
    {
        services.TryAddSingleton(provider => provider.GetRequiredService<LakonaGameRuntimeOptions>().ReliablePush);
        AddServices(services);
    }

    private static IServiceCollection Register(IServiceCollection services, ReliablePushOptions options,
        Action<ReliablePushOptions>? configure)
    {
        configure?.Invoke(options);
        options.Validate();
        services.TryAddSingleton(options);
        AddServices(services);
        return services;
    }

    private static void AddServices(IServiceCollection services)
    {
        services.TryAddSingleton<IReliablePushReplayBuffer, ReliablePushReplayBuffer>();
        services.TryAddSingleton<IReliablePushRuntime, ReliablePushRuntime>();
        services.TryAddEnumerable(
            ServiceDescriptor.Singleton<IGameSessionLifecycleHandler, ReliablePushSessionLifecycleHandler>());
    }
}
