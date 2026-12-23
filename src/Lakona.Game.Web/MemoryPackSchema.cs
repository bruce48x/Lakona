using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Microsoft.CodeAnalysis;
using static Lakona.Rpc.Analyzers.LakonaRpcSourceGenerator;

namespace Lakona.Rpc.Analyzers;

// Read the public MemoryPack contract, independent of Roslyn's member enumeration order.
internal sealed class MemoryPackSchema
{
    private readonly Dictionary<ITypeSymbol, int> _objects = new(SymbolEqualityComparer.Default);
    private readonly StringBuilder _routes = new();
    private readonly StringBuilder _models = new();

    public void Register(int service, int method, string kind, ITypeSymbol type) =>
        _routes.AppendLine($"  [\"{service}/{method}/{kind}\", {Describe(type)}],");

    public string Emit() => $"const mpRoutes = new Map([\n{_routes}])\nconst mpObjects = new Map([\n{_models}])\n";

    private string Describe(ITypeSymbol type, int depth = 0)
    {
        if (depth > 100) throw Invalid(type);
        string Child(ITypeSymbol child) => Describe(child, depth + 1);
        if (type is IArrayTypeSymbol { Rank: 1 } array)
            return array.ElementType.SpecialType == SpecialType.System_Byte
                ? "\"bytes\"" : $"[\"list\",{Child(array.ElementType)}]";
        if (type is not INamedTypeSymbol named) throw Invalid(type);
        if (named.EnumUnderlyingType is { } underlying) return Child(underlying);
        if (named.OriginalDefinition.SpecialType == SpecialType.System_Nullable_T)
            return $"[\"nullable\",{Child(named.TypeArguments[0])}]";
        if (named.SpecialType is >= SpecialType.System_Boolean and <= SpecialType.System_String &&
            named.SpecialType is not (SpecialType.System_IntPtr or SpecialType.System_UIntPtr))
            return Quote(named.Name);
        if (named.ContainingNamespace.ToDisplayString() == "System.Collections.Generic")
        {
            var args = named.TypeArguments;
            if (named.Name is "List" or "IList" or "IReadOnlyList")
                return $"[\"list\",{Child(args[0])}]";
            if (named.Name == "Dictionary")
                return $"[\"map\",{Child(args[0])},{Child(args[1])}]";
        }
        if (_objects.TryGetValue(named, out var id)) return id.ToString();
        var pack = Attribute(named, "MemoryPackable");
        if (pack == null || named.TypeKind != TypeKind.Class || named.IsAbstract ||
            named.BaseType?.SpecialType != SpecialType.System_Object ||
            Attribute(named, "MemoryPackUnion") != null) throw Invalid(type);
        var kind = pack.ConstructorArguments.FirstOrDefault();
        var mode = kind.Type?.Name == "GenerateType" ? Convert.ToInt32(kind.Value) : 0;
        if (mode is not (0 or 1)) throw Invalid(type);
        id = _objects.Count;
        _objects.Add(named, id);
        var fields = new SortedDictionary<int, string>();
        foreach (var member in named.GetMembers().Where(m => !m.IsStatic))
        {
            if (Attribute(member, "MemoryPackIgnore") != null) continue;
            if (member.DeclaredAccessibility != Accessibility.Public && Attribute(member, "MemoryPackInclude") == null) continue;
            var value = member switch
            {
                IPropertySymbol { IsIndexer: false } p => p.Type,
                IFieldSymbol f => f.Type,
                _ => null
            };
            if (value == null) continue;
            if (member.GetAttributes().Any(a => a.AttributeClass?.ContainingNamespace.ToDisplayString() == "MemoryPack"
                && a.AttributeClass.Name is not ("MemoryPackOrderAttribute" or "MemoryPackIncludeAttribute" or "MemoryPackAllowSerializeAttribute")))
                throw Invalid(member);
            if (Attribute(member, "MemoryPackOrder")?.ConstructorArguments[0].Value is not int order ||
                order < 0 || order >= 250 || fields.ContainsKey(order))
                throw new InvalidOperationException($"Web MemoryPack requires explicit unique [MemoryPackOrder] on {member}.");
            if (member.GetAttributes().Any(a => a.AttributeClass?.ToDisplayString() is
                "System.Text.Json.Serialization.JsonIgnoreAttribute" or "System.Text.Json.Serialization.JsonConverterAttribute"))
                throw Invalid(member);
            var key = member.GetAttributes().FirstOrDefault(a =>
                a.AttributeClass?.ToDisplayString() == "System.Text.Json.Serialization.JsonPropertyNameAttribute")
                ?.ConstructorArguments[0].Value as string ?? member.Name;
            fields.Add(order, $"[{Quote(key)},{Child(value)}]");
        }
        var count = fields.Count == 0 ? 0 : fields.Keys.Last() + 1;
        if (count > 249 || (mode == 0 && count != fields.Count)) throw Invalid(named);
        var items = Enumerable.Range(0, count).Select(i => fields.TryGetValue(i, out var field) ? field : "null");
        _models.AppendLine($"  [{id}, [{mode}, [{string.Join(",", items)}]]],");
        return id.ToString();
    }

    private static AttributeData? Attribute(ISymbol symbol, string name) => symbol.GetAttributes()
        .FirstOrDefault(a => a.AttributeClass?.ToDisplayString() == $"MemoryPack.{name}Attribute");

    private static InvalidOperationException Invalid(ISymbol symbol) =>
        new($"Unsupported Web MemoryPack layout for '{symbol}'. Use an ordered MemoryPackable class or the JSON profile.");
}
