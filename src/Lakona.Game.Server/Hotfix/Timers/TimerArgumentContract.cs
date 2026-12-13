namespace Lakona.Game.Server.Hotfix.Timers;

// Only the adapters know about Roslyn symbols or CLR types. Both must walk the
// same declared graph, including generic arguments hidden by containing types.
internal abstract class TimerArgumentContract<T>(IEqualityComparer<T> comparer) where T : class
{
    internal const int MaxDepth = 32;
    protected abstract string TypeName(T type);
    protected abstract string? Namespace(T type);
    protected abstract bool IsEnum(T type);
    protected abstract bool IsConcreteClass(T type);
    protected abstract T? NullableElement(T type);
    protected abstract T? ArrayElement(T type);
    protected abstract bool IsVector(T type);
    protected abstract T? ListElement(T type);
    protected abstract IEnumerable<T> Arguments(T type);
    protected abstract string? PublicField(T type);
    protected abstract IEnumerable<(string Name, T Type)> Properties(T type);

    internal string? RootError(T type) => NullableElement(type) is null && Arguments(type).Any()
        ? $"Timer args root type '{TypeName(type)}' must not be generic. Wrap collections in a stable named DTO with public properties."
        : null;

    internal T? UnstableType(T root, Func<T, bool> isUnstable, out bool tooDeep)
    {
        var visited = new HashSet<T>(comparer);
        var exceeded = false;
        var result = Visit(root, 0);
        tooDeep = exceeded;
        return result;

        T? Visit(T type, int depth)
        {
            if (!visited.Add(type)) return null;
            if (depth > MaxDepth)
            {
                exceeded = true;
                return null;
            }
            if (isUnstable(type)) return type;
            if (ArrayElement(type) is { } element) return Visit(element, depth + 1);
            foreach (var argument in Arguments(type))
                if (Visit(argument, depth + 1) is { } found) return found;
            if (!Framework(type))
                foreach (var property in Properties(type))
                    if (Visit(property.Type, depth + 1) is { } found) return found;
            return null;
        }
    }

    internal string? ShapeError(T root) => VisitShape(root, TypeName(root), new HashSet<T>(comparer), 0);

    private string? VisitShape(T type, string path, HashSet<T> active, int depth)
    {
        type = NullableElement(type) ?? type;
        if (active.Contains(type) || IsEnum(type) || TypeName(type) is
            "System.String" or "System.Char" or "System.Boolean" or "System.SByte" or "System.Byte" or
            "System.Int16" or "System.UInt16" or "System.Int32" or "System.UInt32" or "System.Int64" or
            "System.UInt64" or "System.Single" or "System.Double" or "System.Decimal" or "System.DateTime" or
            "System.Guid" or "System.DateTimeOffset" or "System.TimeSpan") return null;
        if (depth > MaxDepth) return $"{path}: declared type nesting exceeds {MaxDepth} levels; simplify the DTO";
        if (ArrayElement(type) is { } element)
            return IsVector(type) ? VisitShape(element, path + "[]", active, depth + 1)
                : path + ": use a single-dimensional zero-based array";
        if (ListElement(type) is { } item) return VisitShape(item, path + "[]", active, depth + 1);
        if (!IsConcreteClass(type) || Framework(type))
            return $"{path}: '{TypeName(type)}' is unsupported; use supported scalars or a concrete stable DTO with public properties";
        if (PublicField(type) is { } field) return $"{path}.{field}: public fields are unsupported; use a public property";
        active.Add(type);
        foreach (var property in Properties(type))
        {
            var error = VisitShape(property.Type, path + "." + property.Name, active, depth + 1);
            if (error is not null) return error;
        }
        active.Remove(type);
        return null;
    }

    private bool Framework(T type) => Namespace(type) is { } ns &&
        (ns == "System" || ns.StartsWith("System.", StringComparison.Ordinal) || ns.StartsWith("Microsoft.", StringComparison.Ordinal));
}
