using System;
using System.Collections.Generic;
using System.Linq;

namespace Lakona.Rpc.Analyzers;

public sealed partial class LakonaRpcSourceGenerator
{
    private static class ServerSourceEmitter
    {
        public static string GenerateBinder(RpcServiceModel service, string generatedNamespace)
        {
            var writer = new SourceWriter();
            writer.Header();
            writer.Line("using System;");
            writer.Line("using System.Threading.Tasks;");
            writer.Line($"using {CoreRuntimeUsing};");
            writer.Line($"using {ServerRuntimeUsing};");
            writer.Line();
            writer.OpenBlock($"namespace {generatedNamespace}");
            writer.OpenBlock($"public static class {Naming.GetBinderTypeName(service.InterfaceName)}");
            writer.Line($"private const int ServiceId = {service.ServiceId};");
            writer.Line();
            writer.OpenBlock($"public static void Bind(RpcServiceRegistry registry, {service.FullName} impl)");
            writer.Line("if (registry is null) throw new ArgumentNullException(nameof(registry));");
            writer.Line("if (impl is null) throw new ArgumentNullException(nameof(impl));");
            var serviceDisplayName = StripGlobalPrefix(service.FullName);
            writer.Line($"BindCore(registry.RegisterSingleton<{service.FullName}>(ServiceId, impl, serviceName: \"{serviceDisplayName}\"));");
            writer.CloseBlock();
            writer.Line();
            writer.OpenBlock($"public static void BindFactory(RpcServiceRegistry registry, Func<RpcConnectionInfo, {service.FullName}> implFactory)");
            writer.Line("if (registry is null) throw new ArgumentNullException(nameof(registry));");
            writer.Line("if (implFactory is null) throw new ArgumentNullException(nameof(implFactory));");
            writer.Line($"BindCore(registry.RegisterPerConnection<{service.FullName}>(ServiceId, (connection, _) => implFactory(connection), serviceName: \"{serviceDisplayName}\"));");
            writer.CloseBlock();
            if (service.HasNotificationContract)
            {
                writer.Line();
                writer.OpenBlock($"public static void Bind(RpcServiceRegistry registry, Func<{service.NotificationContractFullName}, {service.FullName}> implFactory)");
                writer.Line("if (registry is null) throw new ArgumentNullException(nameof(registry));");
                writer.Line("if (implFactory is null) throw new ArgumentNullException(nameof(implFactory));");
                writer.Line("BindFactory(registry, (_, callback) => implFactory(callback));");
                writer.CloseBlock();
                writer.Line();
                writer.OpenBlock($"public static void BindFactory(RpcServiceRegistry registry, Func<RpcConnectionInfo, {service.NotificationContractFullName}, {service.FullName}> implFactory)");
                writer.Line("if (registry is null) throw new ArgumentNullException(nameof(registry));");
                writer.Line("if (implFactory is null) throw new ArgumentNullException(nameof(implFactory));");
                writer.Line($"BindCore(registry.RegisterPerConnection<{service.FullName}>(ServiceId, (connection, notifications) => implFactory(connection, new {Naming.GetNotificationProxyTypeName(service.NotificationContractInterfaceName!)}(notifications)) ?? throw new InvalidOperationException(\"Service implementation factory returned null.\"), serviceName: \"{serviceDisplayName}\"));");
                writer.CloseBlock();
            }
            writer.Line();
            writer.OpenBlock($"private static void BindCore(RpcServiceRegistration<{service.FullName}> service)");
            foreach (var notification in service.NotificationMethods)
                writer.Line($"service.RegisterNotificationName({notification.MethodId}, \"{StripGlobalPrefix(service.NotificationContractFullName!)}.{notification.Name}\");");
            foreach (var method in service.Methods)
            {
                if (method.IsVoid)
                {
                    writer.Line($"service.Register<{method.PayloadType}>({method.MethodId}, static (impl, arg, _) => impl.{Naming.EscapeIdentifier(method.Name)}(arg), methodName: \"{method.Name}\");");
                }
                else
                {
                    writer.Line($"service.Register<{method.PayloadType}, {method.ReturnTypeName}>({method.MethodId}, static (impl, arg, _) => impl.{Naming.EscapeIdentifier(method.Name)}(arg), methodName: \"{method.Name}\");");
                }
            }
            writer.CloseBlock();
            writer.CloseBlock();
            writer.CloseBlock();
            return writer.ToString();
        }

        private static string StripGlobalPrefix(string name)
        {
            return name.StartsWith("global::", StringComparison.Ordinal)
                ? name.Substring("global::".Length)
                : name;
        }

