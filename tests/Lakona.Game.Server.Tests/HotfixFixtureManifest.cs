using Lakona.Game.Server.Hotfix;
using Lakona.Game.Server.Hotfix.Abstractions;
using Lakona.Game.Server.Hotfix.Timers;
using static Lakona.Game.Server.Tests.Actors.ActorActivationCatalogTests;
using static Lakona.Game.Server.Tests.ActorTimerTests;
using static Lakona.Game.Server.Tests.SessionLifecycleSelectionTests;

[assembly: HotfixApplication(typeof(Lakona.Game.Server.Tests.LakonaGameServerTests))]
[assembly: HotfixRequiredService(typeof(Lakona.Game.Server.Tests.LakonaGameServerTests.GeneratedRequiredServiceForTest), typeof(HotfixServiceCall<>))]

// Each scan selects the declarations for one scenario from the shared test assembly.
[assembly: HotfixManifest(1, 7,
    typeof(HotfixLifecycleHostedFixture.RoomBehavior),
    typeof(HotfixLifecycleTimerFixture.RoomBehavior),
    typeof(Control),
    typeof(Realtime),
    typeof(TimerBehavior))]

[assembly: HotfixEntry(typeof(HotfixLifecycleHostedFixture.RoomBehavior), HotfixEntryKind.ActorStart, "StartAsync", typeof(HotfixLifecycleHostedFixture.RoomActor), typeof(ActorStartCall))]
[assembly: HotfixEntry(typeof(HotfixLifecycleHostedFixture.RoomBehavior), HotfixEntryKind.ActorStop, "StopAsync", typeof(HotfixLifecycleHostedFixture.RoomActor), typeof(ActorStopCall))]
[assembly: HotfixEntry(typeof(HotfixLifecycleTimerFixture.RoomBehavior), HotfixEntryKind.ActorStart, "StartAsync", typeof(HotfixLifecycleTimerFixture.RoomActor), typeof(ActorStartCall))]
[assembly: HotfixLifecycleContracts(typeof(Control), typeof(IGameSessionLifecycle))]
[assembly: HotfixLifecycleContracts(typeof(Realtime), typeof(IGameSessionLifecycle))]
[assembly: HotfixEntry(typeof(TimerBehavior), HotfixEntryKind.Timer, "TickWithoutArgsAsync", typeof(TimerActor), typeof(TimerTick))]
[assembly: HotfixEntry(typeof(TimerBehavior), HotfixEntryKind.Timer, "TickAsync", typeof(TimerActor), typeof(TimerTick<int>))]
