using Lakona.Game.Server.Actors;
using Lakona.Game.Server.Hotfix;
using Lakona.Game.Server.Hotfix.Abstractions;
using Lakona.Game.Server.Hotfix.Tests;
using Lakona.Game.Server.Hotfix.Timers;
using Lakona.Game.Server.Http;
using Microsoft.Extensions.DependencyInjection;
using static Lakona.Game.Server.Hotfix.Tests.HotfixBehaviorScannerTests;
using static Lakona.Game.Server.Hotfix.Tests.HotfixLifecycleContractTests;

// These fixtures share a test assembly. Each scan selects the declarations for one scenario.
// Some entries deliberately describe invalid contracts to test host-side rejection.
[assembly: HotfixManifest(1, 42,
    typeof(GeneratedHotfixServiceRegistrationForTest),
    typeof(StartupScanFixture.HotfixStartup),
    typeof(AttributedStartupFixture.GameStartup),
    typeof(DuplicateStartupActorFixture.FirstStartup),
    typeof(DuplicateStartupActorFixture.SecondStartup),
    typeof(NonStaticStartupFixture.HotfixStartup),
    typeof(NonPublicStartupFixture.HotfixStartup),
    typeof(InvalidStartupSignatureFixture.HotfixStartup),
    typeof(InvalidStartupServicesSignatureFixture.HotfixStartup),
    typeof(LifecycleFixture.RoomBehavior),
    typeof(HotfixDispatchTests.ActorLifecycleDispatchFixture.RoomBehavior),
    typeof(ActorTimerDispatchBehavior),
    typeof(TimerCallbackBehavior),
    typeof(EscapedTimerCallbackBehavior),
    typeof(TestHttpServiceImplementation),
    typeof(TestHttpServiceWithWrongReturnType),
    typeof(TestHttpServiceWithoutHandler),
    typeof(TestLifecycleImplementation),
    typeof(TestLifecycleWithServiceCallImplementation),
    typeof(TestServiceWithLifecycleCallImplementation),
    typeof(DuplicateHotfixServiceA),
    typeof(DuplicateHotfixServiceB),
    typeof(GeneratedServiceCallService),
    typeof(ConstructorDependencyService),
    typeof(MultipleConstructorService),
    typeof(MarkedConstructorService),
    typeof(InstanceRawDtoService),
    typeof(GenericHotfixService<>),
    typeof(ChatServiceV1),
    typeof(ChatServiceV2),
    typeof(WrappedLoginService),
    typeof(ConstructorInjectedDispatchService),
    typeof(DisposableDispatchService),
    typeof(ThrowingDisposableDispatchService),
    typeof(AsyncDisposableDispatchService),
    typeof(ActivationOrderAlphaService),
    typeof(ActivationOrderZuluService),
    typeof(TimerDispatchService),
    typeof(ExplicitTimerLifecycle),
    typeof(TimerLifecycleService),
    typeof(Hooks),
    typeof(OtherHooks),
    typeof(NoContract))]

