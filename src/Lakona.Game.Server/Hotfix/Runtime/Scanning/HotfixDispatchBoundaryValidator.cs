using System.Runtime.Loader;
using Lakona.Game.Server.Hotfix.Dispatch;
using Lakona.Game.Server.Hotfix.Loading;
using Lakona.Game.Server.Hotfix.Timers;

namespace Lakona.Game.Server.Hotfix.Scanning;

internal static class HotfixDispatchBoundaryValidator
{
    public static IReadOnlyList<string> Validate(
        HotfixAssemblyLoadContext hotfixContext,
        IEnumerable<HotfixMethodBinding> methods,
        IEnumerable<HotfixServiceMethodBinding> services,
        IEnumerable<HotfixTimerMethodDescriptor> timers,
        IEnumerable<HotfixLifecycleBinding> lifecycles,
        IEnumerable<Type> lifecycleActors)
    {
        var diagnostics = new List<string>();
        // Hooks are not ordinary dispatch methods. A lifecycle-only Behavior must
        // still keep state in the stable host.
        foreach (var actor in lifecycleActors)
            ValidateType(hotfixContext, actor, actor.FullName ?? actor.Name, diagnostics);
        foreach (var binding in lifecycles)
        {
            var key = binding.ContractType.FullName ?? binding.ContractType.Name;
            ValidateLifecycleType(hotfixContext, binding.ContractType, key, diagnostics);
            foreach (var method in binding.ContractType.GetInterfaces().Append(binding.ContractType).SelectMany(type => type.GetMethods()))
            {
                ValidateLifecycleType(hotfixContext, method.ReturnType, key, diagnostics);
                foreach (var parameter in method.GetParameters())
                    ValidateLifecycleType(hotfixContext, parameter.ParameterType, key, diagnostics);
            }
        }
        foreach (var binding in methods)
        {
            ValidateType(hotfixContext, binding.StateType, binding.Key.ToString(), diagnostics);
            ValidateType(hotfixContext, binding.ReturnType, binding.Key.ToString(), diagnostics);
            foreach (var parameterType in binding.ParameterTypes)
            {
                ValidateType(hotfixContext, parameterType, binding.Key.ToString(), diagnostics);
            }
        }

        foreach (var binding in services)
        {
            ValidateType(hotfixContext, binding.ContractType, binding.Key, diagnostics);
            ValidateType(hotfixContext, binding.ReturnType, binding.Key, diagnostics);
            foreach (var parameterType in binding.ParameterTypes)
            {
                ValidateType(hotfixContext, parameterType, binding.Key, diagnostics);
            }
        }

        foreach (var timer in timers)
        {
            ValidateType(hotfixContext, timer.ActorType, timer.MethodName, diagnostics);
            if (timer.ArgsType == typeof(void)) continue;
            try
            {
                LakonaTimerArgsSerializer.ValidateStableType(timer.ArgsType, hotfixContext);
                LakonaTimerArgsSerializer.ValidateArgsType(timer.ArgsType);
            }
            catch (Exception exception) when (exception is NotSupportedException or InvalidOperationException)
            {
                diagnostics.Add($"Actor timer '{timer.CallbackType.FullName}.{timer.MethodName}' has invalid args '{timer.ArgsType.FullName}': {exception.Message}");
            }
        }

        return diagnostics;
    }

    private static void ValidateLifecycleType(AssemblyLoadContext context, Type type, string key, List<string> diagnostics)
    {
        ValidateType(context, type, key, diagnostics);
        if (type.HasElementType)
            ValidateLifecycleType(context, type.GetElementType()!, key, diagnostics);
        foreach (var argument in type.GenericTypeArguments)
            ValidateLifecycleType(context, argument, key, diagnostics);
    }

    private static void ValidateType(
        AssemblyLoadContext hotfixContext,
        Type type,
        string methodKey,
        List<string> diagnostics)
    {
        if (type == typeof(void) || type.Assembly == typeof(object).Assembly)
        {
            return;
        }

        var context = AssemblyLoadContext.GetLoadContext(type.Assembly);
        if (ReferenceEquals(context, hotfixContext))
        {
            diagnostics.Add(
                $"Hotfix method '{methodKey}' uses boundary type '{type.FullName}' from the hotfix AssemblyLoadContext. The type must resolve from a shared AssemblyLoadContext.");
        }
    }
}
