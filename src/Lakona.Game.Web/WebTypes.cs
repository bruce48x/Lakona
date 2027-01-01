using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using Microsoft.CodeAnalysis;
using static Lakona.Rpc.Analyzers.LakonaRpcSourceGenerator;

namespace Lakona.Rpc.Analyzers;

internal sealed class WebTypes
{
    private readonly Dictionary<ITypeSymbol, string> _names = new(SymbolEqualityComparer.IncludeNullability);
    private int _depth;
    private readonly HashSet<string> _ambiguous;
    private readonly HashSet<string> _used = new(StringComparer.Ordinal)
    {
        "Callbacks", "RpcApi", "ConnectionState", "GameClientOptions", "LakonaGameClient", "RpcError",
        "ClientSessionSnapshot", "ClientSessionPhase", "SessionTerminationNotice", "ClientConnectionFailure",
        "NotificationContext", "CallOptions", "CursorStore", "ClientError", "Connection", "Reader", "Frames",
        "Promise", "Array", "Record", "Object", "String", "Number", "Map", "BigInt", "JSON", "Error",
        "WebSocket", "AbortSignal", "AbortController", "Date", "Math", "Uint8Array", "DataView", "Set",
        "SessionError", "ProtocolError", "CursorJournal", "NotificationFailure", "DisconnectInfo",
        "RpcClient", "RpcClientOptions", "RpcDiagnostic", "RpcSerializer", "PayloadContext", "CustomJsonTypes",
        "WireValue", "FrameCodec", "WebSocketLike", "BrowserClient", "RpcDisconnectInfo"
    };

    internal WebTypes(IEnumerable<INamedTypeSymbol> symbols) =>
        _ambiguous = new HashSet<string>(symbols.GroupBy(s => s.Name).Where(g => g.Count() > 1)
            .Select(g => g.Key), StringComparer.Ordinal);

    internal StringBuilder Declarations { get; } = new();
    internal StringBuilder Constants { get; } = new();
    internal StringBuilder Converters { get; } = new();

    internal string Describe(ITypeSymbol type, int numberHandling = 0)
    {
        if (_depth >= 128) throw new InvalidOperationException("Web DTO nesting exceeds its expansion limit.");
        _depth++;
        try
        {
            var name = DescribeCore(type, numberHandling);
            return type.IsReferenceType && type.NullableAnnotation == NullableAnnotation.Annotated
                ? name + " | null" : name;
        }
        finally { _depth--; }
    }

    private string DescribeCore(ITypeSymbol type, int numberHandling)
    {
        if (HasConverter(type)) return Custom(type);
        switch (type.SpecialType)
        {
            case SpecialType.System_Boolean: return "boolean";
            case SpecialType.System_String:
            case SpecialType.System_Char:
            case SpecialType.System_Int64:
            case SpecialType.System_UInt64:
            case SpecialType.System_Decimal: return "string";
            case SpecialType.System_Byte:
            case SpecialType.System_SByte:
            case SpecialType.System_Int16:
            case SpecialType.System_UInt16:
            case SpecialType.System_Int32:
            case SpecialType.System_UInt32:
            case SpecialType.System_Single:
            case SpecialType.System_Double:
                // System.Text.Json.Serialization.JsonNumberHandling: reading
                // from strings = 1, writing as string = 2, named floats = 4.
                return (numberHandling & 3) == 3 ? "string" :
                    (numberHandling & 3) != 0 || ((numberHandling & 4) != 0 &&
                        type.SpecialType is SpecialType.System_Single or SpecialType.System_Double)
                    ? "number | string" : "number";
        }

        if (type is IArrayTypeSymbol { Rank: 1 } array)
            return array.ElementType.SpecialType == SpecialType.System_Byte ? "string" : $"Array<{Element(array.ElementType, numberHandling)}>";
        if (type is not INamedTypeSymbol named) throw Unsupported(type);
        if (named.OriginalDefinition.SpecialType == SpecialType.System_Nullable_T)
            return Describe(named.TypeArguments[0], numberHandling) + " | null";
        if (named.ContainingNamespace.ToDisplayString() == "System.Collections.Generic")
        {
            var args = named.TypeArguments;
            if (named.Name is "List" or "IList" or "IReadOnlyList" or "IEnumerable" or "ICollection" or "IReadOnlyCollection" or "HashSet")
                return $"Array<{Element(args[0], numberHandling)}>";
            if (named.Name is "Dictionary" or "IDictionary" or "IReadOnlyDictionary" or "SortedDictionary")
                return $"Record<{KeyType(args[0])}, {Element(args[1], numberHandling)}>";
        }
        if (named.ToDisplayString().TrimEnd('?') is "System.Guid" or "System.DateTime" or "System.DateTimeOffset" or "System.TimeSpan")
            return "string";
        var variants = named.GetAttributes().Where(a => a.AttributeClass?.ToDisplayString() ==
            "System.Text.Json.Serialization.JsonDerivedTypeAttribute").ToArray();
        if ((variants.Length == 0 && (named.TypeKind is not (TypeKind.Class or TypeKind.Struct or TypeKind.Enum) || named.IsAbstract)) ||
            named.ContainingNamespace.ToDisplayString().Split('.')[0] == "System" || named.IsUnboundGenericType)
            throw Unsupported(type);

        // Specialize closed generics so T[], nullable type arguments and nested
        // converters follow their actual wire type (notably byte[] -> base64).
        var identity = named.WithNullableAnnotation(NullableAnnotation.NotAnnotated);
        if (_names.TryGetValue(identity, out var known)) return known;
        if (_names.Count >= 2048 || named.ToDisplayString().Length > 2048)
            throw new InvalidOperationException("Web DTO graph exceeds its expansion limit.");
        var stem = Identifier(named);
        var name = stem;
        for (var suffix = 2; !_used.Add(name); suffix++) name = stem + "_" + suffix;
        _names.Add(identity, name);
        if (variants.Length > 0) EmitUnion(named, name, variants);
        else if (named.TypeKind == TypeKind.Enum) EmitEnum(named, name);
        else EmitObject(named, name);
        return name;
    }

