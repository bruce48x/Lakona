using System.Reflection;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Lakona.Game.Server.Configuration;
using Lakona.Game.Server.Actors;
using Lakona.Game.Server.Guardrails;
using Lakona.Game.Server.Health;
using Lakona.Game.Server.Hotfix;
using Lakona.Game.Server.Hotfix.Abstractions;
using Lakona.Game.Server.Hotfix.BuildTag;
using Lakona.Game.Server.HotfixAdmin;
using Lakona.Game.Server.Hotfix.Loading;
using Lakona.Game.Server.Management;
using Microsoft.AspNetCore.Builder;

namespace Lakona.Game.Server.Hosting;

internal static class LakonaGameServerBootstrapper
{
    internal static async Task<IHost> BuildAsync(
        string[] args,
        Action<LakonaGameServerBuilder> configure)
    {
        return await BuildAsync(
            args,
            configure,
            DiscoverApplicationAssemblies()).ConfigureAwait(false);
    }

    internal static async Task<IHost> BuildAsyncForTesting(
        string[] args,
        Action<LakonaGameServerBuilder> configure,
        IReadOnlyList<Assembly> applicationAssemblies,
        string? baseDirectory = null)
    {
        return await BuildAsync(args, configure, applicationAssemblies, baseDirectory).ConfigureAwait(false);
    }

    internal static async Task<IHost> BuildAsync(
        string[] args,
        Action<LakonaGameServerBuilder> configure,
        IReadOnlyList<Assembly> applicationAssemblies,
        string? baseDirectory = null)
    {
        baseDirectory ??= AppContext.BaseDirectory;
        ArgumentNullException.ThrowIfNull(configure);
        ArgumentNullException.ThrowIfNull(applicationAssemblies);
        var builder = CreateApplicationBuilder(args);

        var serverBuilder = new LakonaGameServerBuilder(builder);
        configure(serverBuilder);
        serverBuilder.ApplyConfigurationToHostBuilder();

        var runtimeOptions = CreateRuntimeOptions(builder.Configuration);
        builder.Services.AddSingleton(new NodeRoleCatalog(
            runtimeOptions.Node.Roles,
            DiscoverActorTypes(applicationAssemblies)));

        // Full startup
        serverBuilder.ApplyLoggingToHostBuilder();
        LakonaBrand.Print();

        builder.Services.AddSingleton(runtimeOptions);
        builder.Services.AddLakonaGameServer(builder.Configuration);
        builder.Services.AddSingleton(DiscoverRpcServiceCatalog(applicationAssemblies));

        serverBuilder.ApplyServiceRegistrationsToHostBuilder();

        var serviceBinder = serverBuilder.GetServiceBinder();
        foreach (var endpoint in runtimeOptions.Endpoints)
        {
            builder.Services.AddSingleton<IRpcServerConfigurator>(_ =>
                new LakonaEndpointRpcServerConfigurator(endpoint, serviceBinder));
        }

        var clusterOptions = runtimeOptions.ToClusterOptions(builder.Configuration);
        builder.Services.AddSingleton(clusterOptions);

        // Hotfix
        var hotfixBuildTag = HotfixBuildTag.Get(Assembly.GetEntryAssembly() ?? typeof(LakonaGameServer).Assembly);
        var hotfixAdminOptions = CreateDefaultHotfixAdminOptions(builder.Configuration, baseDirectory, hotfixBuildTag);
        foreach (var providerType in DiscoverHotfixRequiredServiceContractProviders(applicationAssemblies))
        {
            builder.Services.TryAddEnumerable(ServiceDescriptor.Singleton(
                typeof(IHotfixRequiredServiceContracts),
                providerType));
        }

        var hostAssemblyNames = GetDefaultHotfixHostAssemblyNames(
                DiscoverHotfixRequiredServiceContracts(applicationAssemblies))
            .Concat(applicationAssemblies.Select(assembly => assembly.GetName().Name!))
            .Distinct(StringComparer.Ordinal).ToArray();
        ConfigureDefaultHotfix(builder.Services, baseDirectory, hotfixAdminOptions, hostAssemblyNames);
        builder.Services.AddLakonaGameHotfixAdmin(options => CopyHotfixAdminOptions(hotfixAdminOptions, options));

        // Gateway (registers RpcServersHostedService)
        builder.Services.AddLakonaGameServerGateway();

        var componentRegistration = await HotfixComponentRegistration.PrepareAsync(
            builder.Services, builder.Configuration, runtimeOptions.Node.Roles,
            CreateDefaultHotfixAssemblySource(baseDirectory, hotfixAdminOptions),
            hostAssemblyNames).ConfigureAwait(false);
        var hotfixAssemblyPath = componentRegistration.AssemblyPath;
        builder.Services.AddSingleton(_ => componentRegistration);
        builder.Services.Replace(ServiceDescriptor.Singleton(
            new LakonaHealthReadinessState(hotfixAssemblyPath)));

        try
        {
            ComponentStateRegistration.Register(builder.Services, applicationAssemblies);
            ConfigureNodeLifecycle(builder.Services);
            LakonaHttpHosting.Configure(builder, runtimeOptions);
            var app = builder.Build();
            try
            {
                app.Services.GetRequiredService<HotfixComponentRegistration>().Initialize(app.Services);
                ValidateStartupRuntime(app.Services, runtimeOptions, clusterOptions, hotfixAssemblyPath);
                LakonaHttpHosting.Map(app);
                return app;
            }
            catch (Exception error)
            {
                try { await app.DisposeAsync().ConfigureAwait(false); }
                catch (Exception cleanup) { throw new AggregateException("Application build and resource cleanup failed.", error, cleanup); }
                throw;
            }
        }
        catch
        {
            componentRegistration.Dispose();
            throw;
        }
    }

