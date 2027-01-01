#Requires -Version 7.0
<#
.SYNOPSIS
    Dedicated end-to-end test for samples/Game.Godot.Chat.

.DESCRIPTION
    Builds the sample server, starts it as a real process, builds a temporary
    console client harness from the sample's LoginClient.cs and ChatClient.cs,
    sends real WebSocket/MemoryPack RPC requests, verifies the login response,
    checks pushes and recovery with two clients, and stops the server.
    -VerifyHotfixWatcher and -VerifyBackpressure change only this run's copy.
    The pressure check fills one session queue and reconciles a rejected echo.
    -TimeoutSeconds bounds server readiness and each client push or phase wait.
#>

[CmdletBinding()]
param(
    [int]$Port = 20000,

    [ValidateRange(1, 1800)][int]$TimeoutSeconds = 30,

    [string]$PlayerName = "E2E-GodotChat",

    [string]$MessageText = "E2E-GodotChat message",

    [switch]$VerifyHotfixWatcher,

    [switch]$VerifyBackpressure,

    [switch]$KeepArtifacts
)

$ErrorActionPreference = "Stop"

$sampleRoot = $PSScriptRoot
$repoRoot = (Resolve-Path (Join-Path $sampleRoot '../..')).Path
# Keep the same depth as samples/Game.Godot.Chat for references to src/.
$artifactsRoot = Join-Path $repoRoot ".tmp/godot-chat-$([guid]::NewGuid().ToString('N'))"
$serverProject = Join-Path $artifactsRoot "Server/App/Server.App.csproj"
$hotfixProject = Join-Path $artifactsRoot "Server/Hotfix/Server.Hotfix.csproj"
$harnessDir = Join-Path $artifactsRoot "client-harness"
$serverOut = Join-Path $artifactsRoot "server.out.log"
$serverErr = Join-Path $artifactsRoot "server.err.log"
$clientOut = Join-Path $artifactsRoot "client.out.log"
$endpoint = "ws://127.0.0.1:$Port/ws"
$serverProcess = $null
$completed = $false
$previousPort = $env:Lakona__Endpoints__0__Port
$previousHost = $env:Lakona__Endpoints__0__Host
$previousPath = $env:Lakona__Endpoints__0__Path
$previousMsBuildServer = $env:DOTNET_CLI_DO_NOT_USE_MSBUILD_SERVER

function Write-Step {
    param([string]$Text)
    Write-Host ""
    Write-Host "==> $Text" -ForegroundColor Cyan
}

function Invoke-Checked {
    param(
        [string]$FilePath,
        [string[]]$Arguments,
        [string]$FailureMessage
    )

    & $FilePath @Arguments
    if ($LASTEXITCODE -ne 0) {
        throw "$FailureMessage (exit code $LASTEXITCODE)"
    }
}

function Test-PortOpen {
    param(
        [string]$HostName,
        [int]$HostPort
    )

    $client = [System.Net.Sockets.TcpClient]::new()
    try {
        $connect = $client.ConnectAsync($HostName, $HostPort)
        return $connect.Wait(300) -and $client.Connected
    }
    catch {
        return $false
    }
    finally {
        $client.Dispose()
    }
}

function Assert-PortAvailable {
    param(
        [string]$HostName,
        [int]$HostPort
    )

    if (Test-PortOpen -HostName $HostName -HostPort $HostPort) {
        throw "Port $HostName`:$HostPort already accepts connections before the E2E server starts. Select a free -Port."
    }
}

function Wait-FileContains {
    param(
        [string]$Path,
        [string]$Text,
        [int]$Seconds,
        [System.Diagnostics.Process]$Process
    )

    $deadline = [DateTimeOffset]::UtcNow.AddSeconds($Seconds)
    while ([DateTimeOffset]::UtcNow -lt $deadline) {
        if ($Process -and $Process.HasExited) {
            return $false
        }

        if (Test-Path -LiteralPath $Path) {
            try {
                $content = Get-Content -Raw -LiteralPath $Path
                if ($content.Contains($Text)) {
                    return $true
                }
            }
            catch {
            }
        }

        Start-Sleep -Milliseconds 500
    }

    return $false
}

