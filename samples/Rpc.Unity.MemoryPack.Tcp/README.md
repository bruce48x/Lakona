# Unity.MemoryPack.Tcp

MemoryPack-based RPC sample over TCP.

## Structure

- `Server`: .NET 10 TCP server
- `Client`: Unity 2022 LTS client

## Quick Start

With Unity closed, [restore the client dependencies](../Common/README.md) from the repository root.

```powershell
pwsh -NoProfile -File scripts/unity/restore-samples.ps1 -Sample Rpc.Unity.MemoryPack.Tcp
```

Unity and the server compile the same [player contracts](../Common/RpcPlayer) and the server uses the shared [player service](../Common/Server/PlayerService.cs).

Build the server from the repository root.

```powershell
pwsh -NoProfile -File .\scripts\rpc\sample.ps1 -Sample Rpc.Unity.MemoryPack.Tcp
```

Run the server:

```powershell
pwsh -NoProfile -File .\scripts\rpc\sample.ps1 -Sample Rpc.Unity.MemoryPack.Tcp -Run
```

The server listens on port `20000` by default. Append `-Port 23456` to run another instance and set the client to the same port. Stop each server with Ctrl+C in the terminal that started it.

Keepalive defaults to a 15-second interval and a 45-second timeout. Append
these arguments to the run command to override both values.

```powershell
--keepalive-interval 00:00:05 --keepalive-timeout 00:00:20
```

Open `samples/Rpc.Unity.MemoryPack.Tcp/Client`, load `Assets/Scenes/ConnectionTest.unity`, and press Play.

The Unity client opens multiple TCP connections. Each connection uses three independent services:

- `IPlayerService`
- `IInventoryService`
- `IQuestService`

Each service has its own notification contract. After the player login succeeds, the client keeps calling:

- `IPlayerService.IncrStep()`
- `IInventoryService.IncrRevision()`
- `IQuestService.IncrProgress()`

The server pushes updates back through:

- `IPlayerNotifications.OnNotify(...)`
- `IInventoryNotifications.OnInventoryNotify(...)`
- `IQuestNotifications.OnQuestNotify(...)`

The [shared MemoryPack player DTOs](../Common/RpcMemoryPack/PlayerDtos.cs) use `GenerateType.VersionTolerant` plus explicit `MemoryPackOrder(...)` numbering. This keeps payload evolution safer when newer and older client/server builds coexist, so adding optional fields later is less likely to break cross-version communication.

The Unity client entry now uses `RpcClientOptions` plus the generated `RpcClient.Api` facade:

```csharp
var options = new RpcClientOptions(
    new TcpTransport(_endpoint.Host, _endpoint.Port),
    new MemoryPackRpcSerializer())
{
    KeepAlive = new RpcKeepAliveOptions
    {
        Enabled = true,
        Interval = TimeSpan.FromSeconds(15),
        Timeout = TimeSpan.FromSeconds(45)
    }
};

await using var client = new RpcClient(options, callbacks);
await client.ConnectAsync();

var player = client.Api.Game.Player;
```
