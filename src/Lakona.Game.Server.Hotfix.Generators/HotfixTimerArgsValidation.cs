using Lakona.Game.Server.Hotfix.Timers;
using Microsoft.CodeAnalysis;
using static Lakona.Game.Server.Hotfix.Generators.GeneratorSymbolFacts;

namespace Lakona.Game.Server.Hotfix.Generators;

internal sealed class HotfixTimerArgsValidation() : TimerArgumentContract<ITypeSymbol>(SymbolEqualityComparer.Default)
{
    internal static void Validate(SourceProductionContext context, Compilation compilation, IMethodSymbol method, ITypeSymbol args)
    {
        var contract = new HotfixTimerArgsValidation();
        var unstable = contract.UnstableType(args, type =>
            SymbolEqualityComparer.Default.Equals(type.ContainingAssembly, compilation.Assembly), out var exceededDepth);
        if (unstable is not null)
        {
            context.ReportDiagnostic(Diagnostic.Create(HotfixGeneratorDiagnostics.TimerArgsMustBeStable,
                method.Parameters[1].Locations.FirstOrDefault(), method.ToDisplayString(), unstable.ToDisplayString()));
            return;
        }
        var reason = exceededDepth ? $"declared type nesting exceeds {MaxDepth} levels; simplify the DTO"
            : contract.RootError(args) ?? contract.ShapeError(args);
        if (reason is not null)
            context.ReportDiagnostic(Diagnostic.Create(HotfixGeneratorDiagnostics.TimerArgsShape,
                method.Parameters[1].Locations.FirstOrDefault(), method.ToDisplayString(), args.ToDisplayString(), reason));
    }

    protected override string TypeName(ITypeSymbol type) => GetRuntimeTypeFullName(type);
    protected override string? Namespace(ITypeSymbol type) => type.ContainingNamespace?.ToDisplayString();
    protected override bool IsEnum(ITypeSymbol type) => type.TypeKind == TypeKind.Enum;
    protected override bool IsConcreteClass(ITypeSymbol type) => type.TypeKind == TypeKind.Class && !type.IsAbstract;
    protected override ITypeSymbol? NullableElement(ITypeSymbol type) =>
        type is INamedTypeSymbol named && named.OriginalDefinition.SpecialType == SpecialType.System_Nullable_T ? named.TypeArguments[0] : null;
    protected override ITypeSymbol? ArrayElement(ITypeSymbol type) => (type as IArrayTypeSymbol)?.ElementType;
    protected override bool IsVector(ITypeSymbol type) => type is IArrayTypeSymbol { IsSZArray: true };
    protected override ITypeSymbol? ListElement(ITypeSymbol type) =>
        type is INamedTypeSymbol list && list.OriginalDefinition.ToDisplayString() == "System.Collections.Generic.List<T>" ? list.TypeArguments[0] : null;
    protected override string? PublicField(ITypeSymbol type)
    {
        for (var current = type as INamedTypeSymbol; current is not null; current = current.BaseType)
            if (current.GetMembers().OfType<IFieldSymbol>().FirstOrDefault(f => !f.IsStatic && f.DeclaredAccessibility == Accessibility.Public) is { } field)
                return field.Name;
        return null;
    }

    protected override IEnumerable<(string Name, ITypeSymbol Type)> Properties(ITypeSymbol type)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (var current = type as INamedTypeSymbol; current is not null; current = current.BaseType)
            foreach (var property in current.GetMembers().OfType<IPropertySymbol>().OrderBy(item => item.Name, StringComparer.Ordinal))
                if (!property.IsStatic && !property.IsIndexer && property.GetMethod is not null &&
                    (property.GetMethod.DeclaredAccessibility == Accessibility.Public || property.SetMethod?.DeclaredAccessibility == Accessibility.Public) &&
                    seen.Add(property.Name + "|" + property.Type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)))
                    yield return (property.Name, property.Type);
    }

    protected override IEnumerable<ITypeSymbol> Arguments(ITypeSymbol type)
    {
        for (var current = type as INamedTypeSymbol; current is not null; current = current.ContainingType)
            foreach (var argument in current.TypeArguments) yield return argument;
    }
}
