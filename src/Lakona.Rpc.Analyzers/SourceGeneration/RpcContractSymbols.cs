using System;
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

    // Do not flatten base interfaces. That would silently publish additional routes.
    internal static ISymbol? UnsupportedDeclaration(INamedTypeSymbol contract)
    {
        if (contract.TypeKind != TypeKind.Interface || contract.AllInterfaces.Any(parent => !parent.GetMembers().IsEmpty))
            return contract;
        for (var type = contract; type is not null; type = type.ContainingType)
            if (type.IsGenericType || type.DeclaredAccessibility != Accessibility.Public) return contract;

        return contract.GetMembers().FirstOrDefault(member =>
            !member.IsImplicitlyDeclared && member is not IMethodSymbol { MethodKind: MethodKind.Ordinary });
    }

    internal static bool IsOrdinaryCall(IMethodSymbol method) =>
        method.DeclaredAccessibility == Accessibility.Public &&
        !method.IsGenericMethod && !method.IsStatic && !method.ReturnsByRef && !method.ReturnsByRefReadonly &&
        method.Parameters.All(parameter => parameter.RefKind == RefKind.None && !parameter.Type.IsRefLikeType &&
            parameter.Type.TypeKind != TypeKind.Pointer && parameter.Type.TypeKind != TypeKind.FunctionPointer);

    internal static bool IsCancellationToken(ITypeSymbol type) =>
        type.ToDisplayString(SymbolDisplayFormat.CSharpErrorMessageFormat) == "System.Threading.CancellationToken";

    internal static bool IsNotification(IMethodSymbol method) =>
        IsOrdinaryCall(method) &&
        (method.Parameters.Length == 1 || (method.Parameters.Length == 2 && IsCancellationToken(method.Parameters[1].Type))) &&
        (method.ReturnsVoid || method.ReturnType.ToDisplayString() == "System.Threading.Tasks.ValueTask") &&
        GetAttribute(method, "RpcNotificationAttribute") is { } attribute && TryGetIntId(attribute, out _);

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

internal sealed class RpcDeclarationException : InvalidOperationException
{
    private readonly ISymbol _symbol;

    internal RpcDeclarationException(ISymbol symbol, string message) : base($"{symbol}: {message}") => _symbol = symbol;

    internal Location LocationIn(Compilation compilation) =>
        _symbol.Locations.FirstOrDefault(location => location.SourceTree is { } tree && compilation.ContainsSyntaxTree(tree)) ??
        Location.None;
}
