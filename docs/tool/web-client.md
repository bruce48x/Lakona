# Web client

Use Web for a plain HTML page with native JavaScript modules. The included
Canvas arena is a consumer of the generated API. Any browser rendering
library can use the same module. No Node, npm or TypeScript build is required.

## Run the starter

Use a matching Lakona.Tool and Lakona.Game.Web package set. For the
System.Text.Json fixes in .NET 10.0.16, use .NET 10.0.16 or a newer patched
10.0 runtime on the host. For self-contained deployments, republish with
the patched runtime. Updating the NuGet package alone does not update the
shared runtime.

Select Web in Hub or run these commands.

```sh
lakona-tool new --name Arena --client-engine web
cd Arena
lakona-tool run
```

Creation produces `Client/lakona.js` and `Client/lakona.d.ts` before the
first server run. Adding a Web client also exports both files into the
new folder. Both operations need a .NET 10 SDK and access to the packages
required by Shared and Lakona.Game.Web. A local NuGet cache can satisfy
these dependencies.

The Web starter uses WebSocket with `web-json-v1`. A custom business
payload format requires a [matching serializer](#standalone-rpc-and-extension-points)
on the server and the client.

Open http://127.0.0.1:20081/ in two tabs. Pick different callsigns and move
with WASD or the arrow keys. The local preview serves the public Client
directory on loopback. Keep secrets and server files outside that directory.
The game connects to ws://127.0.0.1:20000/ws by default. Serve the files
over HTTP so the browser can load ES modules.

Leaving the page closes its client. When the browser restores a cached page
with Back or Forward, the arena clears input and the previous world and shows
the login form. The minimal connection example opens a fresh client instead.
Neither page resumes a discarded login. Network recovery within a visible
page still uses the active session.

## Keep a Web prototype alongside a native client

Follow [Add a client](default-experience.md#add-a-client-to-an-existing-project)
to keep the browser project and add a sibling Unity, Tuanjie, Godot or
Console client against the same Shared contracts. The Web wire profile
has different numeric and enum representations from ordinary C# JSON.

In the other direction, `client add --client-engine web --name Browser
--add-endpoint` can extend a single-listener TCP or KCP starter. It adds
the Web generator, listener and development preview with `Browser/` as
its static root. If the server already supports Web, serve additional
pages with a separate HTTP server. The original preview keeps serving
its original directory. SDK generation also works without a Web listener.
A compatible listener is required to connect.

## Change the page or the game

| What changed | How to try it locally |
| --- | --- |
| `index.html`, `style.css`, or `main.js` | Refresh the browser. |
| A rule in `Server/Hotfix/` | [Rebuild Hotfix and signal the host](default-experience.md#change-a-rule-while-playing). |
| Shared services, notifications, or DTOs | Implement new methods in `Server/Hotfix/`. Regenerate the SDK for editor completion. Restart with `lakona-tool run` and refresh the page to try the new contract. |
| A fresh clone is missing `lakona.js` and `lakona.d.ts` | Regenerate the SDK or start the local Web project. Git ignores these files. |

The App build embeds the client generated from Shared. At startup the
local preview writes both files beside the page it serves. Building
Shared alone leaves client folders untouched.

## Regenerate the Web SDK

From the project root, refresh every recognized Web client.

```sh
lakona-tool client generate
```

To update just the starter folder, run `lakona-tool client generate --name Client`.
For an added folder such as `Browser/`, use `--name Browser`. In Hub,
choose **More → Regenerate Web SDK** and select all Web clients or one
folder.

New Web projects put this step in the root README. Adding a Web client puts
the targeted command in that client's README and leaves your root guide intact.

The command builds Shared and a temporary exporter once for the selected
clients. It neither builds nor starts Server.App, so the server can keep
running. A failed compilation leaves existing files intact.
Keep handwritten code separate from `lakona.js` and `lakona.d.ts`.

Hub runs the folders shown in its preview. New folders appear on refresh.
Bulk generation requires the Web template marker, the original SDK import,
or an intact generated file. Each file has its own generation checksum.
If the preview finds edited or older unsigned SDK files, generation stops
before writing any changes. Back up local work and review the folder.
Select a single folder and confirm replacement in Hub, or run
`lakona-tool client generate --name Browser --overwrite`. The CLI requires
`--name` for `--overwrite`. Update `Lakona.Game.Web` in the host so the
local preview uses the same checks.

Generation rechecks ordinary Shared C# sources and local project, props
and targets files before publication. After changing linked files or
external build inputs, run generation again. Direct exports roll back
the file pair together on failure. For static hosting, publish a fresh
directory and switch traffic after both files are ready.

## Connect, log in, and receive snapshots

Register the notification handlers before connecting. The starter uses
`LakonaGameClient` for the Game handshake, session establishment, heartbeat,
and recovery on the same endpoint. The generated API follows the service
and method names in Shared.

```js
import { LakonaGameClient } from "./lakona.js"

const client = new LakonaGameClient({
  url: "ws://127.0.0.1:20000/ws",
  connectTimeoutMs: 8000,
  requestTimeoutMs: 15000,
  onStateChanged(state, error) { console.log(state, error?.message) },
  onDisconnected({ Kind, Snapshot }) { console.warn(Kind, Snapshot) },
  onUnhandledNotification({ ServiceId, MethodId }) { console.warn(ServiceId, MethodId) },
  onNotificationError({ Method, Error }) { console.error(Method, Error) },
  onError(error) { console.error(error) }
}, {
  OnWorldUpdated(world) { console.log(world.Tick, world.Players.length) }
})

await client.ConnectAsync()
const game = client.Api.Shared.Game
const controller = new AbortController()
const reply = await game.LoginAsync({ PlayerName: "Alice" }, {
  signal: controller.signal, timeoutMs: 5000
})
if (reply.Success) {
  await game.SubmitInputAsync({ DirectionX: 1, DirectionY: 0 })
}
```

### Connection and call outcomes

- `ConnectionState`, `IsConnected`, and `onStateChanged` describe the
  connection. A successful `ConnectAsync` completes Game hello. Login
  still has to succeed.
- A rejected login can be a successful RPC with `reply.Success` set to
  `false`. An RPC error response rejects the Promise with an exported
  `RpcError` carrying a numeric `status`. See the [RPC status model](../rpc/status-error-model.md).
- The default connection deadline is 8 seconds including hello. Calls
  default to 15 seconds each. `ConnectAsync` and generated methods accept
  `timeoutMs` and an `AbortSignal` via `signal`. Aborting stops the local
  wait. A sent request may still execute. The client never automatically
  resends a business call.
- A terminal `Disconnected` state requires a new client and fresh
  authoritative game state. Call `await client.DisposeAsync()` when
  leaving the game.

### Callback ordering

The dispatcher starts notification handlers in wire order. It does not
wait for the Promise returned by a handler. A later handler can finish
first and a nested RPC can receive its response. If a response precedes
a notification, the first continuation of a direct `await` on that RPC
runs before the notification handler starts.

Supply `{ Game: { OnWorldUpdated(world) { /* ... */ } } }` to scope a handler.
Unique method names also work at the top level. If service names collide,
use the generated `"Group.Service"` key in `Callbacks`. Missing handlers
and exceptions from handlers have separate observers as shown above.

## Sessions and reliable pushes

Read `client.Snapshot` for an immutable view of `Phase`, `SessionId`,
`LastReliableSequence`, `Termination` and `Failure`. A successful hello
puts the client in `Ready`. A session establishment moves it to `Active`.
During `Reconnecting`, the client sends its ticket and receive cursor and
confirms recovery with a heartbeat. `SessionResumeWindow` is in milliseconds.
Use `recoveryDelayMs(attempt)` to customize retry delays starting at attempt
zero. The server's window still bounds retries.
The hello must specify positive durations that fit a UTC deadline. The
heartbeat timeout must be at least the interval, measured in wire ticks.
The browser rounds each duration up to milliseconds and schedules long
deadlines in slices without shortening the advertised recovery window.

On terminal disconnect, inspect `onDisconnected` for the previous session ID,
error and snapshot. `RefreshRequired` preserves the session ID and cursor for
diagnosis. `StateLost` and `Terminated` drop them. A termination notice
includes the reason, message, UTC timestamp and precise tick string when
supplied. `ConnectionFailed` includes a failure kind and message.

### Reliable receipt and cursor storage

Reliable pushes are opt-in on the endpoint. `ReliablePushEnabled` reflects
hello negotiation. The browser drops duplicates. A sequence gap ends the
connection with `Snapshot.Phase` set to `RefreshRequired`. Fetch authoritative
state through your application's recovery flow. The client does not fill
the gap automatically.

Receipt advances the cursor before the handler runs, even if the handler
then fails. There is no per-push ACK. By default the cursor lives in
memory. To keep it elsewhere, pass a `cursorStore` in the first constructor
argument.

```js
const cursorStore = {
  load(id) { return sessionStorage.getItem("arena:" + id) },
  save(id, sequence) { sessionStorage.setItem("arena:" + id, sequence) },
  clear(id) { sessionStorage.removeItem("arena:" + id) }
}
```

Use a nonnegative Int64 decimal string or return null for a missing cursor.
The store can return Promises. Honor the final `AbortSignal` argument on
asynchronous loads and saves. Loading precedes session acknowledgement.
Writes are serialized and can skip intermediate sequences. A load failure,
a stalled read or write, or three consecutive save failures ends recovery.
The client calls optional `clear` on state loss or termination. Within one
client, a new load or clear for the same ID waits for the actual previous
store operation to finish, even after cancellation or a protocol timeout.
Clear errors reach `onError`. Terminal state is visible immediately.
Concurrent `DisposeAsync()` calls share the wait for all issued store operations,
including unacknowledged loads and pending clears. Settle store Promises after
cleanup even on cancellation. A store that never settles can delay disposal.
The application owns the store and can close it once disposal completes.
A page reload starts a new login because the session ticket stays in memory.

## Standalone RPC and extension points

Use `RpcClient` with a standalone Lakona RPC WebSocket server that exposes
the same Shared contracts. It opens the transport and uses the generated
`Api` and callbacks without Game hello, tickets or automatic session recovery.
Use `LakonaGameClient` for a Game endpoint. Both clients accept these options.

```js
import { RpcClient } from "./lakona.js"

const rpc = new RpcClient({
  url: "ws://127.0.0.1:20000/ws",
  webSocketFactory: url => new WebSocket(url),
  keepAlive: { intervalMs: 15000, timeoutMs: 45000 },
  onDiagnostic(event) {
    if (event.Kind === "Call") console.log(event.MethodId, event.Outcome, event.DurationMs)
  }
})
await rpc.ConnectAsync()
// Call the methods exposed by the standalone server using rpc.Api.
await rpc.DisposeAsync()
```

- The socket factory must return a fresh WebSocket-compatible object for
  each attempt synchronously. The client owns it and sets `binaryType` to
  `arraybuffer`. Cancellation or disposal inside the factory or a property
  setter closes the returned socket without starting a handshake.
- Adapters can deliver several length-prefixed frames in one binary message.
  Remote close follows complete frames already delivered, even when raised
  in the same JavaScript turn. Partial frames are discarded. The dispatcher
  does not wait for application callback Promises. Local disposal, malformed
  input and queue overflow stop dispatch immediately.
- Keepalive is optional. It sends RPC pings and requires a matching pong
  before the timeout. Game heartbeat remains independent.
- Diagnostics are opt-in immutable events for connection state, incoming
  and outgoing frames, RPC completion and notifications. Byte counts exclude
  the length prefix. Events omit payloads and session credentials.
- Supply a synchronous `serializer` with `encode(value, context)` returning
  a Uint8Array and `decode(bytes, context)` returning a value. Context carries
  `ServiceId`, `MethodId` and `Kind` (request, response or notification).
  It handles business payloads only. A server needs the matching
  `IRpcSerializer`. Delegate unchanged methods to the exported `jsonSerializer`.
- A synchronous `frameCodec` can transform complete RPC envelopes, including
  control frames. Both `encode` and `decode` take and return a Uint8Array.
  The length prefix sits outside this hook. Match the server transform
  and keep both sizes within the 64 MiB limit.

## JSON wire and type mapping

The JSON starter registers `web-json-v1` using
`new JsonRpcSerializer(Lakona.Game.Web.WebAssets.JsonOptions())`.
All nodes that publish to these sessions need the same profile. Existing JSON
and MemoryPack endpoints retain their own profiles. Only business payloads
use JSON. The browser runtime implements length framing, RPC v1, Game hello
v2, and the binary framework messages. It supports reliable receipt and
replay when enabled. The arena defaults to best-effort snapshots.
Optional RPC compression and encryption transforms are outside this profile.

| Shared member | JavaScript and declarations |
| --- | --- |
| long, ulong, 64-bit enums | Decimal string in both directions. Convert to BigInt for arithmetic and back to string before sending. |
| decimal | Exact base-10 string without exponent. Avoid converting through Number. |
| Other standard integer types, float, double, ordinary enums | number |
| bool, string, char | boolean or string |
| Guid, DateTime, DateTimeOffset, TimeSpan, byte array | JSON string, with base64 for byte arrays |
| One-dimensional arrays, lists, collection interfaces and HashSet | Arrays with nullable elements preserved |
| Dictionary, IDictionary, IReadOnlyDictionary, SortedDictionary | Records keyed by string, Guid, integer or enum. Use the numeric enum value. JSON object keys are strings. |
| DTOs and closed generic DTOs | Plain objects with the declared JSON member names. Each concrete generic shape gets a declaration. |
| ValueTask and ValueTask of T | Promise of void or T |

Import generated enum constants from `lakona.js`. Namespaces distinguish
DTOs with the same short name. Check `lakona.d.ts` for exact exported names.
Enum types accept the underlying wire representation, including unnamed zero,
newer values and flag combinations. Keep a fallback branch when switching on
known values. Regenerate older declarations that used a closed literal union.
The Web template references System.Text.Json in Shared on both targets.
The generator reads visible fields and properties, nullable annotations,
JsonPropertyName, JsonIgnore conditions, visible JsonInclude members,
JsonRequired, JsonExtensionData and basic numeric JsonNumberHandling.
Numeric handling applies to scalar members, array and list elements, and
dictionary values. A member setting takes precedence over the containing
type. Nested DTOs use their own settings. Regenerate declarations and check
collection consumers if numbers are written and read as strings.
One declaration describes both directions, so members omitted in one
direction may be optional. Overloads within one service and open generics
remain unsupported. The generator reports LAKONA41001 for unsupported
shapes it detects. The declaration file provides editor types.
It does not perform runtime request validation. Match the server's JSON
rules and represent optional data explicitly.

### Polymorphism and custom converters

Use `JsonDerivedType` with distinct string or integer tags. The generator
uses the discriminator from `JsonPolymorphic` or the default `$type`.
An abstract base with `[JsonDerivedType(typeof(Fox), "fox")]` and
`[JsonDerivedType(typeof(Bird), 2)]` produces a union of
`Fox & { "$type": "fox" }` and `Bird & { "$type": 2 }`. The server resolves
the declared tags. Send the tag as a regular property on the JS object.

A type or member with a `JsonConverter` attribute uses its actual JSON
representation on the wire. The generator cannot infer arbitrary converter
code. Its declaration uses `WireValue<"...">` with an `unknown` fallback.
Use the generated key in a handwritten declaration next to the module
to describe that value to editors. For example, a converter that writes
a string for `Shared.Contracts.Game.Money` can use the following augmentation.

```ts
import "./lakona.js"
declare module "./lakona.js" {
  interface CustomJsonTypes {
    "Shared.Contracts.Game.Money": string
  }
}
```

## Use an existing page or publish static files

Use a Web starter as the server or reference Lakona.Game.Web privately on
a ServerApp with a direct Shared reference. Register WebSocket and the
matching serializer. Call `Lakona.Game.Web.WebAssets.WriteTo(directory)` at the
desired export boundary. This is the only generation step needed in a
custom host. The Web starter already does it for local runs.

For a separate deployment, run the built Web App's export mode with a
destination path. It writes the module and its declarations and exits without
opening listeners. After a Release build, run this from the project root.

```sh
dotnet Server/App/bin/Release/net10.0/Server.App.dll --export-web Client
```

Publish the public page and module together. Set the URL in main.js to
the deployed WebSocket endpoint, using WSS for an HTTPS page. The local
preview runs only from the normal Server/App build layout with the project
and Client/index.html present. Keep generated
assets and server builds together when updating the protocol.

## Maintainer verification

From the Lakona repository, use Node 22 or later and PowerShell 7 for the
same Web smoke test as the repository workflow.

```powershell
./scripts/game/ci/verify-lakona-tool-web.ps1
```

It builds local candidates unless given a verified candidate directory via
`-FeedDir`, installs the Tool, generates a fresh Web project in an isolated
package cache and runs the checks below. The server uses temporary loopback
ports. The test logs the workspace under `.tmp` for diagnosis.

To repeat just one check against an existing starter, run it directly.

- `node tests/Web/lifecycle.mjs <path-to-Client>` uses the JSON starter
  with scripted frames to check standalone RPC, codecs, keepalive, ordering,
  cancellation, deadlines, cursor storage, recovery and diagnostics.
- `node tests/Web/page.mjs` exercises page transitions in the two templates
  with controlled login and input completions.
- `node tests/Web/unity-bridge.mjs` runs the Unity WebGL bridge against
  hosts that accept, reject or ignore close during the opening handshake.
- `node tests/Web/arena.mjs <path-to-Client> [port]` requires the running Web starter
  and checks declarations, two real sockets, movement seen by a peer and
  recovery on a replacement connection.

The sample page itself uses only browser APIs.
