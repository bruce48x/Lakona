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
using Lakona.Game.Server.Hotfix.Scanning;
using Lakona.Game.Server.Hotfix.BuildTag;
using Lakona.Game.Server.HotfixAdmin;
using Lakona.Game.Server.Hotfix.Loading;
using Lakona.Game.Server.Management;
using Microsoft.AspNetCore.Builder;

namespace Lakona.Game.Server.Hosting;

internal static class LakonaGameServerBootstrapper
{
    internal static Task<IHost> BuildAsync(string[] args, Action<LakonaGameServerBuilder> configure) =>
        BuildAsync(args, configure, Assembly.GetEntryAssembly()
            ?? throw new InvalidOperationException("No entry assembly. Pass the ServerApp assembly to LakonaGameServer.BuildAsync."));

    internal static async Task<IHost> BuildAsync(
        string[] args,
        Action<LakonaGameServerBuilder> configure,
        Assembly applicationAssembly,
        string? baseDirectory = null)
    {
        baseDirectory ??= AppContext.BaseDirectory;
        ArgumentNullException.ThrowIfNull(configure);
        var application = HotfixApplicationContract.FromApp(applicationAssembly);
        var builder = CreateApplicationBuilder(args);

        var serverBuilder = new LakonaGameServerBuilder(builder);
        configure(serverBuilder);
        serverBuilder.ApplyConfigurationToHostBuilder();

        var runtimeOptions = CreateRuntimeOptions(builder.Configuration);
        var preflight = LakonaGameRuntimeValidator.ValidateConfiguration(runtimeOptions);
        ThrowIfInvalid(preflight);
        builder.Services.AddSingleton(new NodeRoleCatalog(
            runtimeOptions.Node.Roles,
            DiscoverActorTypes(applicationAssembly)));

        // Full startup
        serverBuilder.ApplyLoggingToHostBuilder();
        LakonaBrand.Print();

        builder.Services.AddSingleton(runtimeOptions);
        builder.Services.AddLakonaGameServer(builder.Configuration);
        RegisterApplicationServices(builder.Services, application);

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
        var hotfixBuildTag = HotfixBuildTag.Get(applicationAssembly);
        var hotfixAdminOptions = CreateDefaultHotfixAdminOptions(builder.Configuration, baseDirectory, hotfixBuildTag);
        ConfigureDefaultHotfix(builder.Services, baseDirectory, hotfixAdminOptions, application);
        builder.Services.AddLakonaGameHotfixAdmin(options => CopyHotfixAdminOptions(hotfixAdminOptions, options));

        // Gateway (registers RpcServersHostedService)
        builder.Services.AddLakonaGameServerGateway();

        var states = ComponentStateRegistration.Register(builder.Services, [applicationAssembly]);
        var componentRegistration = await HotfixComponentRegistration.PrepareAsync(
            builder.Services, builder.Configuration, runtimeOptions.Node.Roles,
            CreateDefaultHotfixAssemblySource(baseDirectory, hotfixAdminOptions),
            application.HostAssemblyNames, application, states).ConfigureAwait(false);
        var hotfixAssemblyPath = componentRegistration.AssemblyPath;
        builder.Services.AddSingleton(_ => componentRegistration);
        builder.Services.Replace(ServiceDescriptor.Singleton(
            new LakonaHealthReadinessState(hotfixAssemblyPath)));

        try
        {
            ConfigureNodeLifecycle(builder.Services);
            LakonaHttpHosting.Configure(builder, runtimeOptions);
            var app = builder.Build();
            try
            {
                ValidateStartupRuntime(app.Services, runtimeOptions, hotfixAssemblyPath, preflight);
                app.Services.GetRequiredService<LakonaEndpointRuntimeRegistry>();
                app.Services.GetRequiredService<HotfixComponentRegistration>().Initialize(app.Services);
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

        // Prepare the public host's complete descriptors after application
        // services have started. Admission still waits for ApplicationStarted,
        // including when the host was configured for concurrent startup.
        var startup = services.Single(d => d.ServiceType == typeof(IHostedService) &&
            d.ImplementationType == typeof(LakonaServerStartupHostedService));
        services.Remove(startup);
        services.Add(startup);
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
        string hotfixAssemblyPath,
        LakonaGameValidationResult preflight)
    {
        var result = provider
            .GetRequiredService<LakonaGameRuntimeValidator>()
            .ValidateComposition(runtimeOptions, provider.GetRequiredService<LakonaRpcServiceCatalog>(), hotfixAssemblyPath);

        if (preflight.Diagnostics.Count == 0 && result.Diagnostics.Count == 0)
        {
            return;
        }

        var logger = provider
            .GetRequiredService<ILoggerFactory>()
            .CreateLogger("Server.StartupValidation");
        foreach (var diagnostic in preflight.Diagnostics.Concat(result.Diagnostics))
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

        ThrowIfInvalid(result);
    }

    private static void ThrowIfInvalid(LakonaGameValidationResult result)
    {
        if (result.Succeeded) return;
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

    internal static void RegisterApplicationServices(IServiceCollection services, HotfixApplicationContract application)
    {
        LakonaGameGeneratedServiceRegistrationDiscovery.RegisterDiscovered(services, application.Assembly);
        var binderTypes = application.Assembly.GetTypes()
            .Where(static type => typeof(LakonaRpcServiceBinder).IsAssignableFrom(type)
                && !type.IsAbstract
                && !type.IsInterface)
            .OrderBy(static type => type.FullName, StringComparer.Ordinal)
            .ToArray();

        services.AddSingleton(LakonaRpcServiceCatalog.FromTypes(binderTypes));
    }

    internal static IReadOnlyList<Type> DiscoverActorTypes(Assembly applicationAssembly)
    {
        return applicationAssembly.GetTypes()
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

    internal static void ConfigureDefaultHotfix(
        IServiceCollection services,
        string baseDirectory,
        HotfixAdminOptions adminOptions,
        HotfixApplicationContract application)
    {
        var hotfixDirectory = Path.Combine(baseDirectory, "hotfix");
        var source = CreateDefaultHotfixAssemblySource(baseDirectory, adminOptions);
        services.AddLakonaGameHotfix(source, application);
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
        if (!IsDebugWatcherEnabled(adminOptions))
            return new VersionPointerHotfixAssemblySource(hotfixDirectory, adminOptions.BuildTag);

        if (File.Exists(Path.Combine(baseDirectory, "lakona-server.json")))
            throw new InvalidOperationException(
                "Lakona:Hotfix:DebugWatcher=On is incompatible with a full server package. " +
                "Remove the development override or set it to Off to load hotfix/current.txt.");

        return new CurrentDirectoryHotfixAssemblySource(hotfixDirectory, "Server.Hotfix.dll");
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
