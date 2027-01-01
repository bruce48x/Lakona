using Lakona.Game.Server.Configuration;
using Lakona.Game.Server.Guardrails.Rules;
using Lakona.Game.Server.Hosting;

namespace Lakona.Game.Server.Guardrails;

/// <summary>Validates the framework's effective configuration using its built-in checks.</summary>
public sealed class LakonaGameRuntimeValidator
{
    private readonly LakonaEndpointRegistrations? _endpointRegistry;

    /// <summary>Validates configuration outside a host using the built-in endpoint serializer names.</summary>
    public LakonaGameRuntimeValidator() { }

    internal LakonaGameRuntimeValidator(LakonaEndpointRegistrations? endpointRegistry) =>
        _endpointRegistry = endpointRegistry;

    public LakonaGameValidationResult Validate(
        LakonaGameRuntimeOptions runtime,
        ClusterOptions? clusterOptions = null,
        string? hotfixAssemblyPath = null)
    {
        ArgumentNullException.ThrowIfNull(runtime);
        hotfixAssemblyPath ??= Path.Combine(AppContext.BaseDirectory, "hotfix", "Server.Hotfix.dll");
        return new LakonaGameValidationResult(
        [
            .. ValidateConfiguration(runtime, clusterOptions).Diagnostics,
            .. EndpointRule.ValidateRegistrations(runtime, _endpointRegistry, null),
            .. HotfixSourceRule.Validate(hotfixAssemblyPath)
        ]);
    }

    internal LakonaGameValidationResult ValidateComposition(LakonaGameRuntimeOptions runtime,
        LakonaRpcServiceCatalog catalog, string hotfixAssemblyPath) =>
        new([
            .. EndpointRule.ValidateRegistrations(runtime, _endpointRegistry, catalog),
            .. HotfixSourceRule.Validate(hotfixAssemblyPath)
        ]);

    internal static LakonaGameValidationResult ValidateConfiguration(
        LakonaGameRuntimeOptions runtime, ClusterOptions? clusterOptions = null)
    {
        return new LakonaGameValidationResult(
        [
            .. NodeIdentityRule.Validate(runtime.Node.Id, clusterOptions?.NodeId),
            .. EndpointRule.Validate(runtime),
            .. ClusterEndpointRule.Validate(runtime),
            .. HeartbeatRule.Validate(runtime),
            .. NodeRoleConfigurationRule.Validate(runtime),
            .. ManagementAdminRule.Validate(runtime)
        ]);
    }
}