[assembly: HotfixEntry(typeof(StartupScanFixture.HotfixStartup), HotfixEntryKind.ConfigureActors, "ConfigureActors", typeof(ActorHostBuilder))]
[assembly: HotfixEntry(typeof(StartupScanFixture.HotfixStartup), HotfixEntryKind.ConfigureServices, "ConfigureServices", typeof(IServiceCollection))]
[assembly: HotfixEntry(typeof(AttributedStartupFixture.GameStartup), HotfixEntryKind.ConfigureActors, "Actors", typeof(ActorHostBuilder))]
[assembly: HotfixEntry(typeof(AttributedStartupFixture.GameStartup), HotfixEntryKind.ConfigureServices, "Services", typeof(IServiceCollection))]
[assembly: HotfixEntry(typeof(DuplicateStartupActorFixture.FirstStartup), HotfixEntryKind.ConfigureActors, "ConfigureActors", typeof(ActorHostBuilder))]
[assembly: HotfixEntry(typeof(DuplicateStartupActorFixture.SecondStartup), HotfixEntryKind.ConfigureActors, "ConfigureActors", typeof(ActorHostBuilder))]
[assembly: HotfixEntry(typeof(NonStaticStartupFixture.HotfixStartup), HotfixEntryKind.ConfigureActors, "ConfigureActors", typeof(ActorHostBuilder))]
[assembly: HotfixEntry(typeof(NonPublicStartupFixture.HotfixStartup), HotfixEntryKind.ConfigureActors, "ConfigureActors", typeof(ActorHostBuilder))]
[assembly: HotfixEntry(typeof(InvalidStartupSignatureFixture.HotfixStartup), HotfixEntryKind.ConfigureActors, "ConfigureActors")]
[assembly: HotfixEntry(typeof(InvalidStartupServicesSignatureFixture.HotfixStartup), HotfixEntryKind.ConfigureServices, "ConfigureServices")]
[assembly: HotfixEntry(typeof(LifecycleFixture.RoomBehavior), HotfixEntryKind.ActorStart, "StartAsync", typeof(LifecycleFixture.RoomActor), typeof(ActorStartCall))]
[assembly: HotfixEntry(typeof(LifecycleFixture.RoomBehavior), HotfixEntryKind.ActorStop, "StopAsync", typeof(LifecycleFixture.RoomActor), typeof(ActorStopCall))]
[assembly: HotfixEntry(typeof(HotfixDispatchTests.ActorLifecycleDispatchFixture.RoomBehavior), HotfixEntryKind.ActorStart, "StartAsync", typeof(HotfixDispatchTests.ActorLifecycleDispatchFixture.RoomActor), typeof(ActorStartCall))]
[assembly: HotfixEntry(typeof(HotfixDispatchTests.ActorLifecycleDispatchFixture.RoomBehavior), HotfixEntryKind.ActorStop, "StopAsync", typeof(HotfixDispatchTests.ActorLifecycleDispatchFixture.RoomActor), typeof(ActorStopCall))]
[assembly: HotfixEntry(typeof(ActorTimerDispatchBehavior), HotfixEntryKind.Actor, "StartAsync", typeof(ActorTimerDispatchTestActor), typeof(int),
    WireName = "StartAsync", ActorKey = "actor:ActorTimerDispatchTestActor|method:StartAsync|request:int|result:void", ActorId = 15341086043296959313UL)]
