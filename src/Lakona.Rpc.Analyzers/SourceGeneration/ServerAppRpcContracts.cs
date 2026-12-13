using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.CodeAnalysis;

namespace Lakona.Rpc.Analyzers;

// Compiled into both analyzers. Server binders, App proxies and required services
// must select the same assemblies before checking IDs or generating any code.
internal static class ServerAppRpcContracts
{
    internal static IEnumerable<IAssemblySymbol> Sources(Compilation compilation, Action<AttributeData>? invalid = null)
    {
        var sources = new HashSet<IAssemblySymbol>(SymbolEqualityComparer.Default) { compilation.Assembly };
        var declaration = compilation.GetTypeByMetadataName("Lakona.Game.Server.Hosting.RpcContractAssemblyAttribute");
        if (declaration is not null)
        {
            foreach (var attribute in compilation.Assembly.GetAttributes())
            {
                if (!SymbolEqualityComparer.Default.Equals(attribute.AttributeClass, declaration)) continue;
                if (attribute.ConstructorArguments.Length == 1 &&
                    attribute.ConstructorArguments[0].Value is INamedTypeSymbol { TypeKind: not TypeKind.Error } marker)
                    sources.Add(marker.ContainingAssembly);
                else
                    invalid?.Invoke(attribute);
            }
        }
        return sources.OrderBy(a => a.Identity.ToString(), StringComparer.Ordinal);
    }

    internal static IEnumerable<INamedTypeSymbol> EnumerateTypes(INamespaceOrTypeSymbol symbol)
    {
        foreach (var member in symbol.GetMembers())
        {
            if (member is INamespaceSymbol namespaceSymbol)
            {
                foreach (var type in EnumerateTypes(namespaceSymbol))
                    yield return type;
            }
            else if (member is INamedTypeSymbol namedType)
            {
                yield return namedType;
                foreach (var nested in EnumerateTypes(namedType))
                    yield return nested;
            }
        }
    }
}