function Get-FileTail {
    param(
        [string]$Path,
        [int]$LineCount = 80
    )

    if (-not (Test-Path -LiteralPath $Path)) {
        return ""
    }

    return (Get-Content -LiteralPath $Path -Tail $LineCount) -join [Environment]::NewLine
}

function Copy-ChatSample([string]$Source, [string]$Destination) {
    New-Item -ItemType Directory -Path $Destination | Out-Null
    foreach ($folder in 'Server','Shared') {
        foreach ($file in Get-ChildItem -LiteralPath (Join-Path $Source $folder) -Recurse -File) {
            $relative = [IO.Path]::GetRelativePath($Source, $file.FullName)
            if ($relative -match '[\\/](bin|obj)[\\/]') { continue }
            $copy = Join-Path $Destination $relative
            [IO.Directory]::CreateDirectory((Split-Path $copy)) | Out-Null
            [IO.File]::Copy($file.FullName, $copy)
        }
    }
}

function Enable-ChatAdmissionProbe {
    # Only the isolated server is changed. Pause the real queue worker after
    # admission and before assigning a reliable push sequence.
    $settings = Join-Path $artifactsRoot 'Server/App/appsettings.json'
    $config = Get-Content -LiteralPath $settings -Raw | ConvertFrom-Json -AsHashtable
    $config.Lakona.Notifications = @{ MaximumPendingPerSession = 1 }
    $config | ConvertTo-Json -Depth 32 | Set-Content -LiteralPath $settings -Encoding UTF8
    $program = Join-Path $artifactsRoot 'Server/App/Program.cs'
    $source = [IO.File]::ReadAllText($program)
    $marker = 'new MemoryPackRpcSerializer()'
    if (!$source.Contains($marker)) { throw 'Chat serializer registration changed.' }
    $probe = @'
using System.Buffers;
using Lakona.Rpc.Core;
using Lakona.Rpc.Serializer.MemoryPack;
using Shared.Contracts.Chat;

internal sealed class AdmissionProbe : IRpcSerializer
{
    private readonly IRpcSerializer _inner = new MemoryPackRpcSerializer();
    private static readonly string Root = __RUN_DIRECTORY__;

    public void Serialize<T>(IBufferWriter<byte> destination, T value)
    {
        if (value is ChatMessage message && message.Text == Path.GetFileName(Root))
        {
            File.WriteAllText(Path.Combine(Root, "entered"), "ready");
            if (!SpinWait.SpinUntil(() => File.Exists(Path.Combine(Root, "release")), TimeSpan.FromSeconds(__TIMEOUT__)))
                throw new TimeoutException("The test did not release the Chat queue.");
        }
        _inner.Serialize(destination, value);
    }

    public T Deserialize<T>(ReadOnlySpan<byte> source) => _inner.Deserialize<T>(source);
    public T Deserialize<T>(ReadOnlyMemory<byte> source) => _inner.Deserialize<T>(source);
}
'@
    $probe = $probe.Replace('__RUN_DIRECTORY__', ($artifactsRoot | ConvertTo-Json -Compress))
    $probe = $probe.Replace('__TIMEOUT__', [string]$TimeoutSeconds)
    Set-Content -LiteralPath (Join-Path $artifactsRoot 'Server/App/AdmissionProbe.cs') -Value $probe -Encoding UTF8
    [IO.File]::WriteAllText($program, $source.Replace($marker, 'new AdmissionProbe()'))
}

