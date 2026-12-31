# Unity.MemoryPack.Kcp

MemoryPack-based RPC sample over KCP.

## Structure

- `Server`: .NET 10 KCP server
- `Client`: Unity 2022 LTS client

## Quick Start

With Unity closed, [restore the client dependencies](../Common/README.md) from the repository root.

```powershell
pwsh -NoProfile -File scripts/unity/restore-samples.ps1 -Sample Rpc.Unity.MemoryPack.Kcp
```

Unity and the server compile the same [player contracts](../Common/RpcPlayer) and the server uses the shared [player service](../Common/Server/PlayerService.cs).

Build the server from the repository root.

```powershell
pwsh -NoProfile -File .\scripts\rpc\sample.ps1 -Sample Rpc.Unity.MemoryPack.Kcp
```

Run the server:

```powershell
pwsh -NoProfile -File .\scripts\rpc\sample.ps1 -Sample Rpc.Unity.MemoryPack.Kcp -Run
```

The server listens on port `20000` by default. Append `-Port 23456` to run another instance and set the client to the same port. Stop each server with Ctrl+C in the terminal that started it.

Open `samples/Rpc.Unity.MemoryPack.Kcp/Client`, load `Assets/Scenes/ConnectionTest.unity`, and press Play.

The Unity client opens one KCP connection, logs in, then calls `IncrStep()` at a fixed interval. The server creates one `PlayerService` per accepted connection, so each client connection keeps its own counter.

The [shared MemoryPack player DTOs](../Common/RpcMemoryPack/PlayerDtos.cs) use `GenerateType.VersionTolerant` plus explicit `MemoryPackOrder(...)` numbering. This is intentional for compatibility when newer and older builds overlap, so DTO fields can evolve with a lower risk of breaking existing clients or servers.

The client entry is intentionally minimal:

```csharp
var options = new RpcClientOptions(
    new KcpTransport(_endpoint.Host, _endpoint.Port),
    new MemoryPackRpcSerializer());

await using var client = new RpcClient(options, callbacks);
await client.ConnectAsync();
var player = client.Api.Game.Player;
```
