using Lakona.Game.Server.Hotfix.Dispatch;
using Lakona.Game.Server.Hotfix.Abstractions;
using Microsoft.Extensions.DependencyInjection;

namespace Lakona.Game.Server.Hotfix.Scanning;

public sealed record HotfixBehaviorScanResult(
    IReadOnlyList<HotfixMethodBinding> Methods,
    IReadOnlyList<HotfixServiceMethodBinding> Services,
    IReadOnlyList<HotfixActorMethodDescriptor> ActorMethods,
    IReadOnlyList<ActorStartupDeclaration> ActorStartups,
    IReadOnlyList<ActorPlacementDeclaration> ActorPlacements,
    IReadOnlyList<HotfixActorLifecycleDescriptor> ActorLifecycles,
    IReadOnlyList<HotfixTimerMethodDescriptor> TimerMethods,
    IReadOnlyList<ServiceDescriptor> StartupServices,
    IReadOnlyList<string> Diagnostics)
{
    internal HotfixContractIndex? Manifest { get; init; }

    public IReadOnlyList<HotfixLifecycleBinding> Lifecycles { get; init; } = [];

    public IReadOnlyList<HotfixHttpEndpointMethodBinding> HttpEndpoints { get; init; } =
        Array.Empty<HotfixHttpEndpointMethodBinding>();

    public HotfixBehaviorScanResult(
        IReadOnlyList<HotfixMethodBinding> methods,
        IReadOnlyList<HotfixServiceMethodBinding> services,
        IReadOnlyList<HotfixActorMethodDescriptor> actorMethods,
        IReadOnlyList<string> diagnostics)
        : this(
            methods,
            services,
            actorMethods,
            Array.Empty<ActorStartupDeclaration>(),
            Array.Empty<ActorPlacementDeclaration>(),
            Array.Empty<HotfixActorLifecycleDescriptor>(),
            Array.Empty<HotfixTimerMethodDescriptor>(),
            Array.Empty<ServiceDescriptor>(),
            diagnostics)
    {
    }

    public HotfixBehaviorScanResult(
        IReadOnlyList<HotfixMethodBinding> methods,
        IReadOnlyList<HotfixServiceMethodBinding> services,
        IReadOnlyList<string> diagnostics)
        : this(methods, services, Array.Empty<HotfixActorMethodDescriptor>(), diagnostics)
    {
    }

    public bool Succeeded => Diagnostics.Count == 0;
}
