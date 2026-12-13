using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using static Lakona.Game.Server.Hotfix.Generators.GeneratorSymbolFacts;
using static Lakona.Game.Server.Hotfix.Generators.HotfixActorGenerator;

namespace Lakona.Game.Server.Hotfix.Generators;

// One per compilation. Each generator records the declarations it actually accepted.
internal sealed class HotfixManifestGenerator
{
    internal const string Abstractions = "Lakona.Game.Server.Hotfix.Abstractions.";
    private const string Prefix = "global::" + Abstractions;
    private readonly SortedSet<string> modules = new(StringComparer.Ordinal);
    private readonly List<string> entries = new();

    internal static string TypeOf(ITypeSymbol type) =>
        "typeof(" + type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat) + ")";

    internal void AddModule(string expression) => modules.Add(expression);

    internal void Entry(IMethodSymbol method, string kind, string metadata = "") =>
        Entry(method.ContainingType, kind, method.MetadataName, method.Parameters.Select(p => p.Type), metadata);

    internal void Actor(HotfixActorApiInfo contract, HotfixActorMethodInfo method)
    {
        var ns = contract.Actor.ContainingNamespace;
        var metadata = "global::" + (ns.IsGlobalNamespace ? "" : ns.ToDisplayString() + ".") +
            contract.Actor.Name + "ApiMetadata.";
        Entry(contract.Behavior, "Actor", method.Name, new[] { contract.Actor, method.RequestType },
            ", ActorKey = " + metadata + CreateActorApiMethodKeyConstantName(method) +
            ", ActorId = " + metadata + CreateActorApiMethodIdConstantName(method) +
            ", WireName = " + SymbolDisplay.FormatLiteral(method.WireName, true));
    }

    private void Entry(INamedTypeSymbol type, string kind, string name, IEnumerable<ITypeSymbol> parameters, string metadata)
    {
        var module = TypeOf(type);
        AddModule(module);
        entries.Add("[assembly: " + Prefix + "HotfixEntryAttribute(" + module + ", " + Prefix +
            "HotfixEntryKind." + kind + ", " + SymbolDisplay.FormatLiteral(name, true) +
            string.Concat(parameters.Select(p => ", " + TypeOf(p))) + metadata + ")]");
    }

    private static INamedTypeSymbol? ResolveApplication(SourceProductionContext context, Compilation compilation)
    {
        // Only an App declares its own marker. Another Hotfix may reference that marker,
        // but cannot contribute requirements or become an application itself.
        var applications = new List<INamedTypeSymbol>();
        foreach (var assembly in compilation.SourceModule.ReferencedAssemblySymbols)
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            foreach (var attribute in assembly.GetAttributes())
            {
                if (attribute.AttributeClass?.ToDisplayString() == Abstractions + "HotfixApplicationAttribute" &&
                    attribute.ConstructorArguments.Length == 1 &&
                    attribute.ConstructorArguments[0].Value is INamedTypeSymbol marker &&
                    SymbolEqualityComparer.Default.Equals(marker.ContainingAssembly, assembly))
                    applications.Add(marker);
            }
        }
        if (applications.Count == 1) return applications[0];

        var names = applications.Select(a => a.ContainingAssembly.Name).OrderBy(n => n, StringComparer.Ordinal);
        context.ReportDiagnostic(Diagnostic.Create(HotfixGeneratorDiagnostics.ApplicationContract, Location.None,
            $"Hotfix must reference exactly one generated ServerApp. Found {applications.Count} ({string.Join(", ", names)}). Check LakonaProjectRole and rebuild App."));
        return null;
    }

    internal void Emit(SourceProductionContext context, Compilation compilation)
    {
        var application = ResolveApplication(context, compilation);
        var rpc = new HotfixRpcImplementation(context, compilation, this, application?.ContainingAssembly);
        foreach (var type in EnumerateTypes(compilation.Assembly.GlobalNamespace))
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            var behavior = HasAttribute(type, Abstractions + "HotfixBehaviorOfAttribute");
            var startup = HasAttribute(type, Abstractions + "HotfixStartupAttribute");
            var service = HasAttribute(type, Abstractions + "HotfixServiceAttribute");
            var component = HasAttribute(type, Abstractions + "HotfixComponentAttribute");
            var registration = !type.IsAbstract && type.AllInterfaces.Any(i =>
                i.ToDisplayString() == "Lakona.Game.Server.Hotfix.IHotfixGeneratedServiceRegistration");
            if (behavior || startup || service || component || registration ||
                HasAttribute(type, Abstractions + "HotfixLifecycleAttribute"))
            {
                if (!compilation.IsSymbolAccessibleWithin(type, compilation.Assembly) || type.IsFileLocal || type.IsGenericType)
                {
                    Invalid(type, "the manifest requires a non-generic type accessible from this assembly");
                    continue;
                }
                AddModule(TypeOf(type));
            }
            if (service) rpc.Bind(type);
            if (HasAttribute(type, Abstractions + "HotfixLifecycleAttribute"))
            {
                var contracts = HotfixLifecycleAnalyzer.Contracts(type).Select(TypeOf).OrderBy(c => c, StringComparer.Ordinal);
                entries.Add("[assembly: " + Prefix + "HotfixLifecycleContractsAttribute(" + TypeOf(type) +
                    string.Concat(contracts.Select(c => ", " + c)) + ")]");
            }


            foreach (var method in type.GetMembers().OfType<IMethodSymbol>())
            {
                if (method.GetAttributes().Length == 0) continue;
                var start = HasAttribute(method, Abstractions + "ActorStartAttribute");
                var stop = HasAttribute(method, Abstractions + "ActorStopAttribute");
                if (start || stop)
                {
                    var actor = type.GetAttributes().FirstOrDefault(a =>
                        a.AttributeClass?.ToDisplayString() == Abstractions + "HotfixBehaviorOfAttribute");
                    if (start == stop || actor?.ConstructorArguments.Length != 1 ||
                        method.MethodKind != MethodKind.Ordinary || method.IsStatic || method.IsGenericMethod ||
                        method.DeclaredAccessibility != Accessibility.Public ||
                        method.ReturnsByRef || method.ReturnsByRefReadonly ||
                        method.ReturnType.ToDisplayString() != "System.Threading.Tasks.ValueTask" ||
                        method.Parameters.Length != 2 || method.Parameters.Any(p => p.RefKind != RefKind.None) ||
                        !SymbolEqualityComparer.Default.Equals(method.Parameters[0].Type, actor.ConstructorArguments[0].Value as ITypeSymbol) ||
                        method.Parameters[1].Type is not INamedTypeSymbol call ||
                        (start ? call.OriginalDefinition.ToDisplayString() is not
                            (Abstractions + "ActorStartCall" or Abstractions + "ActorStartCall<TArgs>")
                            : call.ToDisplayString() != Abstractions + "ActorStopCall"))
                        Invalid(method, "expected a public instance ValueTask hook with (actor, ActorStartCall or ActorStopCall)");
                    else
                        Entry(method, start ? "ActorStart" : "ActorStop");
                }
                foreach (var attribute in method.GetAttributes())
                {
                    var kind = attribute.AttributeClass?.ToDisplayString() switch
                    {
                        Abstractions + "HotfixConfigureActorsAttribute" => "ConfigureActors",
                        Abstractions + "HotfixConfigureServicesAttribute" => "ConfigureServices",
                        Abstractions + "ComponentStartAttribute" => "ComponentStart",
                        Abstractions + "ComponentStopAttribute" => "ComponentStop",
                        Abstractions + "ComponentConfigureServicesAttribute" => "ComponentConfigureServices",
                        _ => null
                    };
                    if (kind is null) continue;
                    var hasOwner = kind.StartsWith("Component", StringComparison.Ordinal) ? component : startup;
                    if (!hasOwner || method.IsGenericMethod || method.Parameters.Any(p => p.RefKind != RefKind.None))
                        Invalid(method, "invalid " + kind + " hook or missing declaring module");
                    else
                        Entry(method, kind);
                }
            }
        }
        rpc.ValidateRequiredServices();
        var source = new StringBuilder("// <auto-generated />\n");
        if (application is not null)
            source.Append("[assembly: ").Append(Prefix).Append("HotfixApplicationAttribute(")
                .Append(TypeOf(application)).AppendLine(")]");
        source.Append("[assembly: ").Append(Prefix).Append("HotfixManifestAttribute(1, ").Append(entries.Count);
        foreach (var module in modules) source.Append(",\n    ").Append(module);
        source.AppendLine(")]");
        foreach (var entry in entries.OrderBy(e => e, StringComparer.Ordinal)) source.AppendLine(entry);
        context.AddSource("HotfixManifest.g.cs", source.ToString());

        void Invalid(ISymbol symbol, string detail) => context.ReportDiagnostic(Diagnostic.Create(
            HotfixGeneratorDiagnostics.InvalidManifestEntry, symbol.Locations.FirstOrDefault(), symbol.ToDisplayString(), detail));
    }
}