function Set-ChatServiceWatcherLog {
    param([string]$Token)

    $chatServiceSource = Join-Path $artifactsRoot 'Server/Hotfix/Chat/ChatService.cs'

    if (-not (Test-Path -LiteralPath $chatServiceSource)) {
        throw "Missing ChatService source file: $chatServiceSource"
    }

    $content = [System.IO.File]::ReadAllText($chatServiceSource)
    $oldLine = '            _logger.LogInformation("Sending {CharacterCount} characters", text.Length);'
    $newLine = "            _logger.LogInformation(`"LakonaHotfixWatcherE2E $Token {CharacterCount} characters`", text.Length);"
    if (-not $content.Contains($oldLine)) {
        throw "Could not find the expected SendAsync log line in $chatServiceSource"
    }

    [System.IO.File]::WriteAllText($chatServiceSource, $content.Replace($oldLine, $newLine))
}

function Write-HarnessProject {
    New-Item -ItemType Directory -Force -Path $harnessDir | Out-Null

    $sharedProject = Join-Path $artifactsRoot "Shared/Shared.csproj"
    $loginClientSource = Join-Path $sampleRoot "Client/Scripts/Login/LoginClient.cs"
    $historySource = Join-Path $sampleRoot "Client/Scripts/Chat/ChatHistory.cs"
    $chatClientSource = Join-Path $sampleRoot "Client/Scripts/Chat/ChatClient.cs"
    $coreProject = Join-Path $repoRoot "src/Lakona.Rpc.Core/Lakona.Rpc.Core.csproj"
    $rpcClientProject = Join-Path $repoRoot "src/Lakona.Rpc.Client/Lakona.Rpc.Client.csproj"
    $webSocketProject = Join-Path $repoRoot "src/Lakona.Rpc.Transport.WebSocket/Lakona.Rpc.Transport.WebSocket.csproj"
    $memoryPackProject = Join-Path $repoRoot "src/Lakona.Rpc.Serializer.MemoryPack/Lakona.Rpc.Serializer.MemoryPack.csproj"
    $gameAbstractionsProject = Join-Path $repoRoot "src/Lakona.Game.Abstractions/Lakona.Game.Abstractions.csproj"
    $gameClientProject = Join-Path $repoRoot "src/Lakona.Game.Client/Lakona.Game.Client.csproj"
    $analyzerProject = Join-Path $repoRoot "src/Lakona.Rpc.Analyzers/Lakona.Rpc.Analyzers.csproj"

    $projectContent = @"
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <TargetFramework>net10.0</TargetFramework>
    <ImplicitUsings>enable</ImplicitUsings>
    <Nullable>enable</Nullable>
    <LangVersion>latest</LangVersion>
    <LakonaRpcGeneratedNamespace>Client.Generated</LakonaRpcGeneratedNamespace>
  </PropertyGroup>

  <ItemGroup>
    <CompilerVisibleProperty Include="LakonaRpcGeneratedNamespace" />
  </ItemGroup>

  <ItemGroup>
    <Compile Include="$loginClientSource" Link="Client/Login/LoginClient.cs" />
    <Compile Include="$historySource" Link="Client/Chat/ChatHistory.cs" />
    <Compile Include="$chatClientSource" Link="Client/Chat/ChatClient.cs" />
  </ItemGroup>

  <ItemGroup>
    <ProjectReference Include="$sharedProject" TargetFramework="net10.0">
      <SetTargetFramework>TargetFramework=net10.0</SetTargetFramework>
    </ProjectReference>
    <ProjectReference Include="$coreProject" />
    <ProjectReference Include="$rpcClientProject" />
    <ProjectReference Include="$webSocketProject" />
    <ProjectReference Include="$memoryPackProject" />
    <ProjectReference Include="$gameAbstractionsProject" />
    <ProjectReference Include="$gameClientProject" />
    <ProjectReference Include="$analyzerProject" ReferenceOutputAssembly="false" OutputItemType="Analyzer" PrivateAssets="all" />
  </ItemGroup>
</Project>
"@

    Set-Content -LiteralPath (Join-Path $harnessDir "Game.Godot.Chat.E2E.Client.csproj") -Value $projectContent -Encoding UTF8

    $programContent = @'
using Client.Chat;
using Client.Login;
using Lakona.Game.Client;
using Lakona.Game.Client.Sessions;
using Lakona.Rpc.Core;
using Lakona.Rpc.Serializer.MemoryPack;
using Lakona.Rpc.Transport.WebSocket;
using Shared.Contracts.Chat;
using System.Collections.Concurrent;

var endpoint = args.Length > 0 ? args[0] : "ws://127.0.0.1:20000/ws";
var playerName = args.Length > 1 ? args[1] : "E2E-GodotChat";
var messageText = args.Length > 2 ? args[2] : "E2E-GodotChat message";
var timeout = TimeSpan.FromSeconds(int.Parse(args[3], System.Globalization.CultureInfo.InvariantCulture));

Console.WriteLine("[E2E] Starting client harness.");
Console.WriteLine("[E2E] Endpoint: {0}", endpoint);

var gate = new TestTransportGate();
await using var loginClient = new LoginClient(new LakonaGameClientOptions(
    () => gate.Wrap(new WsTransport(endpoint)),
    new MemoryPackRpcSerializer()));

var pushedMessages = new ConcurrentQueue<ChatMessage>();
var pushCounts = new ConcurrentDictionary<string, int>(StringComparer.Ordinal);
var pushAvailable = new SemaphoreSlim(0);
loginClient.OnMessageReceived += message =>
{
    Console.WriteLine("[E2E] Push received: {0}: {1}", message.SenderName, message.Text);
    pushedMessages.Enqueue(message);
    pushCounts.AddOrUpdate(message.SenderName + "\n" + message.Text, 1, static (_, count) => count + 1);
    pushAvailable.Release();
};

async Task<ChatMessage> WaitForPushAsync(string sender, string text, string label)
{
    var deadline = DateTimeOffset.UtcNow + timeout;
    while (DateTimeOffset.UtcNow < deadline)
    {
        while (pushedMessages.TryDequeue(out var message))
        {
            if (message.SenderName == sender && message.Text == text)
            {
                return message;
            }
        }

        var remaining = deadline - DateTimeOffset.UtcNow;
        await pushAvailable.WaitAsync(remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero);
    }

    throw new TimeoutException($"Timed out waiting for {label}.");
}

async Task WaitForPhaseAsync(ClientSessionPhase phase, string label)
{
    var deadline = DateTimeOffset.UtcNow + timeout;
    while (DateTimeOffset.UtcNow < deadline)
    {
        if (loginClient.GameClient.Snapshot.Phase == phase)
        {
            return;
        }

        await Task.Delay(20);
    }

    throw new TimeoutException($"Timed out waiting for {label}; current phase is {loginClient.GameClient.Snapshot.Phase}.");
}

await loginClient.ConnectAsync();
Console.WriteLine("[E2E] Connected.");

var loginReply = await loginClient.LoginAsync(playerName);
Console.WriteLine("[E2E] LoginAsync returned {0} member(s) and {1} recent message(s).",
    loginReply.Members.Count,
    loginReply.RecentMessages.Count);

if (!loginReply.Members.Any(member => member.Name == playerName))
{
    throw new InvalidOperationException("LoginAsync reply did not include the E2E player.");
}

var originalSessionId = loginClient.GameClient.Snapshot.SessionId;
if (loginClient.GameClient.Snapshot.Phase != ClientSessionPhase.Active ||
    string.IsNullOrWhiteSpace(originalSessionId))
{
    throw new InvalidOperationException("LoginAsync completed before the framework Session establishment barrier.");
}

var chatClient = new ChatClient(loginClient);
await chatClient.BindAsync(loginReply);
Console.WriteLine("[E2E] BindAsync completed.");

await chatClient.SendAsync(messageText);
Console.WriteLine("[E2E] SendAsync completed.");

var received = await WaitForPushAsync(playerName, messageText, "chat push");
if (received.Text != messageText || received.SenderName != playerName)
{
    throw new InvalidOperationException("Received chat push did not match the sent message.");
}

var history = new ChatHistory();
var displayed = new List<string>();
void Display(string _, string text) => displayed.Add(text);
void NoGap(long count) => throw new InvalidOperationException($"Lost {count} retained messages.");
history.Merge(loginReply.RecentMessages, Display, null);
var initial = await chatClient.ReadAsync(history.Sequence);
history.Merge(initial.Messages, Display, NoGap);
if (history.Sequence != received.RoomSequence || initial.MemberCount != loginReply.Members.Count ||
    history.TryAdvance(received.RoomSequence))
    throw new InvalidOperationException("Room history and the first live push disagreed.");

string? rejected = null;
if (args.Length > 4)
{
    var root = args[4];
    if (args.Length != 5 || !Path.IsPathFullyQualified(root) || !Directory.Exists(root))
        throw new ArgumentException("Expected one absolute admission probe directory.");
    var blocked = Path.GetFileName(root);
    rejected = blocked + "-rejected";
    var next = blocked + "-next";
    var first = chatClient.SendAsync(blocked);
    try
    {
        using var limit = new CancellationTokenSource(timeout);
        while (!File.Exists(Path.Combine(root, "entered"))) await Task.Delay(10, limit.Token);
        await chatClient.SendAsync(rejected).WaitAsync(limit.Token);
        if (first.IsCompleted) throw new InvalidOperationException("First message was not held in the queue.");
        // The last message can be discovered even without a subsequent push.
        var pending = await chatClient.ReadAsync(history.Sequence).AsTask().WaitAsync(limit.Token);
        if (!pending.Messages.Select(m => m.Text).SequenceEqual(new[] { blocked, rejected }))
            throw new InvalidOperationException("A rejected echo must remain committed exactly once.");
    }
    finally { File.WriteAllText(Path.Combine(root, "release"), "done"); }

    await first.WaitAsync(timeout);
    var a = await WaitForPushAsync(playerName, blocked, "held push");
    if (!history.TryAdvance(a.RoomSequence)) throw new InvalidOperationException("Initial room order changed.");
    await chatClient.SendAsync(next);
    var c = await WaitForPushAsync(playerName, next, "next admitted push");
    if (c.RoomSequence != a.RoomSequence + 2 || history.TryAdvance(c.RoomSequence))
        throw new InvalidOperationException("The client advanced across a room gap.");
    var update = await chatClient.ReadAsync(history.Sequence);
    history.Merge(update.Messages, Display, NoGap);
    history.Merge(update.Messages, Display, NoGap);
    if (!displayed.TakeLast(2).SequenceEqual(new[] { rejected, next }) ||
        displayed.Count(text => text == rejected) != 1 || history.TryAdvance(c.RoomSequence))
        throw new InvalidOperationException("Room update duplicated or skipped the rejected message.");
    for (var index = 0; index < 101; index++)
        await chatClient.SendAsync($"window-{index}").WaitAsync(timeout);
    var retained = await chatClient.ReadAsync(history.Sequence);
    long missing = 0;
    var suffix = new List<string>();
    history.Merge(retained.Messages, (_, text) => suffix.Add(text), count => missing += count);
    if (missing != 1 || !suffix.SequenceEqual(Enumerable.Range(1, 100).Select(i => $"window-{i}")))
        throw new InvalidOperationException("Room history must report the gap and keep exactly the latest 100 messages.");
    Console.WriteLine("[E2E] History truncation verified. One unavailable and 100 recovered.");
    Console.WriteLine("[E2E] Backpressure verified. Rejected echo recovered once from room history.");
}

var peerName = playerName + "-peer";
await using var peer = new LoginClient(new LakonaGameClientOptions(
    () => new WsTransport(endpoint),
    new MemoryPackRpcSerializer()));
await peer.ConnectAsync();
var peerReply = await peer.LoginAsync(peerName);
// A scene can be replaced after LoginAsync returns and before BindAsync.
// The room cursor spans this interval even when there was no subscriber.
var betweenScenes = messageText + " during handoff";
await chatClient.SendAsync(betweenScenes);
var handoff = await WaitForPushAsync(playerName, betweenScenes, "handoff message");
var peerChat = new ChatClient(peer);
await peerChat.BindAsync(peerReply);
var transferred = new ChatHistory();
var recovered = new List<string>();
void DisplayTransferred(string _, string text) => recovered.Add(text);
transferred.Merge(peerReply.RecentMessages, DisplayTransferred, null);
var afterHandoff = await peerChat.ReadAsync(transferred.Sequence);
transferred.Merge(afterHandoff.Messages, DisplayTransferred, NoGap);
if (transferred.Sequence != handoff.RoomSequence || transferred.TryAdvance(handoff.RoomSequence) ||
    recovered.Count(text => text == betweenScenes) != 1 || afterHandoff.MemberCount != peerReply.Members.Count)
    throw new InvalidOperationException("The handoff did not reconcile room history and membership.");
Console.WriteLine("[E2E] Scene handoff recovered one message and membership without duplicate display.");

await gate.SetOpenAsync(false);
await WaitForPhaseAsync(ClientSessionPhase.Reconnecting, "client to enter reconnecting");
if (loginClient.IsConnected)
    throw new InvalidOperationException("The login wrapper reports a live connection during recovery.");

var offlineOne = messageText + " offline-1";
var offlineTwo = messageText + " offline-2";
await peerChat.SendAsync(offlineOne);
await peerChat.SendAsync(offlineTwo);

await gate.SetOpenAsync(true);
await WaitForPhaseAsync(ClientSessionPhase.Active, "client recovery");
if (!loginClient.IsConnected || loginClient.GameClient.Snapshot.SessionId != originalSessionId)
{
    throw new InvalidOperationException("Framework recovery did not preserve the original Game Session id.");
}

var replayedOne = await WaitForPushAsync(peerName, offlineOne, "first offline replay");
var replayedTwo = await WaitForPushAsync(peerName, offlineTwo, "second offline replay");
if (replayedOne.Text != offlineOne || replayedTwo.Text != offlineTwo)
{
    throw new InvalidOperationException("Reliable replay was not delivered in order.");
}

var postRecovery = messageText + " after-recovery";
await chatClient.SendAsync(postRecovery);
await WaitForPushAsync(playerName, postRecovery, "post-recovery push through held proxy");

if (rejected is not null && pushCounts.ContainsKey(playerName + "\n" + rejected))
    throw new InvalidOperationException("Rejected echo incorrectly entered live delivery or reliable replay.");

if (pushCounts.GetValueOrDefault(peerName + "\n" + offlineOne) != 1 ||
    pushCounts.GetValueOrDefault(peerName + "\n" + offlineTwo) != 1)
{
    throw new InvalidOperationException("Reliable replay delivered a duplicate offline message.");
}

Console.WriteLine("[E2E] SUCCESS: login, stable-session recovery, ordered reliable replay, and held proxy reuse verified.");

sealed class TestTransportGate
{
    private readonly object _gate = new();
    private readonly HashSet<GatedTransport> _active = new();
    private bool _open = true;

    public ITransport Wrap(ITransport inner) => new GatedTransport(this, inner);

    public async Task SetOpenAsync(bool open)
    {
        GatedTransport[] active;
        lock (_gate)
        {
            _open = open;
            active = open ? Array.Empty<GatedTransport>() : _active.ToArray();
        }

        foreach (var transport in active)
        {
            await transport.DisposeAsync();
        }
    }

    private bool TryActivate(GatedTransport transport)
    {
        lock (_gate)
        {
            if (!_open)
            {
                return false;
            }

            _active.Add(transport);
            return true;
        }
    }

    private void Remove(GatedTransport transport)
    {
        lock (_gate)
        {
            _active.Remove(transport);
        }
    }

    private sealed class GatedTransport : ITransport
    {
        private readonly TestTransportGate _owner;
        private readonly ITransport _inner;
        private int _disposed;

        public GatedTransport(TestTransportGate owner, ITransport inner)
        {
            _owner = owner;
            _inner = inner;
        }

        public bool IsConnected => Volatile.Read(ref _disposed) == 0 && _inner.IsConnected;

        public async ValueTask ConnectAsync(CancellationToken cancellationToken = default)
        {
            await _inner.ConnectAsync(cancellationToken);
            if (!_owner.TryActivate(this))
            {
                await DisposeAsync();
                throw new IOException("The E2E transport gate is closed.");
            }
        }

        public ValueTask SendFrameAsync(ReadOnlyMemory<byte> frame, CancellationToken cancellationToken = default) =>
            _inner.SendFrameAsync(frame, cancellationToken);

        public ValueTask<TransportFrame> ReceiveFrameAsync(CancellationToken cancellationToken = default) =>
            _inner.ReceiveFrameAsync(cancellationToken);

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            _owner.Remove(this);
            await _inner.DisposeAsync();
        }
    }
}
'@

    Set-Content -LiteralPath (Join-Path $harnessDir "Program.cs") -Value $programContent -Encoding UTF8
}

function Invoke-ClientFlow {
    param(
        [string]$Label,
        [string]$Text
    )

    $probe = @()
    if ($VerifyBackpressure -and $Label -eq "baseline") { $probe += $artifactsRoot }
    $clientOutput = & dotnet run --project $harnessProject --no-build -- $endpoint $PlayerName $Text $TimeoutSeconds @probe 2>&1
    $clientExitCode = $LASTEXITCODE
    Add-Content -LiteralPath $clientOut -Value ""
    Add-Content -LiteralPath $clientOut -Value "== $Label =="
    $clientOutput | Add-Content -LiteralPath $clientOut -Encoding UTF8
    Write-Host ($clientOutput -join [Environment]::NewLine)

    if ($clientExitCode -ne 0) {
        throw "Client harness failed during '$Label' (exit code $clientExitCode). See $clientOut"
    }
}

function Invoke-HotfixWatcherVerification {
    Write-Step "Verify hotfix watcher reloads changed ChatService"

    if (-not (Wait-FileContains -Path $serverOut -Text "Sending" -Seconds 5 -Process $serverProcess)) {
        throw "The baseline SendAsync log was not observed before hotfix watcher verification.`nServer log tail:`n$(Get-FileTail -Path $serverOut)"
    }

    $token = "LakonaHotfixWatcherE2E-$([Guid]::NewGuid().ToString("N"))"
    Set-ChatServiceWatcherLog -Token $token

    $reloadSignal = Join-Path (Split-Path -Parent $serverProject) "bin/Debug/net10.0/hotfix/reload.signal"
    $previousSignal = if (Test-Path -LiteralPath $reloadSignal) { Get-Content -LiteralPath $reloadSignal -Raw }
    Write-Step "Rebuild hotfix after changing ChatService"
    Invoke-Checked -FilePath "dotnet" -Arguments @("build", $hotfixProject, "--nologo", "--no-restore", "--no-dependencies", "-p:LakonaHotfixReload=true") -FailureMessage "Hotfix watcher rebuild failed"

    if ((Get-Content -LiteralPath $reloadSignal -Raw) -eq $previousSignal) {
        throw "Hotfix rebuild did not write reload.signal: $reloadSignal"
    }

    for ($attempt = 1; $attempt -le 10; $attempt++) {
        Invoke-ClientFlow -Label "hotfix watcher attempt $attempt" -Text "$MessageText hotfix watcher $attempt"
        if (Wait-FileContains -Path $serverOut -Text $token -Seconds 2 -Process $serverProcess) {
            Write-Host "Hotfix watcher reload observed with token $token" -ForegroundColor Green
            return
        }

        Start-Sleep -Seconds 1
    }

    throw "Hotfix watcher token '$token' was not observed after rebuilding hotfix and sending messages.`nServer log tail:`n$(Get-FileTail -Path $serverOut)"
}

try {
    Set-Location $repoRoot
    Assert-PortAvailable -HostName "127.0.0.1" -HostPort $Port
    Write-Host "Run directory: $artifactsRoot"
    Copy-ChatSample $sampleRoot $artifactsRoot
    if ($VerifyBackpressure) { Enable-ChatAdmissionProbe }

    $env:DOTNET_CLI_DO_NOT_USE_MSBUILD_SERVER = "1"

    Write-Step "Build Game.Godot.Chat server and hotfix"
    Invoke-Checked -FilePath "dotnet" -Arguments @("build", $hotfixProject, "--nologo") -FailureMessage "Hotfix build failed"

    Write-Step "Generate dedicated E2E client harness"
    Write-HarnessProject
    $harnessProject = Join-Path $harnessDir "Game.Godot.Chat.E2E.Client.csproj"

    Write-Step "Build E2E client harness"
    Invoke-Checked -FilePath "dotnet" -Arguments @("build", $harnessProject, "--nologo") -FailureMessage "Client harness build failed"

    Write-Step "Start server process"
    $env:Lakona__Endpoints__0__Host = "127.0.0.1"
    $env:Lakona__Endpoints__0__Port = [string]$Port
    $env:Lakona__Endpoints__0__Path = "/ws"
    $serverWindowOptions = if ($env:OS -eq "Windows_NT") { @{ WindowStyle = "Hidden" } } else { @{ NoNewWindow = $true } }
    $serverProcess = Start-Process -FilePath "dotnet" `
        -ArgumentList @("run", "--project", "`"$serverProject`"", "--no-build") `
        -PassThru `
        @serverWindowOptions `
        -RedirectStandardOutput $serverOut `
        -RedirectStandardError $serverErr

    if (-not (Wait-FileContains -Path $serverOut -Text "Lakona server started successfully" -Seconds $TimeoutSeconds -Process $serverProcess)) {
        $stderr = if (Test-Path -LiteralPath $serverErr) { Get-Content -Raw -LiteralPath $serverErr } else { "" }
        $stdout = if (Test-Path -LiteralPath $serverOut) { Get-Content -Raw -LiteralPath $serverOut } else { "" }
        throw "Server did not report readiness for $endpoint within $TimeoutSeconds seconds.`nSTDOUT:`n$stdout`nSTDERR:`n$stderr"
    }

    Write-Host "Server is listening at $endpoint" -ForegroundColor Green

    Write-Step "Run real client RPC flow"
    Invoke-ClientFlow -Label "baseline" -Text $MessageText
    if ($VerifyBackpressure -and !(Wait-FileContains -Path $serverOut -Text "Backpressure=1" -Seconds 5 -Process $serverProcess)) {
        throw "No Chat admission warning was recorded. See $serverOut"
    }

    if ($VerifyHotfixWatcher) {
        Invoke-HotfixWatcherVerification
    }

    $completed = $true
}
finally {
    if ($serverProcess -and !$serverProcess.HasExited) {
        Write-Host "Stopping server process $($serverProcess.Id)..." -ForegroundColor Yellow
        $serverProcess.Kill($true)
        if (!$serverProcess.WaitForExit(10000)) { throw "Server did not exit. See $artifactsRoot." }
    }

    if ($null -eq $previousPort) { Remove-Item Env:Lakona__Endpoints__0__Port -ErrorAction SilentlyContinue } else { $env:Lakona__Endpoints__0__Port = $previousPort }
    if ($null -eq $previousHost) { Remove-Item Env:Lakona__Endpoints__0__Host -ErrorAction SilentlyContinue } else { $env:Lakona__Endpoints__0__Host = $previousHost }
    if ($null -eq $previousPath) { Remove-Item Env:Lakona__Endpoints__0__Path -ErrorAction SilentlyContinue } else { $env:Lakona__Endpoints__0__Path = $previousPath }
    if ($null -eq $previousMsBuildServer) { Remove-Item Env:DOTNET_CLI_DO_NOT_USE_MSBUILD_SERVER -ErrorAction SilentlyContinue } else { $env:DOTNET_CLI_DO_NOT_USE_MSBUILD_SERVER = $previousMsBuildServer }

    if ($completed -and !$KeepArtifacts) {
        foreach ($folder in 'client-harness','Server','Shared','_artifacts') {
            $path = [IO.Path]::GetFullPath((Join-Path $artifactsRoot $folder))
            if ((Split-Path $path -Parent) -eq $artifactsRoot -and (Test-Path -LiteralPath $path)) {
                Remove-Item -LiteralPath $path -Recurse -Force
            }
        }
    }
}
Write-Step "Game.Godot.Chat E2E passed"
