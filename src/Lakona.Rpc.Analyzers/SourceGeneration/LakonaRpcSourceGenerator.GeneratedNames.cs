using System;
using System.Collections.Generic;
using System.Linq;

namespace Lakona.Rpc.Analyzers;

public sealed partial class LakonaRpcSourceGenerator
{
    // Hint names are unique across the whole generator. Public types share a
    // namespace only when the output settings put them in the same namespace.
    private static void ValidateGeneratedNames(IEnumerable<RpcServiceModel> services, GeneratorOptions options)
    {
        var hints = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var types = new Dictionary<string, string>(StringComparer.Ordinal);
        var groups = new HashSet<string>(StringComparer.Ordinal);
        void Reserve(string ns, string type, string owner, bool separateFile = true)
        {
            var qualified = ns + "." + type;
            if (types.TryGetValue(qualified, out var previous))
                throw new InvalidOperationException($"Generated type '{qualified}' conflicts between {previous} and {owner}.");
            types.Add(qualified, owner);
            if (!separateFile) return;
            if (hints.TryGetValue(type, out previous))
                throw new InvalidOperationException($"Generated file '{type}.g.cs' conflicts between {previous} and {owner}.");
            hints.Add(type, owner);
        }

        var client = options.ClientNamespace;
        var server = options.ServerNamespace;
        if (options.GenerateClient)
        {
            Reserve(client, "RpcApi", "the RPC facade");
            Reserve(client, "RpcClient", "the RPC runtime wrapper", false);
        }
        if (options.GenerateGameClient) Reserve(client, "LakonaGameClient", "the Game client");
        if (options.GenerateServer) Reserve(server, "AllServicesBinder", "the automatic server binder");

        foreach (var service in services)
        {
            if (options.GenerateClient)
            {
                var clientType = Naming.GetClientTypeName(service.InterfaceName);
                Reserve(client, clientType, service.FullName);
                Reserve(client, Naming.GetClientExtensionTypeName(service.InterfaceName), service.FullName, false);
                var group = service.ApiGroupName + "RpcGroup";
                if (groups.Add(group)) Reserve(client, group, service.FullName, false);
                if (service.ApiGroupName == "RpcApi" || service.ApiName == group)
                    throw new InvalidOperationException($"Generated RPC facade property on '{service.FullName}' conflicts with its enclosing type.");
                var reserved = new HashSet<string>(service.Methods.Select(method => Naming.GetClientMethodFieldName(method.MethodId)),
                    StringComparer.Ordinal) { "ServiceId", "_client", clientType };
                foreach (var method in service.Methods)
                    if (reserved.Contains(method.Name))
                        throw new InvalidOperationException($"RPC method '{service.FullName}.{method.Name}' conflicts with a member of '{clientType}'.");
            }
            if (options.GenerateServer)
                Reserve(server, Naming.GetBinderTypeName(service.InterfaceName), service.FullName);
            if (!service.HasNotificationContract) continue;

            var callback = service.NotificationContractInterfaceName!;
            var proxy = Naming.GetNotificationProxyTypeName(callback);
            var receiver = Naming.GetServiceTypeName(callback) + "Base";
            if (options.GenerateClient)
                Reserve(client, Naming.GetNotificationBinderTypeName(callback), service.NotificationContractFullName!);
            if (options.GenerateServer) Reserve(server, proxy, service.NotificationContractFullName!);
            foreach (var method in service.NotificationMethods)
                if ((options.GenerateClient && method.Name == receiver) ||
                    (options.GenerateServer && (method.Name == proxy || method.Name is "ServiceId" or "_notifications")))
                    throw new InvalidOperationException($"Notification '{service.NotificationContractFullName}.{method.Name}' conflicts with a generated member.");
        }
    }
}
