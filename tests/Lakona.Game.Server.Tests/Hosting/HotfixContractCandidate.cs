using System;
using System.Threading.Tasks;
using Lakona.Game.Server.Hotfix;
using Lakona.Game.Server.Hotfix.Abstractions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Lakona.Rpc.Core;
#if Unowned
using ServiceContract = IUnowned;
#else
using ServiceContract = Lakona.Game.Server.Tests.LakonaGameServerTests.GeneratedRequiredServiceForTest;
#endif

#if WrongTag
[assembly: System.Reflection.AssemblyMetadata("LakonaBuildTag", "Other")]
#elif !MissingTag
[assembly: System.Reflection.AssemblyMetadata("LakonaBuildTag", "TestBuild1")]
#endif

#if Empty || WrongCall
[assembly: HotfixApplication(typeof(Lakona.Game.Server.Tests.LakonaGameServerTests))]
#elif !MissingMarker
[assembly: HotfixApplication(typeof(Lakona.Game.Testing.Fixtures.App.Generated.HotfixApplicationMarker))]
#endif

#if PrivateLifecycle
[assembly: HotfixManifest(1, 3, typeof(Startup), typeof(Resource), typeof(LocalLifecycle))]
[assembly: HotfixLifecycleContracts(typeof(LocalLifecycle), typeof(ILocalLifecycle))]
#elif WrongCall || Unowned
[assembly: HotfixManifest(1, 3, typeof(Startup), typeof(Resource), typeof(Service))]
[assembly: HotfixEntry(typeof(Service), HotfixEntryKind.Rpc, "Run", typeof(IHotfixServiceCall<int>), RpcMethodId = 1)]
#elif Empty || MissingMarker || MissingTag || WrongTag
[assembly: HotfixManifest(1, 2, typeof(Startup), typeof(Resource))]
#elif BadHook
[assembly: HotfixManifest(1, 3, typeof(Startup), typeof(Resource), typeof(BadHook))]
[assembly: HotfixEntry(typeof(BadHook), HotfixEntryKind.ComponentStart, "Start")]
#elif Cycle
[assembly: HotfixManifest(1, 2, typeof(Startup), typeof(Resource), typeof(Cyclic))]
#else
#error Unknown Hotfix contract case
#endif

[assembly: HotfixEntry(typeof(Startup), HotfixEntryKind.ConfigureServices, "Setup", typeof(IServiceCollection))]
[assembly: HotfixEntry(typeof(Resource), HotfixEntryKind.ComponentConfigureServices, "Setup", typeof(IServiceCollection), typeof(IConfiguration))]

[HotfixComponent]
public sealed class Resource
{
    [ComponentConfigureServices]
    public static void Setup(IServiceCollection services, IConfiguration configuration) =>
        throw new Exception("unexpected component registration");
}

[HotfixComponent]
public sealed class BadHook { [ComponentStart] public void Start() { } }

[HotfixComponent]
public sealed class Cyclic
{
    public Cyclic(Cyclic dependency) { }
}

[HotfixStartup]
public static class Startup
{
    [HotfixConfigureServices]
    public static void Setup(IServiceCollection services) => throw new Exception("unexpected Startup");
}

[RpcService(11)]
public interface IUnowned { [RpcMethod(1)] ValueTask Run(int request); }

[HotfixService(typeof(ServiceContract))]
public sealed class Service
{
    public ValueTask Run(IHotfixServiceCall<int> call) => default;
}

public interface ILocalLifecycle { ValueTask Run(HotfixLifecycleCall<int> call); }

[HotfixLifecycle]
public sealed class LocalLifecycle : ILocalLifecycle
{
    public ValueTask Run(HotfixLifecycleCall<int> call) => default;
}
