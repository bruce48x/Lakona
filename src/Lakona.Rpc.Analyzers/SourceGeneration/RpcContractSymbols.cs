using System.Linq;
using Microsoft.CodeAnalysis;

namespace Lakona.Rpc.Analyzers;

// Shared by the ID analyzer, RPC generator, Web generator and Hotfix generator.
internal static class RpcContractSymbols
{
    private const string CoreAssembly = "Lakona.Rpc.Core";

    internal static readonly SymbolDisplayFormat TypeFormat = SymbolDisplayFormat.FullyQualifiedFormat.WithMiscellaneousOptions(
        SymbolDisplayFormat.FullyQualifiedFormat.MiscellaneousOptions | SymbolDisplayMiscellaneousOptions.IncludeNullableReferenceTypeModifier);

    internal static bool RequiresValue(IParameterSymbol parameter) =>
        parameter.Type.IsReferenceType && parameter.NullableAnnotation == NullableAnnotation.NotAnnotated;

    internal static bool ReferencesCore(IAssemblySymbol assembly) =>
        assembly.Modules.Any(module => module.ReferencedAssemblySymbols.Any(reference => reference.Name == CoreAssembly));

    internal static AttributeData? GetAttribute(ISymbol symbol, string attributeName) =>
        symbol.GetAttributes().FirstOrDefault(attribute => Is(attribute, "Lakona.Rpc.Core." + attributeName));

    internal static bool Is(AttributeData attribute, string metadataName) =>
        attribute.AttributeClass is { } type &&
        type.ContainingAssembly.Name == CoreAssembly &&
        SymbolEqualityComparer.Default.Equals(type, type.ContainingAssembly.GetTypeByMetadataName(metadataName));

    internal static bool TryGetIntId(AttributeData attribute, out int id)
    {
        if (attribute.ConstructorArguments.Length == 1 && attribute.ConstructorArguments[0].Value is int value)
        {
            id = value;
            return true;
        }

        id = default;
        return false;
    }
}
