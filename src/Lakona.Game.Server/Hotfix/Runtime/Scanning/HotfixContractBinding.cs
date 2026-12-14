using System.Reflection;
using Lakona.Game.Server.Hotfix.Loading;

namespace Lakona.Game.Server.Hotfix.Scanning;

// One generation owns all metadata for this assembly. Binding must not invoke
// application hooks, activate modules, or construct a service provider.
internal sealed class HotfixContractBinding
{
    internal HotfixContractBinding(Assembly assembly, HotfixApplicationContract? application,
        HotfixAssemblyLoadContext? context, IReadOnlyCollection<string>? roles,
        ComponentStateRegistration? states, IReadOnlyList<Type>? additionalContracts = null)
    {
        Application = application;
        Manifest = HotfixContractIndex.Read(assembly, application);
        Behaviors = HotfixBehaviorScanner.Bind(Manifest, application, context, additionalContracts);
        Components = new HotfixComponentCatalog(Manifest, roles, states);
    }

    internal HotfixApplicationContract? Application { get; }
    internal HotfixContractIndex Manifest { get; }
    internal HotfixBehaviorScanner.Binding Behaviors { get; }
    internal HotfixComponentCatalog Components { get; }
}