        public static string GenerateNotificationProxy(RpcServiceModel service, string generatedNamespace)
        {
            var writer = new SourceWriter();
            writer.Header();
            writer.Line("using System;");
            writer.Line("using System.Threading;");
            writer.Line("using System.Threading.Tasks;");
            writer.Line("using Lakona.Rpc.Core;");
            writer.Line($"using {ServerRuntimeUsing};");
            writer.Line();
            writer.OpenBlock($"namespace {generatedNamespace}");
            writer.OpenBlock($"public sealed class {Naming.GetNotificationProxyTypeName(service.NotificationContractInterfaceName!)} : {service.NotificationContractFullName}, IRpcNotificationDispatchTarget");
            writer.Line($"private const int ServiceId = {service.ServiceId};");
            writer.Line("private readonly RpcNotificationChannel _notifications;");
            writer.Line();
            writer.Line($"public {Naming.GetNotificationProxyTypeName(service.NotificationContractInterfaceName!)}(RpcNotificationChannel notifications) {{ _notifications = notifications; }}");
            writer.Line();
            foreach (var method in service.NotificationMethods)
            {
                var serviceId = $"global::{generatedNamespace}.{Naming.GetNotificationProxyTypeName(service.NotificationContractInterfaceName!)}.ServiceId";
                var cancellationArgument = method.AcceptsCancellationToken
                    ? $", cancellationToken: {method.Parameters[1].Name}"
                    : string.Empty;
                if (method.ReturnsValueTask)
                    writer.OpenBlock($"public ValueTask {Naming.EscapeIdentifier(method.Name)}({Naming.GetParameterSignature(method.Parameters)})");
                else
                    writer.OpenBlock($"public void {Naming.EscapeIdentifier(method.Name)}({Naming.GetParameterSignature(method.Parameters)})");

                if (method.Parameters[0].RequiresValue)
                    writer.Line($"if ({method.PayloadValue} is null) throw new global::System.ArgumentNullException(nameof({method.PayloadValue}));");
                if (method.ReturnsValueTask)
                    writer.Line($"return this._notifications.SendAsync<{method.PayloadType}>({serviceId}, {method.MethodId}, {method.PayloadValue}{cancellationArgument});");
                else
                    writer.Line($"this._notifications.SendAsync<{method.PayloadType}>({serviceId}, {method.MethodId}, {method.PayloadValue}{cancellationArgument}).AsTask().GetAwaiter().GetResult();");
                writer.CloseBlock();
                writer.Line();
            }

            writer.OpenBlock("ValueTask IRpcNotificationDispatchTarget.DispatchNotificationAsync<TPayload>(int serviceId, int methodId, TPayload payload, RpcPushMetadata? metadata, CancellationToken cancellationToken)");
            writer.Line("if (serviceId != ServiceId) throw new InvalidOperationException(\"Notification service id does not match this callback contract.\");");
            writer.OpenBlock("switch (methodId)");
            foreach (var method in service.NotificationMethods.OrderBy(static method => method.MethodId))
            {
                writer.Line($"case {method.MethodId}:");
                writer.Indent();
                if (method.Parameters[0].RequiresValue)
                    writer.Line("if (payload is null) throw new global::System.ArgumentNullException(nameof(payload));");
                writer.Line($"return _notifications.SendAsync<{method.PayloadType}>(serviceId, methodId, ({method.PayloadType})(object)payload!, metadata, cancellationToken);");
                writer.Unindent();
            }

            writer.Line("default:");
            writer.Indent();
            writer.Line("throw new InvalidOperationException(\"Unknown notification method id: \" + methodId);");
            writer.Unindent();
            writer.CloseBlock();
            writer.CloseBlock();
            writer.Line();

            writer.OpenBlock("ValueTask IRpcNotificationDispatchTarget.DispatchEncodedNotificationAsync(int serviceId, int methodId, ReadOnlyMemory<byte> payload, RpcPushMetadata? metadata, CancellationToken cancellationToken)");
            writer.Line("if (serviceId != ServiceId) throw new InvalidOperationException(\"Notification service id does not match this callback contract.\");");
            writer.OpenBlock("switch (methodId)");
            foreach (var method in service.NotificationMethods.OrderBy(static method => method.MethodId))
            {
                writer.Line($"case {method.MethodId}:");
                writer.Indent();
                writer.Line($"return _notifications.SendRawAsync<{method.PayloadType}>(serviceId, methodId, payload, metadata, cancellationToken);");
                writer.Unindent();
            }
            writer.Line("default:");
            writer.Indent();
            writer.Line("throw new InvalidOperationException(\"Unknown notification method id: \" + methodId);");
            writer.Unindent();
            writer.CloseBlock();
            writer.CloseBlock();
            writer.CloseBlock();
            writer.CloseBlock();
            return writer.ToString();
        }

        public static string GenerateAllServicesBinder(List<RpcServiceModel> services, GeneratorOptions options)
        {
            var writer = new SourceWriter();
            writer.Header();
            writer.Line($"using {ServerRuntimeUsing};");
            writer.Line();
            writer.Line($"[assembly: RpcGeneratedServicesBinder(typeof({options.ServerNamespace}.AllServicesBinder))]");
            writer.Line();
            writer.OpenBlock($"namespace {options.ServerNamespace}");
            writer.OpenBlock("public static class AllServicesBinder");
            writer.OpenBlock("public static void BindAll(RpcServiceRegistry registry)");
            var proxies = options.GenerateClient
                ? string.Concat(services.Select(service => $", typeof(global::{options.ClientNamespace}.{Naming.GetClientTypeName(service.InterfaceName)})"))
                : string.Empty;
            writer.Line($"var factories = new RpcServiceFactories(typeof(AllServicesBinder).Assembly{proxies});");
            writer.OpenBlock("registry.RegisterBatch(staged =>");
            foreach (var service in services)
            {
                var binder = Naming.GetBinderTypeName(service.InterfaceName);
                if (service.HasNotificationContract)
                    writer.Line($"{binder}.Bind(staged, factories.Create<{service.FullName}, {service.NotificationContractFullName}>());");
                else
                    writer.Line($"{binder}.BindFactory(staged, factories.Create<{service.FullName}>());");
            }
            writer.CloseBlock(");");
            writer.CloseBlock();
            writer.CloseBlock();
            writer.CloseBlock();
            return writer.ToString();
        }
    }
}
