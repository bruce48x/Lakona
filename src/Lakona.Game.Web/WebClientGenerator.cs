using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Text;

namespace Lakona.Rpc.Analyzers;

[Generator]
public sealed class WebClientGenerator : ISourceGenerator
{
    private static readonly DiagnosticDescriptor InvalidContract = new(
        "LAKONA41001", "Invalid Web contract", "{0}", "Lakona.Game.Web", DiagnosticSeverity.Error, true);

    public void Initialize(GeneratorInitializationContext context) { }

    public void Execute(GeneratorExecutionContext context)
    {
        var options = context.AnalyzerConfigOptions.GlobalOptions;
        if (!options.TryGetValue("build_property.LakonaProjectRole", out var role) ||
            !string.Equals(role.Trim(), "ServerApp", StringComparison.OrdinalIgnoreCase)) return;

        try
        {
            LakonaRpcSourceGenerator.EmitWeb(context, ServerAppRpcContracts.DirectProjects(options));
        }
        catch (InvalidOperationException error)
        {
            context.ReportDiagnostic(Diagnostic.Create(InvalidContract, Location.None, error.Message));
        }
    }
}

// This assembly compiles only the reader, naming and model partials from the RPC
// analyzer. The C# generators neither load nor depend on the Web emitter.
public sealed partial class LakonaRpcSourceGenerator
{
    internal static void EmitWeb(GeneratorExecutionContext context, string? projects)
    {
        var compilation = context.Compilation;
        var shared = ServerAppRpcContracts.Sources(compilation, projects).Skip(1).SingleOrDefault()
            ?? throw new InvalidOperationException("Web clients require a direct Shared project reference.");
        var symbols = ServerAppRpcContracts.EnumerateTypes(shared.GlobalNamespace)
            .Where(t => t.TypeKind == TypeKind.Interface)
            .ToDictionary(t => t.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat), StringComparer.Ordinal);
        var services = RpcSymbolReader.FindServices(compilation, true, projects)
            .Where(s => symbols.ContainsKey(s.FullName)).ToArray();
        var binary = context.AnalyzerConfigOptions.GlobalOptions.TryGetValue("build_property.LakonaWebMemoryPack", out var flag)
            && string.Equals(flag, "true", StringComparison.OrdinalIgnoreCase);
        var memory = binary ? new MemoryPackSchema() : null;
        var dto = new WebTypes(ServerAppRpcContracts.EnumerateTypes(shared.GlobalNamespace));
        var js = new StringBuilder(Read("Runtime.js")).AppendLine()
            .AppendLine(binary ? Read("MemoryPack.js") : "")
            .AppendLine(binary ? "const defaultSerializer = memoryPackSerializer" : "const defaultSerializer = jsonSerializer")
            .AppendLine(Read("Sessions.js")).AppendLine(Read("Client.js"))
            .AppendLine("function createApi(call) { return {");
        var api = new StringBuilder("export interface RpcApi {\n");
        var callbacks = new StringBuilder("export interface Callbacks {\n");
        var routes = new StringBuilder("const notifications = new Map([\n");
        var callbackCounts = services.SelectMany(s => s.NotificationMethods)
            .GroupBy(m => m.Name).ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);
        var serviceCounts = services.GroupBy(s => s.ApiName).ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);

        foreach (var group in services.GroupBy(s => s.ApiGroupName))
        {
            js.AppendLine($"  [{Quote(group.Key)}]: {{");
            api.AppendLine($"  readonly {Quote(group.Key)}: {{");
            foreach (var service in group)
            {
                js.AppendLine($"    [{Quote(service.ApiName)}]: {{");
                api.AppendLine($"    readonly {Quote(service.ApiName)}: {{");
                var methods = new HashSet<string>(StringComparer.Ordinal);
                foreach (var method in service.Methods)
                {
                    if (!methods.Add(method.Name))
                        throw new InvalidOperationException($"Web RPC overloads are unsupported: {service.FullName}.{method.Name}");
                    var member = Method(symbols[service.FullName], method.Name, "RpcMethodAttribute");
                    var request = dto.Describe(member.Parameters[0].Type);
                    memory?.Register(service.ServiceId, method.MethodId, "request", member.Parameters[0].Type);
                    if (!method.IsVoid)
                        memory?.Register(service.ServiceId, method.MethodId, "response", ((INamedTypeSymbol)member.ReturnType).TypeArguments[0]);
                    var response = method.IsVoid ? "void" : dto.Describe(((INamedTypeSymbol)member.ReturnType).TypeArguments[0]);
                    js.AppendLine($"      [{Quote(method.Name)}]: (request, options) => call({service.ServiceId}, {method.MethodId}, request, {(method.IsVoid ? "true" : "false")}, options),");
                    api.AppendLine($"      {Quote(method.Name)}(request: {request}, options?: CallOptions): Promise<{response}>");
                }
                var scope = serviceCounts[service.ApiName] == 1 && !callbackCounts.ContainsKey(service.ApiName)
                    ? service.ApiName : service.ApiGroupName + "." + service.ApiName;
                var receiverFields = new StringBuilder();
                var names = new HashSet<string>(StringComparer.Ordinal);
                foreach (var push in service.NotificationMethods)
                {
                    if (!names.Add(push.Name))
                        throw new InvalidOperationException($"Overloaded callback '{service.FullName}.{push.Name}'.");
                    if (!symbols.TryGetValue(service.NotificationContractInterfaceFullName!, out var receiver))
                        throw new InvalidOperationException($"Place callbacks for {service.FullName} in Shared.");
                    var member = Method(receiver, push.Name, "RpcNotificationAttribute");
                    var payload = dto.Describe(member.Parameters[0].Type);
                    memory?.Register(service.ServiceId, push.MethodId, "notification", member.Parameters[0].Type);
                    var flat = callbackCounts[push.Name] == 1;
                    routes.AppendLine($"  [\"{service.ServiceId}/{push.MethodId}\", {{ scope: {Quote(scope)}, name: {Quote(push.Name)}, flat: {(flat ? "true" : "false")} }}],");
                    var signature = $"{Quote(push.Name)}?(value: {payload}): void | Promise<void>";
                    receiverFields.AppendLine("    " + signature);
                    if (flat) callbacks.AppendLine("  " + signature);
                }
                if (receiverFields.Length > 0)
                    callbacks.AppendLine($"  {Quote(scope)}?: {{").Append(receiverFields).AppendLine("  }");
                js.AppendLine("    },");
                api.AppendLine("    }");
            }
            js.AppendLine("  },");
            api.AppendLine("  }");
        }
        js.AppendLine("} }").Append(routes).AppendLine("])").Append(dto.Constants).Append(memory?.Emit());
        var declarations = api.AppendLine("}").Append(callbacks).AppendLine("}")
            .Append(dto.Declarations).AppendLine(Read("Runtime.d.ts"))
            .AppendLine(binary ? "export const memoryPackSerializer: RpcSerializer" : "").ToString();
        var source = Read("WebAssets.cs.txt")
            .Replace("/*ENUM_CONVERTERS*/", dto.Converters.ToString())
            .Replace("/*DECLARATIONS*/", Quote(declarations))
            .Replace("/*MODULE*/", Quote(js.ToString()));
        context.AddSource("LakonaWebAssets.g.cs", SourceText.From(source, Encoding.UTF8));
    }

    private static IMethodSymbol Method(INamedTypeSymbol type, string name, string attribute) =>
        type.GetMembers(name).OfType<IMethodSymbol>().Single(m =>
            m.GetAttributes().Any(a => a.AttributeClass?.Name == attribute));

    private static string Read(string file)
    {
        using var stream = typeof(WebClientGenerator).Assembly.GetManifestResourceStream("Lakona.Game.Web." + file)
            ?? throw new InvalidOperationException($"Missing Web generator resource {file}.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd().Replace("\r\n", "\n");
    }

    internal static string Quote(string value) => SymbolDisplay.FormatLiteral(value, true);
}