    private string Identifier(INamedTypeSymbol type)
    {
        var stem = _ambiguous.Contains(type.Name) || type.IsGenericType
            ? type.ToDisplayString(SymbolDisplayFormat.CSharpErrorMessageFormat).TrimEnd('?')
            : type.Name;
        var name = new string(stem.Select(c => char.IsLetterOrDigit(c) || c == '_' ? c : '_').ToArray()).TrimEnd('_');
        return name.Length == 0 || !char.IsUpper(name[0]) ? "Dto_" + name : name;
    }

    private string KeyType(ITypeSymbol type)
    {
        if (type.TypeKind == TypeKind.Enum)
        {
            Describe(type);
            type = ((INamedTypeSymbol)type).EnumUnderlyingType!;
        }
        return type.SpecialType switch
        {
            SpecialType.System_String or SpecialType.System_Int64 or SpecialType.System_UInt64 => "string",
            SpecialType.System_Byte or SpecialType.System_SByte or SpecialType.System_Int16 or SpecialType.System_UInt16
                or SpecialType.System_Int32 or SpecialType.System_UInt32 => "number",
            _ when type.ToDisplayString() == "System.Guid" => "string",
            _ => throw Unsupported(type)
        };
    }

    // Type-level handling reaches immediate numeric elements. A nested
    // collection starts a separate serializer contract.
    private string Element(ITypeSymbol type, int numberHandling) =>
        Describe(type, type.SpecialType != SpecialType.None ||
            type.OriginalDefinition.SpecialType == SpecialType.System_Nullable_T ? numberHandling : 0);

    private void EmitEnum(INamedTypeSymbol type, string name)
    {
        var underlying = type.EnumUnderlyingType!;
        var wide = underlying.SpecialType is SpecialType.System_Int64 or SpecialType.System_UInt64;
        var fullName = type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
        Converters.AppendLine($"        options.Converters.Add(new EnumConverter<{fullName}, {underlying.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)}>());");
        // Aliased exports avoid shadowing the runtime's built-ins.
        Constants.AppendLine($"const enum_{name} = Object.freeze({{");
        Declarations.AppendLine($"export const {name}: {{");
        foreach (var field in type.GetMembers().OfType<IFieldSymbol>().Where(f => f.HasConstantValue))
        {
            var value = Convert.ToString(field.ConstantValue, CultureInfo.InvariantCulture)!;
            if (wide) value = Quote(value);
            Constants.AppendLine($"  [{Quote(field.Name)}]: {value},");
            Declarations.AppendLine($"  readonly {Quote(field.Name)}: {value}");
        }
        Constants.AppendLine($"}})\nexport {{ enum_{name} as {name} }}");
        Declarations.AppendLine("}");
        // The profile accepts unnamed values, including zero and members added
        // after this client was built. Keep named constants for completion.
        Declarations.AppendLine($"export type {name} = {(wide ? "string" : "number")}");
    }

