using Microsoft.CodeAnalysis;
using Lakona.Rpc.Analyzers;
using static Lakona.Game.Server.Hotfix.Generators.HotfixManifestGenerator;

namespace Lakona.Game.Server.Hotfix.Generators;

internal sealed class HotfixRpcImplementation(
    SourceProductionContext context, Compilation compilation, HotfixManifestGenerator manifest, IAssemblySymbol? application)
{
    private readonly HashSet<INamedTypeSymbol> provided = new(SymbolEqualityComparer.Default);
    private readonly Dictionary<INamedTypeSymbol, INamedTypeSymbol> requirements = RequiredServices(context, application);
    private readonly INamedTypeSymbol? callInterface = compilation.GetTypeByMetadataName(
        "Lakona.Game.Server.Hotfix.IHotfixServiceCall`1");

    internal void Bind(INamedTypeSymbol service)
    {
        var attribute = service.GetAttributes().First(a =>
            a.AttributeClass?.ToDisplayString() == Abstractions + "HotfixServiceAttribute");
        if (attribute.ConstructorArguments.Length != 1 ||
            attribute.ConstructorArguments[0].Value is not INamedTypeSymbol { TypeKind: TypeKind.Interface } contract ||
            contract.IsUnboundGenericType)
        {
            Error(service, "[HotfixService] requires a closed RPC interface");
            return;
        }
        if (!requirements.ContainsKey(contract) && HotfixRpcServiceGenerator.HasRpcServiceAttribute(contract))
        {
            Error(service, $"'{contract}' is not declared by ServerApp. Check the ServerApp project reference and LakonaProjectRole=Shared in the contract project.");
            return;
        }
        if (RpcContractSymbols.UnsupportedDeclaration(contract) is { } invalid)
        {
            Error(service, $"unsupported RPC declaration '{invalid}'. Declare a public non-generic interface with methods only and no inherited members.");
            return;
        }
        if (!provided.Add(contract)) Error(service, $"duplicate implementation of '{contract}'");

        var expected = new Dictionary<int, IMethodSymbol>();
        foreach (var member in HotfixRpcServiceGenerator.GetContractMethods(contract))
        {
            if (HotfixRpcServiceGenerator.ReadContractMethod(member, out var id) is not null)
            {
                Error(service, $"invalid RPC contract method '{member}'");
                continue;
            }
            if (expected.ContainsKey(id)) Error(service, $"duplicate RPC method id {id} on '{contract}'");
            else expected.Add(id, member);
        }

        var bound = new HashSet<int>();
        foreach (var method in service.GetMembers().OfType<IMethodSymbol>())
        {
            if (method.MethodKind != MethodKind.Ordinary || method.DeclaredAccessibility != Accessibility.Public ||
                (method.Parameters.Length == 0 && ((method.Name == "Dispose" && method.ReturnsVoid) ||
                (method.Name == "DisposeAsync" && method.ReturnType.ToDisplayString() == "System.Threading.Tasks.ValueTask"))))
                continue;

            if (method.IsStatic || method.IsGenericMethod || method.ReturnsByRef || method.ReturnsByRefReadonly ||
                method.Parameters.Length != 1 || method.Parameters[0].RefKind != RefKind.None ||
                RequestType(method.Parameters[0].Type) is not { } request)
            {
                Error(method, "expected an instance method with one IHotfixServiceCall<TRequest> context");
                continue;
            }

            if (requirements.TryGetValue(contract, out var call) &&
                !SymbolEqualityComparer.Default.Equals(method.Parameters[0].Type.OriginalDefinition, call))
            {
                Error(method, $"the App proxy passes '{call.Construct(request)}' for '{contract}', but this method accepts '{method.Parameters[0].Type}'");
                continue;
            }
            var matches = expected.Where(pair => pair.Value.Name == method.Name &&
                SymbolEqualityComparer.Default.Equals(pair.Value.Parameters[0].Type, request)).ToArray();
            if (matches.Length != 1)
            {
                Error(method, $"no unique method '{method.Name}({request})' on '{contract}'");
                continue;
            }
            var match = matches[0];
            if (!bound.Add(match.Key))
                Error(method, $"duplicate binding for '{match.Value}' (id {match.Key})");
            else if (!SymbolEqualityComparer.Default.Equals(match.Value.ReturnType, method.ReturnType))
                Error(method, $"must return '{match.Value.ReturnType}' to match '{match.Value}'");
            else
                manifest.Entry(method, "Rpc", ", RpcMethodId = " + match.Key);
        }
        foreach (var missing in expected.Where(pair => !bound.Contains(pair.Key)))
            Error(service, $"missing implementation of '{missing.Value}' (id {missing.Key})");
    }

    internal void ValidateRequiredServices()
    {
        foreach (var pair in requirements)
            if (!provided.Contains(pair.Key))
                Error(pair.Key, $"'{pair.Value.ContainingAssembly.Name}' requires exactly one [HotfixService] implementation");
    }

    private static Dictionary<INamedTypeSymbol, INamedTypeSymbol> RequiredServices(
        SourceProductionContext context, IAssemblySymbol? application)
    {
        var result = new Dictionary<INamedTypeSymbol, INamedTypeSymbol>(SymbolEqualityComparer.Default);
        if (application is null) return result;
        foreach (var attribute in application.GetAttributes())
        {
            if (attribute.AttributeClass?.ToDisplayString() != Abstractions + "HotfixRequiredServiceAttribute") continue;
            if (attribute.ConstructorArguments.Length != 2 ||
                attribute.ConstructorArguments[0].Value is not INamedTypeSymbol { TypeKind: TypeKind.Interface } contract ||
                attribute.ConstructorArguments[1].Value is not INamedTypeSymbol { Arity: 1, TypeKind: not TypeKind.Error } call ||
                result.ContainsKey(contract))
            {
                context.ReportDiagnostic(Diagnostic.Create(HotfixGeneratorDiagnostics.ApplicationContract, Location.None,
                    $"Invalid or duplicate RPC requirement in '{application.Name}'. Check the shared contract references and rebuild App."));
                continue;
            }
            result.Add(contract, call.OriginalDefinition);
        }
        return result;
    }

    private ITypeSymbol? RequestType(ITypeSymbol type)
    {
        if (callInterface is null || type is not INamedTypeSymbol named) return null;
        if (SymbolEqualityComparer.Default.Equals(named.OriginalDefinition, callInterface)) return named.TypeArguments[0];
        var calls = type.AllInterfaces.Where(i => SymbolEqualityComparer.Default.Equals(i.OriginalDefinition, callInterface)).ToArray();
        return calls.Length == 1 ? calls[0].TypeArguments[0] : null;
    }

    private void Error(ISymbol symbol, string detail) => context.ReportDiagnostic(Diagnostic.Create(
        HotfixGeneratorDiagnostics.RpcImplementation, symbol.Locations.FirstOrDefault(l => l.IsInSource),
        symbol.ToDisplayString(), detail));
}