    private static void ConfigureNodeLifecycle(IServiceCollection services)
    {
        services.AddSingleton<ILakonaNodeLifecycleParticipant, InitialHotfixLifecycleParticipant>();
    }

    private static WebApplicationBuilder CreateApplicationBuilder(string[] args)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            Args = args,
            ContentRootPath = AppContext.BaseDirectory
        });
        builder.Logging.ClearProviders();
        builder.Services.Configure<ConsoleLifetimeOptions>(options =>
            options.SuppressStatusMessages = true);
        return builder;
    }

    internal static LakonaGameRuntimeOptions CreateRuntimeOptionsForTesting(
        IConfiguration configuration)
    {
        return CreateRuntimeOptions(configuration);
    }

    private static void ValidateStartupRuntime(
        IServiceProvider provider,
        LakonaGameRuntimeOptions runtimeOptions,
        ClusterOptions? clusterOptions,
        string hotfixAssemblyPath)
    {
        var result = provider
            .GetRequiredService<LakonaGameRuntimeValidator>()
            .Validate(runtimeOptions, clusterOptions, hotfixAssemblyPath);

        if (result.Succeeded)
        {
            return;
        }

        var logger = provider
            .GetRequiredService<ILoggerFactory>()
            .CreateLogger("Server.StartupValidation");
        foreach (var diagnostic in result.Diagnostics)
        {
            if (diagnostic.Severity == LakonaGameDiagnosticSeverity.Error)
            {
                logger.LogError(
                    "{Code}: {Message} Repair: {Repair}",
                    diagnostic.Code,
                    diagnostic.Message,
                    diagnostic.Repair);
            }
            else
            {
                logger.LogWarning(
                    "{Code}: {Message} Repair: {Repair}",
                    diagnostic.Code,
                    diagnostic.Message,
                    diagnostic.Repair);
            }
        }

        var errors = result.Diagnostics
            .Where(static diagnostic => diagnostic.Severity == LakonaGameDiagnosticSeverity.Error)
            .ToArray();
        var firstError = errors[0];
        var noun = errors.Length == 1 ? "error" : "errors";
        throw new InvalidOperationException(
            $"{errors.Length} startup validation {noun}. First error {firstError.Code}: {firstError.Message}");
    }

    private static LakonaGameRuntimeOptions CreateRuntimeOptions(IConfiguration configuration)
    {
        return LakonaGameRuntimeOptions.FromConfiguration(configuration);
    }

    internal static LakonaRpcServiceCatalog DiscoverRpcServiceCatalogForTesting(IReadOnlyList<Type> binderTypes)
    {
        return LakonaRpcServiceCatalog.FromTypes(binderTypes);
    }

    internal static LakonaRpcServiceCatalog DiscoverRpcServiceCatalog()
    {
        return DiscoverRpcServiceCatalog(DiscoverApplicationAssemblies());
    }

    private static LakonaRpcServiceCatalog DiscoverRpcServiceCatalog(
        IReadOnlyList<Assembly> applicationAssemblies)
    {
        var binderTypes = applicationAssemblies
            .SelectMany(GetLoadableTypes)
            .Where(static type => typeof(LakonaRpcServiceBinder).IsAssignableFrom(type)
                && !type.IsAbstract
                && !type.IsInterface)
            .OrderBy(static type => type.FullName, StringComparer.Ordinal)
            .ToArray();

        return LakonaRpcServiceCatalog.FromTypes(binderTypes);
    }

    internal static IReadOnlyList<Type> DiscoverHotfixRequiredServiceContractProvidersForTesting(
        IReadOnlyList<Assembly> assemblies)
    {
        return DiscoverHotfixRequiredServiceContractProviders(assemblies);
    }

    internal static IReadOnlyList<Type> DiscoverHotfixRequiredServiceContractsForTesting(
        IReadOnlyList<Assembly> assemblies)
    {
        return DiscoverHotfixRequiredServiceContracts(assemblies);
    }

    internal static IReadOnlyList<Type> DiscoverHotfixRequiredServiceContracts(
        IReadOnlyList<Assembly> assemblies)
    {
        var providerTypes = DiscoverHotfixRequiredServiceContractProviders(assemblies);

        var contracts = new List<Type>();
        foreach (var providerType in providerTypes)
        {
            var provider = (IHotfixRequiredServiceContracts)Activator.CreateInstance(providerType)!;
            contracts.AddRange(provider.ServiceContracts);
        }

        return contracts
            .Distinct()
            .OrderBy(static type => type.FullName, StringComparer.Ordinal)
            .ToArray();
    }

    private static IReadOnlyList<Type> DiscoverHotfixRequiredServiceContractProviders(
        IReadOnlyList<Assembly> assemblies)
    {
        return assemblies
            .SelectMany(GetLoadableTypes)
            .Where(static type => typeof(IHotfixRequiredServiceContracts).IsAssignableFrom(type)
                && !type.IsAbstract
                && !type.IsInterface
                && type.GetConstructor(Type.EmptyTypes) is not null)
            .OrderBy(static type => type.FullName, StringComparer.Ordinal)
            .ToArray();
    }

    private static IReadOnlyList<Assembly> DiscoverApplicationAssemblies()
    {
        var assemblies = new List<Assembly>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var entryAssembly = Assembly.GetEntryAssembly();

        if (entryAssembly is not null)
        {
            AddAssembly(entryAssembly);
        }

        var entryName = entryAssembly?.GetName().Name ?? "";
        foreach (var assembly in AppDomain.CurrentDomain.GetAssemblies())
        {
            var name = assembly.GetName().Name;
            if (string.IsNullOrWhiteSpace(name))
            {
                continue;
            }

            if (assembly == typeof(LakonaGameServer).Assembly
                || (!string.IsNullOrWhiteSpace(entryName)
                    && name.StartsWith(entryName, StringComparison.OrdinalIgnoreCase)))
            {
                AddAssembly(assembly);
            }
        }

        return assemblies;

        void AddAssembly(Assembly assembly)
        {
            var name = assembly.GetName().Name;
            if (!string.IsNullOrWhiteSpace(name) && seen.Add(name))
            {
                assemblies.Add(assembly);
            }
        }
    }

    private static IEnumerable<Type> GetLoadableTypes(Assembly assembly)
    {
        try
        {
            return assembly.GetTypes();
        }
        catch (ReflectionTypeLoadException ex)
        {
            return ex.Types.Where(static type => type is not null)!;
        }
    }

    private static IReadOnlyList<Type> DiscoverActorTypes(IEnumerable<Assembly> assemblies)
    {
        return assemblies
            .SelectMany(GetLoadableTypes)
            .Where(static type => IsActorType(type))
            .OrderBy(static type => type.FullName, StringComparer.Ordinal)
            .ToArray();
    }

    private static bool IsActorType(Type type)
    {
        for (var current = type.BaseType; current is not null; current = current.BaseType)
        {
            if (current.IsGenericType
                && current.GetGenericTypeDefinition() == typeof(Actor<>))
            {
                return true;
            }
        }

        return false;
    }

    internal static IReadOnlyList<string> GetDefaultHotfixHostAssemblyNames()
    {
        return GetDefaultHotfixHostAssemblyNames(
            DiscoverHotfixRequiredServiceContracts(DiscoverApplicationAssemblies()));
    }

    internal static IReadOnlyList<string> GetDefaultHotfixHostAssemblyNames(
        IReadOnlyList<Type> requiredContractTypes)
    {
        ArgumentNullException.ThrowIfNull(requiredContractTypes);
        var names = new HashSet<string>(StringComparer.Ordinal)
        {
            typeof(ILakonaGameServer).Assembly.GetName().Name!
        };

        foreach (var contract in requiredContractTypes)
        {
            AddAssemblyName(contract.Assembly);
        }

        if (Assembly.GetEntryAssembly() is { } entryAssembly)
        {
            AddAssemblyName(entryAssembly);
        }

        return names.OrderBy(static name => name, StringComparer.Ordinal).ToArray();

        void AddAssemblyName(Assembly assembly)
        {
            var name = assembly.GetName().Name;
            if (!string.IsNullOrWhiteSpace(name))
            {
                names.Add(name);
            }
        }
    }

    internal static void ConfigureDefaultHotfixForTesting(
        IServiceCollection services,
        string baseDirectory,
        string buildTag)
    {
        ConfigureDefaultHotfix(
            services,
            baseDirectory,
            new HotfixAdminOptions
            {
                DebugWatcher = "Off",
                HotfixRoot = Path.Combine(baseDirectory, "hotfix"),
                BuildTag = buildTag
            });
    }

    private static void ConfigureDefaultHotfix(
        IServiceCollection services,
        string baseDirectory,
        HotfixAdminOptions adminOptions,
        IReadOnlyList<string>? hostAssemblyNames = null)
    {
        var hotfixDirectory = Path.Combine(baseDirectory, "hotfix");
        var source = CreateDefaultHotfixAssemblySource(baseDirectory, adminOptions);
        services.AddLakonaGameHotfix(source, hostAssemblyNames: hostAssemblyNames ?? GetDefaultHotfixHostAssemblyNames());
        if (IsDebugWatcherEnabled(adminOptions))
        {
            services.AddLakonaGameHotfixFileWatcher(options =>
            {
                options.Directory = hotfixDirectory;
                options.Filter = "reload.signal";
            });
        }
    }

    internal static IHotfixAssemblySource CreateDefaultHotfixAssemblySourceForTesting(
        string baseDirectory,
        HotfixAdminOptions adminOptions)
    {
        return CreateDefaultHotfixAssemblySource(baseDirectory, adminOptions);
    }

    private static IHotfixAssemblySource CreateDefaultHotfixAssemblySource(
        string baseDirectory,
        HotfixAdminOptions adminOptions)
    {
        var hotfixDirectory = Path.Combine(baseDirectory, "hotfix");
        return IsDebugWatcherEnabled(adminOptions)
            ? new CurrentDirectoryHotfixAssemblySource(hotfixDirectory, "Server.Hotfix.dll")
            : new VersionPointerHotfixAssemblySource(hotfixDirectory, "current.txt", "Server.Hotfix.dll");
    }

    private static HotfixAdminOptions CreateDefaultHotfixAdminOptions(
        IConfiguration configuration,
        string baseDirectory,
        string buildTag)
    {
        var options = new HotfixAdminOptions();
        var section = configuration.GetSection("Lakona:Hotfix");
        section.Bind(options);
        options.HotfixRoot = Path.Combine(baseDirectory, "hotfix");
        options.BuildTag = buildTag;
        return options;
    }

    private static void CopyHotfixAdminOptions(HotfixAdminOptions source, HotfixAdminOptions target)
    {
        target.HotfixRoot = source.HotfixRoot;
        target.BuildTag = source.BuildTag;
        target.DebugWatcher = source.DebugWatcher;
    }

    private static bool IsDebugWatcherEnabled(HotfixAdminOptions options)
    {
        return options.DebugWatcher.Equals("On", StringComparison.OrdinalIgnoreCase);
    }
}