[assembly: HotfixEntry(typeof(TimerCallbackBehavior), HotfixEntryKind.Timer, "HandleAsync", typeof(Actor), typeof(TimerTick<TimerArgs>))]
[assembly: HotfixEntry(typeof(EscapedTimerCallbackBehavior), HotfixEntryKind.Timer, "HandleAsync", typeof(Actor), typeof(TimerTick<TimerArgs>))]
[assembly: HotfixEntry(typeof(TestHttpServiceImplementation), HotfixEntryKind.Http, "HandleAsync", typeof(LakonaHttpCall))]
[assembly: HotfixEntry(typeof(TestHttpServiceWithWrongReturnType), HotfixEntryKind.Http, "HandleAsync", typeof(LakonaHttpCall))]
[assembly: HotfixLifecycleContracts(typeof(TestLifecycleImplementation), typeof(TestLifecycleContract))]
[assembly: HotfixEntry(typeof(TestServiceWithLifecycleCallImplementation), HotfixEntryKind.Rpc, "PingAsync", typeof(HotfixLifecycleCall<TestServiceRequest>), RpcMethodId = 302)]
[assembly: HotfixEntry(typeof(DuplicateHotfixServiceA), HotfixEntryKind.Rpc, "PingAsync", typeof(HotfixServiceCall<DuplicateHotfixRequest>), RpcMethodId = 1)]
[assembly: HotfixEntry(typeof(DuplicateHotfixServiceB), HotfixEntryKind.Rpc, "PingAsync", typeof(HotfixServiceCall<DuplicateHotfixRequest>), RpcMethodId = 1)]
[assembly: HotfixEntry(typeof(GeneratedServiceCallService), HotfixEntryKind.Rpc, "PingAsync", typeof(GeneratedServiceCall<ConstructorDependencyRequest>), RpcMethodId = 1)]
[assembly: HotfixEntry(typeof(ConstructorDependencyService), HotfixEntryKind.Rpc, "PingAsync", typeof(HotfixServiceCall<ConstructorDependencyRequest>), RpcMethodId = 1)]
[assembly: HotfixEntry(typeof(MultipleConstructorService), HotfixEntryKind.Rpc, "PingAsync", typeof(HotfixServiceCall<ConstructorDependencyRequest>), RpcMethodId = 1)]
[assembly: HotfixEntry(typeof(MarkedConstructorService), HotfixEntryKind.Rpc, "PingAsync", typeof(HotfixServiceCall<ConstructorDependencyRequest>), RpcMethodId = 1)]
[assembly: HotfixEntry(typeof(InstanceRawDtoService), HotfixEntryKind.Rpc, "PingAsync", typeof(ConstructorDependencyRequest), RpcMethodId = 1)]
[assembly: HotfixEntry(typeof(ChatServiceV1), HotfixEntryKind.Rpc, "EchoAsync", typeof(HotfixServiceCall<string>), RpcMethodId = 7)]
[assembly: HotfixEntry(typeof(ChatServiceV2), HotfixEntryKind.Rpc, "EchoAsync", typeof(HotfixServiceCall<string>), RpcMethodId = 7)]
[assembly: HotfixEntry(typeof(WrappedLoginService), HotfixEntryKind.Rpc, "LoginAsync", typeof(HotfixServiceCall<WrappedLoginRequest>), RpcMethodId = 9)]
[assembly: HotfixEntry(typeof(ConstructorInjectedDispatchService), HotfixEntryKind.Rpc, "RunAsync", typeof(HotfixServiceCall<ConstructorInjectedDispatchRequest>), RpcMethodId = 11)]
[assembly: HotfixEntry(typeof(DisposableDispatchService), HotfixEntryKind.Rpc, "RunAsync", typeof(HotfixServiceCall<ConstructorInjectedDispatchRequest>), RpcMethodId = 11)]
[assembly: HotfixEntry(typeof(ThrowingDisposableDispatchService), HotfixEntryKind.Rpc, "RunAsync", typeof(HotfixServiceCall<ConstructorInjectedDispatchRequest>), RpcMethodId = 11)]
[assembly: HotfixEntry(typeof(AsyncDisposableDispatchService), HotfixEntryKind.Rpc, "RunAsync", typeof(HotfixServiceCall<ConstructorInjectedDispatchRequest>), RpcMethodId = 11)]
[assembly: HotfixEntry(typeof(ActivationOrderAlphaService), HotfixEntryKind.Rpc, "RunAsync", typeof(HotfixServiceCall<ConstructorInjectedDispatchRequest>), RpcMethodId = 21)]
[assembly: HotfixEntry(typeof(ActivationOrderZuluService), HotfixEntryKind.Rpc, "RunAsync", typeof(HotfixServiceCall<ConstructorInjectedDispatchRequest>), RpcMethodId = 22)]
[assembly: HotfixEntry(typeof(TimerDispatchService), HotfixEntryKind.Rpc, "RunAsync", typeof(HotfixServiceCall<TimerArgs>), RpcMethodId = 21)]
[assembly: HotfixLifecycleContracts(typeof(ExplicitTimerLifecycle), typeof(ITimerLifecycleContract))]
[assembly: HotfixLifecycleContracts(typeof(TimerLifecycleService), typeof(ITimerLifecycleContract))]
[assembly: HotfixLifecycleContracts(typeof(Hooks), typeof(IBase), typeof(IDerived), typeof(IOther))]
[assembly: HotfixLifecycleContracts(typeof(OtherHooks), typeof(IOther))]