    private void EmitObject(INamedTypeSymbol named, string name)
    {
        var fields = new StringBuilder($"export interface {name} {{\n");
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var overrides = new HashSet<ISymbol>(SymbolEqualityComparer.Default);
        for (var current = named; current != null && current.SpecialType == SpecialType.None; current = current.BaseType)
        {
            foreach (var member in current.GetMembers().Where(m => !m.IsStatic))
            {
                if (overrides.Contains(member)) continue;
                if (member is IPropertySymbol property)
                    for (var parent = property.OverriddenProperty; parent != null; parent = parent.OverriddenProperty)
                        overrides.Add(parent);
                var include = Attribute(member, "JsonIncludeAttribute") != null;
                var value = member switch
                {
                    IFieldSymbol f when include || f.DeclaredAccessibility == Accessibility.Public => f.Type,
                    IPropertySymbol { IsIndexer: false } p when include ||
                        p.GetMethod?.DeclaredAccessibility == Accessibility.Public ||
                        p.SetMethod?.DeclaredAccessibility == Accessibility.Public => p.Type,
                    _ => null
                };
                if (value == null) continue;
                var ignore = Attribute(member, "JsonIgnoreAttribute");
                // JsonIgnoreCondition: Never, Always, WhenWritingDefault, WhenWritingNull,
                // WhenWriting and WhenReading. One shape is used for both directions.
                var condition = ignore == null ? 0 : (int?)ignore.NamedArguments
                    .FirstOrDefault(a => a.Key == "Condition").Value.Value ?? 1;
                if (condition == 1) continue;
                if (Attribute(member, "JsonExtensionDataAttribute") != null)
                {
                    fields.AppendLine("  [key: string]: unknown");
                    continue;
                }
                var key = Attribute(member, "JsonPropertyNameAttribute")?.ConstructorArguments[0].Value as string ?? member.Name;
                if (!seen.Add(key)) throw new InvalidOperationException($"Duplicate Web member {name}.{key}.");
                try
                {
                    var optional = condition != 0 || (!include && member is IPropertySymbol prop &&
                        (prop.GetMethod?.DeclaredAccessibility != Accessibility.Public || prop.SetMethod?.DeclaredAccessibility != Accessibility.Public));
                    var handling = Attribute(member, "JsonNumberHandlingAttribute") ?? Attribute(current, "JsonNumberHandlingAttribute");
                    var flags = handling?.ConstructorArguments[0].Value as int? ?? 0;
                    var shape = HasConverter(member) ? Custom(member) : Describe(value, flags);
                    if (Attribute(member, "JsonRequiredAttribute") != null) optional = false;
                    fields.AppendLine($"  {Quote(key)}{(optional ? "?" : "")}: {shape}");
                }
                catch (InvalidOperationException ex)
                {
                    throw new InvalidOperationException($"{name}.{member.Name}: {ex.Message}");
                }
            }
        }
        Declarations.Append(fields.AppendLine("}"));
    }

    private static AttributeData? Attribute(ISymbol symbol, string name) =>
        symbol.GetAttributes().FirstOrDefault(a => a.AttributeClass?.ToDisplayString() == "System.Text.Json.Serialization." + name);

    private static bool HasConverter(ISymbol symbol)
    {
        foreach (var attribute in symbol.GetAttributes())
            for (var type = attribute.AttributeClass; type != null; type = type.BaseType)
                if (type.ToDisplayString() == "System.Text.Json.Serialization.JsonConverterAttribute") return true;
        return false;
    }

    private static string Custom(ISymbol symbol) =>
        $"WireValue<{Quote(symbol.ToDisplayString(SymbolDisplayFormat.CSharpErrorMessageFormat).TrimEnd('?'))}>";

    private void EmitUnion(INamedTypeSymbol type, string name, AttributeData[] variants)
    {
        var key = Attribute(type, "JsonPolymorphicAttribute")?.NamedArguments
            .FirstOrDefault(a => a.Key == "TypeDiscriminatorPropertyName").Value.Value as string ?? "$type";
        var tags = new HashSet<string>(StringComparer.Ordinal);
        var alternatives = new List<string>();
        foreach (var variant in variants)
        {
            var args = variant.ConstructorArguments;
            if (args.Length != 2 || args[0].Value is not INamedTypeSymbol derived ||
                args[1].Value is not (int or string) || SymbolEqualityComparer.Default.Equals(type, derived))
                throw new InvalidOperationException($"Use an explicit string or integer discriminator for each derived type of {type}.");
            var tag = args[1].Value is string s ? Quote(s) : Convert.ToString(args[1].Value, CultureInfo.InvariantCulture)!;
            if (!tags.Add(tag)) throw new InvalidOperationException($"Duplicate discriminator {tag} on {type}.");
            alternatives.Add($"({Describe(derived)} & {{ {Quote(key)}: {tag} }})");
        }
        if (!type.IsAbstract && type.TypeKind == TypeKind.Class)
        {
            var baseName = name + "_Base";
            while (!_used.Add(baseName)) baseName += "_";
            EmitObject(type, baseName);
            alternatives.Add($"({baseName} & {{ {Quote(key)}?: never }})");
        }
        Declarations.AppendLine($"export type {name} = {string.Join(" | ", alternatives)}");
    }

    private static InvalidOperationException Unsupported(ITypeSymbol type) => new($"Unsupported Web DTO type '{type}'.");
}
