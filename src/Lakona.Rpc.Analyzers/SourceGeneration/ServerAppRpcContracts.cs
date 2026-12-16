using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;

namespace Lakona.Rpc.Analyzers;

// Compiled into both analyzers. Server binders, App proxies and required services
// must select the same assemblies before checking IDs or generating any code.
internal static class ServerAppRpcContracts
{
    internal const string SharedRole = "Shared";
    internal static bool IsSharedProject(AnalyzerConfigOptions options) =>
        options.TryGetValue("build_property.LakonaProjectRole", out var role) &&
        string.Equals(role.Trim(), SharedRole, StringComparison.OrdinalIgnoreCase);

    internal static string? DirectProjects(AnalyzerConfigOptions options) =>
        options.TryGetValue("build_property._LakonaDirectProjectAssemblies", out var projects) ? projects : null;

    internal static IEnumerable<IAssemblySymbol> Sources(
        Compilation compilation, string? directProjects, Action<string>? reportConflict = null)
    {
        // A Roslyn-only host provides its own references. SDK builds also include
        // transitive projects and packages, so restrict them to direct project outputs.
        var direct = directProjects is null ? null :
            new HashSet<string>(directProjects.Split('|'), StringComparer.OrdinalIgnoreCase);
        var shared = compilation.SourceModule.ReferencedAssemblySymbols
            .Where(assembly => direct is null || direct.Contains(assembly.Name))
            .Where(IsShared)
            .Distinct<IAssemblySymbol>(SymbolEqualityComparer.Default)
            .OrderBy(assembly => assembly.Identity.ToString(), StringComparer.Ordinal)
            .ToArray();

        if (shared.Length > 1)
        {
            reportConflict?.Invoke("ServerApp can reference at most one project with LakonaProjectRole=Shared. Found: " +
                string.Join(", ", shared.Select(assembly => assembly.Name)) + ".");
            yield break;
        }

        yield return compilation.Assembly;
        if (shared.Length == 1) yield return shared[0];
    }

    private static bool IsShared(IAssemblySymbol assembly) =>
        assembly.GetAttributes().Any(attribute =>
            attribute.AttributeClass?.ToDisplayString() == "System.Reflection.AssemblyMetadataAttribute" &&
            attribute.ConstructorArguments.Length == 2 &&
            attribute.ConstructorArguments[0].Value is "LakonaProjectRole" &&
            attribute.ConstructorArguments[1].Value is SharedRole);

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
