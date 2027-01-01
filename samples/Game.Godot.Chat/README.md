# Godot Chat

Run a single room over WebSocket and MemoryPack. Start in `samples/Game.Godot.Chat`
in a checkout of this repository. The projects reference the local Lakona sources.

## Run the server and two clients

Install the .NET 10 SDK and the **Godot 4.6 .NET editor** with C# support.
[Client.csproj](Client/Client.csproj) builds for `net8.0` with
`Godot.NET.Sdk/4.6.3` from NuGet. The editor and project SDK have separate
patch versions. This sample has been exercised with the 4.6.2 .NET editor.
Allow package restore on the first build.

1. Build the Hotfix project. This builds the server and Shared contracts and
   puts the Hotfix assembly where the development host loads it.

   ```sh
   dotnet build Server/Hotfix/Server.Hotfix.csproj
   dotnet run --project Server/App/Server.App.csproj --no-build
   ```

2. Wait for `Lakona server started successfully`. The server uses
   `ws://127.0.0.1:20000/ws` and the management listener uses loopback
   port 20080. Both ports must be free. If you change the endpoint in
   [appsettings.json](Server/App/appsettings.json), match the exported
   connection settings on the Login scene.
3. In another terminal in the same sample directory, run
   `dotnet build Client/Client.csproj`. Import [Client/project.godot](Client/project.godot)
   into the .NET editor and run the project. Open a second instance using the
   editor's multiple-instance option or run the .NET editor executable with
   `--path Client` from that terminal. Sign in with two names and send a
   message from each. Each message should appear once on each side.
4. Close one instance. The room keeps its session during the default 60-second
   resume window. The count drops when cleanup removes the expired session.
   Close the other client and press Ctrl+C in the server terminal.

The Login scene owns its connection until it offers the successful login to
the `ChatSession` autoload. The Chat scene takes it once, subscribes and reads
room history after binding. A message sent during the transition can therefore
appear even if its notification arrived before the scene existed. A failed
history read is retried. During recovery the client keeps the session but
does not submit new messages. A terminal failure returns to Login.

To check the scene transitions, leave the server running, build the client
and run the .NET editor executable in PowerShell from the sample directory.
Set `LAKONA_CHAT_PORT` first if using a different port.

```powershell
godot --headless --path Client --script (Resolve-Path ./tests/scene-lifetime.gd)
```

The probe exits during login, logs in again, sends a message, leaves during
a second send and checks that a fresh scene cannot reuse the old login.

## Test a temporary disconnect

With the manual server stopped, run this in PowerShell 7 from the sample directory.

```powershell
./test-game-godot-chat-e2e.ps1 -VerifyBackpressure -VerifyHotfixWatcher
```

The runner uses a private server copy and two .NET clients. It interrupts
one transport while the other client sends two messages, then verifies
session continuity, replay order, duplicate suppression and reuse of the
original proxy. The switches also exercise a full queue and a live Hotfix
reload. Use `-Port` for a different WebSocket port and `-KeepArtifacts`
to keep logs. Restarting a closed game starts a new login. The automated
disconnect test retains the original client in memory.

## What a successful send means

The room commits a message and assigns its room sequence before publishing
notifications. A slow recipient can miss a push. The sender should refresh
history after an uncertain response and avoid automatically resending.
Membership events are hints. The count comes from the room and includes
sessions awaiting recovery.

The client checks for missing messages after binding and sending, on a
sequence gap and periodically while active (five seconds by default).
It merges by room sequence, independently of the transport replay cursor.
The room keeps the latest 100 messages in memory. The client reports gaps
older than that window. Restarting the server clears the room.

Rebuild the client, server and Hotfix together when moving to `Chat2`.
The existing bind and send IDs are unchanged. The new reader uses method
3 and the server actor carries the room sequence. A Hotfix-only update
cannot add that state to an older host.
