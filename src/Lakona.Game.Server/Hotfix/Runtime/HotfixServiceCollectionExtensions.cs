using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Lakona.Game.Server.Hotfix.Abstractions;
using Lakona.Game.Server.Hotfix.Dispatch;
using Lakona.Game.Server.Hotfix.Loading;
using Lakona.Game.Server.Hotfix.Scanning;

namespace Lakona.Game.Server.Hotfix;

public static class HotfixServiceCollectionExtensions
{
    /// <summary>
    /// Registers Hotfix for a custom host. Pass the stable interfaces that every
    /// candidate must implement in <paramref name="requiredServiceContracts"/>.
    /// The standard game host supplies them from the App assembly metadata.
    /// </summary>
    public static IServiceCollection AddLakonaGameHotfix(
        this IServiceCollection services,
        IHotfixAssemblySource source,
        IEnumerable<string>? hostAssemblyNames = null,
        IEnumerable<Type>? requiredServiceContracts = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(source);
        var hostNames = (hostAssemblyNames ?? Array.Empty<string>()).ToArray();
        var requiredContracts = requiredServiceContracts?.ToArray() ?? [];
        return Register(services, source, provider => new HotfixManager(
            provider.GetRequiredService<IHotfixAssemblySource>(), hostNames, requiredContracts, provider));
    }

    internal static IServiceCollection AddLakonaGameHotfix(
        this IServiceCollection services, IHotfixAssemblySource source, HotfixApplicationContract application) =>
        Register(services, source, provider => new HotfixManager(
            application, provider.GetRequiredService<IHotfixAssemblySource>(), provider));

    private static IServiceCollection Register(
        IServiceCollection services, IHotfixAssemblySource source, Func<IServiceProvider, HotfixManager> create)
    {
        services.RemoveAll<IHotfixAssemblySource>();
        services.RemoveAll<IHotfixManager>();
        services.RemoveAll<IHotfixServiceProviderAccessor>();
        services.RemoveAll<IHotfixRuntimeAccessor>();
        services.RemoveAll<HotfixManager>();
        services.AddSingleton(source);
        services.TryAddSingleton<IHotfixServiceInvoker, HotfixServiceInvoker>();
        services.TryAddSingleton<HotfixActorLifecycleInvoker>();
        services.AddSingleton(create);
        services.AddSingleton<IHotfixManager>(provider => provider.GetRequiredService<HotfixManager>());
        services.AddSingleton<IHotfixServiceProviderAccessor>(provider => provider.GetRequiredService<HotfixManager>());
        services.AddSingleton<IHotfixRuntimeAccessor>(provider => provider.GetRequiredService<HotfixManager>());
        return services;
    }

    public static IServiceCollection AddLakonaGameHotfixFileWatcher(
        this IServiceCollection services,
        Action<HotfixFileWatcherOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.AddOptions<HotfixFileWatcherOptions>();
        if (configure is not null)
        {
            services.Configure(configure);
        }

        services.AddHostedService<HotfixFileWatcherHostedService>();
        return services;
    }
}
