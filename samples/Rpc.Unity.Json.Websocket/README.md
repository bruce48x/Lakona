# Unity.Json.Websocket

Minimal RPC sample over WebSocket with JSON serialization.

## Structure

- `Server`: .NET 10 WebSocket server
- `Client`: Unity 2022 LTS client

## Quick Start

With Unity closed, [restore the client dependencies](../Common/README.md) from the repository root.

```powershell
pwsh -NoProfile -File scripts/unity/restore-samples.ps1 -Sample Rpc.Unity.Json.Websocket
```

Unity and the server compile the same [player contracts](../Common/RpcPlayer) and the server uses the shared [player service](../Common/Server/PlayerService.cs).

Build the server from the repository root.

```powershell
pwsh -NoProfile -File .\scripts\rpc\sample.ps1 -Sample Rpc.Unity.Json.Websocket
```

Run the server:

```powershell
pwsh -NoProfile -File .\scripts\rpc\sample.ps1 -Sample Rpc.Unity.Json.Websocket -Run
```

The server listens on port `20000` by default. Append `-Port 23456` to run another instance and set the client to the same port. Stop each server with Ctrl+C in the terminal that started it.

Keepalive defaults to a 15-second interval and a 45-second timeout. Append
these arguments to the run command to override both values.

```powershell
--keepalive-interval 00:00:05 --keepalive-timeout 00:00:20
```

Open `samples/Rpc.Unity.Json.Websocket/Client`, load `Assets/Scenes/ConnectionTest.unity`, and press Play.

The Unity client opens multiple WebSocket connections to `ws://127.0.0.1:20000/ws`, logs in, then keeps calling `IncrStep()`. The server maintains one counter per connection and sends updates through `IPlayerNotifications.OnNotify(...)`.

The Unity client entry now uses `RpcClientOptions` plus the generated `RpcClient.Api` facade:

```csharp
var options = new RpcClientOptions(
    new WsTransport(_endpoint.GetWebSocketUrl()),
    new JsonRpcSerializer())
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
