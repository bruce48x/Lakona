#Requires -Version 7.0
<#
.SYNOPSIS
    Unified E2E validation for Lakona.Tool scaffolded projects.

.DESCRIPTION
    Builds this checkout's Tool and scaffolds a project. Builds its server
    and checks login and push with a temporary .NET client. Unity and Tuanjie
    require a compatible editor during scaffolding.

.PARAMETER Feed
    ProjectReference connects server and verifier to source after scaffolding.
    LocalFeed packs this checkout. NuGetOrg uses published dependencies.

.PARAMETER WorkDir
    Parent directory under the repository's .tmp. Each invocation creates its
    own child directory for reports, logs, package cache and scaffolds.

.PARAMETER SkipRuntime
    Only scaffold and build the server. Required for external Membership.

.PARAMETER Compose
    Build the server in Docker and use Compose for runtime. Requires a package feed.
#>

[CmdletBinding()]
param(
    [ValidateSet("ProjectReference", "LocalFeed", "NuGetOrg")]
    [string]$Feed = "ProjectReference",

    [ValidateSet("all", "unity", "tuanjie", "godot")]
    [string]$Engine = "godot",

    [ValidateSet("all", "tcp", "kcp", "websocket")]
    [string]$Transport = "websocket",

    [ValidateSet("all", "json", "memorypack")]
    [string]$Serializer = "memorypack",

    [ValidateSet("all", "memory", "postgres", "redis", "mysql")]
    [string]$MembershipProvider = "memory",

    [switch]$SkipRuntime,

    [switch]$Compose,

    [switch]$KeepScaffolds,

    [switch]$FindAvailablePort,

    [int]$Port = 20000,

    [string]$WorkDir = ".tmp/lakona-e2e"
)

$ErrorActionPreference = "Stop"
$runRuntime = -not $SkipRuntime

if ($Compose -and $Feed -eq "ProjectReference") {
    throw "Compose requires -Feed LocalFeed or NuGetOrg so the Docker build context is self-contained."
}

if ($runRuntime -and $MembershipProvider -ne "memory") {
    throw "Runtime verification currently supports -MembershipProvider memory only. Use -SkipRuntime to validate external-provider scaffolding and builds; provider runtime contracts run in Daily Validation."
}

# ═══════════════════════════════════════════════════════════════════════════════
# Helper Functions
# ═══════════════════════════════════════════════════════════════════════════════

function Write-Banner {
    param([string]$Text)

    Write-Host ""
    Write-Host ("=" * 72) -ForegroundColor Cyan
    Write-Host "  $Text" -ForegroundColor Cyan
    Write-Host ("=" * 72) -ForegroundColor Cyan
}

function Format-ReportCell {
    param([string]$Value)

    if ([string]::IsNullOrWhiteSpace($Value)) {
        return ""
    }

    return ($Value -replace "`r?`n", "<br>" -replace "\|", "\|")
}

function Invoke-LoggedNativeCommand {
    param(
        [string]$LogPath,
        [string]$FilePath,
        [string[]]$ArgumentList
    )

    $logDir = Split-Path -Parent $LogPath
    if (-not [string]::IsNullOrWhiteSpace($logDir)) {
        New-Item -ItemType Directory -Force -Path $logDir | Out-Null
    }

    $output = & $FilePath @ArgumentList 2>&1
    $exitCode = $LASTEXITCODE
    $text = ($output | Out-String).TrimEnd()
    Set-Content -LiteralPath $LogPath -Value $text -Encoding UTF8

    if (-not [string]::IsNullOrWhiteSpace($text)) {
        Write-Host $text
    }

    $lines = $text -split "`r?`n"
    $tail = ($lines | Select-Object -Last 40) -join "`n"

    return [pscustomobject]@{
        ExitCode = $exitCode
        Output = $text
        Tail = $tail
        LogPath = $LogPath
    }
}

function New-RunDirectory([string]$RepoRoot, [string]$WorkDir) {
    $temp = Join-Path $RepoRoot ".tmp"
    $parent = [IO.Path]::GetFullPath($WorkDir, $RepoRoot)
    $relative = [IO.Path]::GetRelativePath($temp, $parent)
    if ([IO.Path]::IsPathRooted($relative) -or $relative -match '^\.\.([\\/]|$)') {
        throw "WorkDir must be under $temp."
    }
    for ($dir = [IO.DirectoryInfo]::new($parent); $dir.FullName -ne $RepoRoot; $dir = $dir.Parent) {
        if ($dir.Exists -and ($dir.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
            throw "WorkDir cannot traverse a link: $dir"
        }
    }
    $path = Join-Path $parent ([IO.Path]::GetRandomFileName())
    return (New-Item -ItemType Directory -Path $path).FullName
}

function Get-TransportPackageName {
    param([string]$Value)

    switch ($Value.ToLowerInvariant()) {
        "tcp" { "Lakona.Rpc.Transport.Tcp" }
        "kcp" { "Lakona.Rpc.Transport.Kcp" }
        "websocket" { "Lakona.Rpc.Transport.WebSocket" }
        default { throw "Unsupported transport: $Value" }
    }
}

function Get-SerializerPackageName {
    param([string]$Value)

    switch ($Value.ToLowerInvariant()) {
        "json" { "Lakona.Rpc.Serializer.Json" }
        "memorypack" { "Lakona.Rpc.Serializer.MemoryPack" }
        default { throw "Unsupported serializer: $Value" }
    }
}

function Get-TransportUsing {
    param([string]$Value)

    switch ($Value.ToLowerInvariant()) {
        "tcp" { "using Lakona.Rpc.Transport.Tcp;" }
        "kcp" { "using Lakona.Rpc.Transport.Kcp;" }
        "websocket" { "using Lakona.Rpc.Transport.WebSocket;" }
        default { throw "Unsupported transport: $Value" }
    }
}

function Get-SerializerUsing {
    param([string]$Value)

    switch ($Value.ToLowerInvariant()) {
        "json" { "using Lakona.Rpc.Serializer.Json;" }
        "memorypack" { "using Lakona.Rpc.Serializer.MemoryPack;" }
        default { throw "Unsupported serializer: $Value" }
    }
}

function Get-TransportConstructor {
    param(
        [string]$Value,
        [int]$Port
    )

    switch ($Value.ToLowerInvariant()) {
        "tcp" { "new TcpTransport(`"127.0.0.1`", $Port)" }
        "kcp" { "new KcpTransport(`"127.0.0.1`", $Port)" }
        "websocket" { "new WsTransport(`"ws://127.0.0.1:$Port/ws`")" }
        default { throw "Unsupported transport: $Value" }
    }
}

function Get-SerializerConstructor {
    param([string]$Value)

    switch ($Value.ToLowerInvariant()) {
        "json" { "new JsonRpcSerializer()" }
        "memorypack" { "new MemoryPackRpcSerializer()" }
        default { throw "Unsupported serializer: $Value" }
    }
}

function Initialize-UnityPackageCache([string]$FeedDir, [string]$PackageCache) {
    # Tool restores before the scaffold exists, using its own NuGet.Config.
    # PackageDownload seeds only the local archives, leaving dependency
    # resolution and editor import to the real generator.
    $project = Join-Path (Split-Path $FeedDir) 'Seed.csproj'
    $downloads = foreach ($file in Get-ChildItem -LiteralPath $FeedDir -Filter '*.nupkg' -File) {
        if ($file.BaseName -notmatch '^(Lakona\..+?)\.(\d+\.\d+\.\d+.*)$') {
            throw "Unexpected package name: $file"
        }
        "    <PackageDownload Include=`"$($Matches[1])`" Version=`"[$($Matches[2])]`" />"
    }
    @"
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup><TargetFramework>net10.0</TargetFramework><NuGetAudit>false</NuGetAudit></PropertyGroup>
  <ItemGroup>
$($downloads -join "`n")
  </ItemGroup>
</Project>
"@ | Set-Content -LiteralPath $project
    dotnet restore $project --source $FeedDir --packages $PackageCache --verbosity quiet
    if ($LASTEXITCODE) { throw "Could not seed local Unity packages from $FeedDir." }
}

function Assert-UnityPackageCache([string]$ProjectDir, [string]$FeedDir, [string]$PackageCache) {
    [xml]$manifest = Get-Content -LiteralPath (Join-Path $ProjectDir 'Client/Assets/packages.config') -Raw
    $packages = @($manifest.packages.package | Where-Object { $_.id -like 'Lakona.*' })
    if (!$packages.Count) { throw 'Unity manifest contains no Lakona packages.' }
    foreach ($package in $packages) {
        $file = "$($package.id).$($package.version).nupkg"
        $local = Join-Path $FeedDir $file
        $cached = Join-Path $PackageCache "$($package.id)/$($package.version)/$file".ToLowerInvariant()
        if (!(Test-Path -LiteralPath $local -PathType Leaf) -or !(Test-Path -LiteralPath $cached -PathType Leaf) -or
            (Get-FileHash -LiteralPath $local).Hash -ne (Get-FileHash -LiteralPath $cached).Hash) {
            throw "Unity dependency $file does not match this run's local feed."
        }
    }
    Write-Host "  Verified $($packages.Count) local Unity package hashes."
}

function Get-ClientPackageVersion {
    param(
        [string]$ProjectDir,
        [Parameter(Mandatory)]
        [ValidateSet("godot", "unity", "tuanjie")]
        [string]$Engine,
        [string]$PackageId
    )

    $isSdk = $Engine -eq "godot"
    $relativePath = if ($isSdk) { "Client/Client.csproj" } else { "Client/Assets/packages.config" }
    $manifestPath = Join-Path $ProjectDir $relativePath
    if (-not (Test-Path -LiteralPath $manifestPath -PathType Leaf)) {
        throw "Client dependency file missing for package '$PackageId': $manifestPath"
    }
    [xml]$xml = Get-Content -LiteralPath $manifestPath -Raw
    # Match the actual client manifest, with or without an XML namespace. Do not
    # evaluate MSBuild properties or fall back to server/repository/latest versions.
    $xpath = if ($isSdk) {
        "/*[local-name()='Project']/*[local-name()='ItemGroup']/*[local-name()='PackageReference']"
    } else {
        "/*[local-name()='packages']/*[local-name()='package']"
    }
    $idAttribute = if ($isSdk) { "Include" } else { "id" }
    $versionAttribute = if ($isSdk) { "Version" } else { "version" }
    $references = @($xml.SelectNodes($xpath) | Where-Object { $_.GetAttribute($idAttribute) -ieq $PackageId })
    if ($references.Count -eq 0) {
        throw "Client package '$PackageId' missing from $manifestPath"
    }

    $versions = @(foreach ($reference in $references) {
        $values = @(
            if ($reference.HasAttribute($versionAttribute)) { $reference.GetAttribute($versionAttribute) }
            if ($isSdk) {
                foreach ($node in $reference.SelectNodes("*[local-name()='Version']")) { $node.InnerText }
            }
        )
        if ($values.Count -eq 0) {
            throw "Client package '$PackageId' has no version in $manifestPath"
        }
        foreach ($value in $values) {
            if ([string]::IsNullOrWhiteSpace($value)) {
                throw "Client package '$PackageId' has an empty version in $manifestPath"
            }
            $literal = $value.Trim()
            if ($literal -match '\$\(|[*\[\](),\s]') {
                throw "Client package '$PackageId' needs a literal version in $manifestPath; found '$literal'"
            }
            $literal
        }
    })
    $versions = @($versions | Sort-Object -Unique)
    if ($versions.Count -ne 1) {
        throw "Client package '$PackageId' has conflicting versions in ${manifestPath}: $($versions -join ', ')"
    }
    return $versions[0]
}

function Write-NuGetConfig {
    param(
        [string]$Path,
        [string]$FeedDir
    )

    $escapedFeed = if ($FeedDir) {
        [System.Security.SecurityElement]::Escape($FeedDir)
    } else {
        ""
    }

    $lines = @('<?xml version="1.0" encoding="utf-8"?>')
    $lines += '<configuration>'
    $lines += '  <packageSources>'
    $lines += '    <clear />'

    if ($FeedDir) {
        $lines += "    <add key=`"local-lakona`" value=`"$escapedFeed`" />"
    }

    $lines += '    <add key="nuget.org" value="https://api.nuget.org/v3/index.json" />'
    $lines += '  </packageSources>'
    if ($FeedDir) {
        $lines += '  <packageSourceMapping>'
        $lines += '    <clear />'
        $lines += '    <packageSource key="local-lakona"><package pattern="Lakona.*" /></packageSource>'
        $lines += '    <packageSource key="nuget.org"><package pattern="*" /></packageSource>'
        $lines += '  </packageSourceMapping>'
    }
    $lines += '</configuration>'

    $lines -join "`n" | Set-Content -LiteralPath $Path -Encoding UTF8
}

function Set-GeneratedServerPort {
    param(
        [string]$ProjectDir,
        [int]$Port,
        [int]$ClusterPort = ($Port + 1000),
        [int]$ManagementPort = ($Port + 2000)
    )

    $appSettings = Join-Path $ProjectDir "Server/App/appsettings.json"
    if (-not (Test-Path $appSettings)) {
        return
    }

    $config = Get-Content -LiteralPath $appSettings -Raw | ConvertFrom-Json
    $endpoints = @($config.Lakona.Endpoints)
    if ($endpoints.Count -eq 0) {
        throw "Generated server configuration has no Lakona:Endpoints entry: $appSettings"
    }

    foreach ($endpoint in $endpoints) {
        $endpoint.Port = $Port
    }

    if ($null -eq $config.Lakona.Cluster) {
        $config.Lakona | Add-Member -NotePropertyName "Cluster" -NotePropertyValue ([pscustomobject]@{})
    }

    $config.Lakona.Cluster | Add-Member `
        -NotePropertyName "Endpoint" `
        -NotePropertyValue "tcp://127.0.0.1:$ClusterPort" `
        -Force

    $config.Lakona.Management.Http | Add-Member `
        -NotePropertyName "Port" `
        -NotePropertyValue $ManagementPort `
        -Force

    $config | ConvertTo-Json -Depth 100 | Set-Content -LiteralPath $appSettings -Encoding UTF8
}

function Test-PortAvailable {
    param([int]$Port)

    $tcpSocket = $null
    $udpSocket = $null

    try {
        $endpoint = [System.Net.IPEndPoint]::new(
            [System.Net.IPAddress]::Loopback,
            $Port)

        $tcpSocket = [System.Net.Sockets.Socket]::new(
            [System.Net.Sockets.AddressFamily]::InterNetwork,
            [System.Net.Sockets.SocketType]::Stream,
            [System.Net.Sockets.ProtocolType]::Tcp)
        $tcpSocket.ExclusiveAddressUse = $true
        $tcpSocket.Bind($endpoint)

        $udpSocket = [System.Net.Sockets.Socket]::new(
            [System.Net.Sockets.AddressFamily]::InterNetwork,
            [System.Net.Sockets.SocketType]::Dgram,
            [System.Net.Sockets.ProtocolType]::Udp)
        $udpSocket.ExclusiveAddressUse = $true
        $udpSocket.Bind($endpoint)

        return $true
    } catch [System.Net.Sockets.SocketException] {
        return $false
    } finally {
        if ($tcpSocket) {
            $tcpSocket.Dispose()
        }

        if ($udpSocket) {
            $udpSocket.Dispose()
        }
    }
}

function Find-AvailablePortBase {
    param(
        [int]$PreferredPort,
        [int]$CaseCount
    )

    $highestBase = 65535 - 2000 - $CaseCount + 1
    if ($PreferredPort -lt 1 -or $PreferredPort -gt $highestBase) {
        throw "The preferred port $PreferredPort cannot provide $CaseCount consecutive business, cluster, and management ports in the valid range 1-65535."
    }

    for ($candidate = $PreferredPort; $candidate -le $highestBase; $candidate++) {
        $available = $true
        for ($offset = 0; $offset -lt $CaseCount -and $available; $offset++) {
            foreach ($portOffset in @(0, 1000, 2000)) {
                if (-not (Test-PortAvailable ($candidate + $offset + $portOffset))) {
                    $available = $false
                    break
                }
            }
        }

        if ($available) {
            return $candidate
        }
    }

    throw "Could not find $CaseCount consecutive free business, cluster, and management port sets starting at $PreferredPort."
}

function Stop-ProcessTree {
    param([System.Diagnostics.Process]$Process)

    if ($null -eq $Process -or $Process.HasExited) {
        return
    }

    try {
        $Process.Kill($true)
        $Process.WaitForExit(5000) | Out-Null
    } catch {
        Stop-Process -Id $Process.Id -Force -ErrorAction SilentlyContinue
    }
}

# ═══════════════════════════════════════════════════════════════════════════════
# E2E Client Generation
# ═══════════════════════════════════════════════════════════════════════════════

function New-E2EClient {
    param(
        [string]$ProjectDir,
        [Parameter(Mandatory)]
        [ValidateSet("godot", "unity", "tuanjie")]
        [string]$Engine,
        [string]$Transport,
        [string]$Serializer,
        [int]$Port,
        [string]$Feed,
        [string]$FeedDir,
        [string]$RepoRoot
    )

    $e2eDir = Join-Path $ProjectDir "E2EVerification"
    New-Item -ItemType Directory -Force -Path $e2eDir | Out-Null

    $sharedProj = (Resolve-Path (Join-Path $ProjectDir "Shared/Shared.csproj")).Path
    $transportPkg = Get-TransportPackageName $Transport
    $serializerPkg = Get-SerializerPackageName $Serializer

    # Build the csproj based on feed mode
    $csprojContent = @"
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <TargetFramework>net10.0</TargetFramework>
    <ImplicitUsings>enable</ImplicitUsings>
    <Nullable>enable</Nullable>
  </PropertyGroup>
"@

    if ($Feed -eq "ProjectReference") {
        # ProjectReference mode must model compiler wiring that package mode
        # receives from Lakona.Rpc.Core's buildTransitive assets.
        $csprojContent += @"

  <ItemGroup>
    <ProjectReference Include="$RepoRoot\src\Lakona.Game.Client\Lakona.Game.Client.csproj" />
    <ProjectReference Include="$RepoRoot\src\$transportPkg\$transportPkg.csproj" />
    <ProjectReference Include="$RepoRoot\src\$serializerPkg\$serializerPkg.csproj" />
    <ProjectReference Include="$RepoRoot\src\Lakona.Rpc.Analyzers\Lakona.Rpc.Analyzers.csproj"
                      OutputItemType="Analyzer" ReferenceOutputAssembly="false" />
    <ProjectReference Include="$sharedProj" />
  </ItemGroup>
"@
    } else {
        # Both package modes must honor the versions emitted by the Tool.
        $gameClientVersion = Get-ClientPackageVersion $ProjectDir $Engine "Lakona.Game.Client"
        $transportVersion = Get-ClientPackageVersion $ProjectDir $Engine $transportPkg
        $serializerVersion = Get-ClientPackageVersion $ProjectDir $Engine $serializerPkg

        $csprojContent += @"

  <ItemGroup>
    <PackageReference Include="$transportPkg" Version="$transportVersion" />
    <PackageReference Include="$serializerPkg" Version="$serializerVersion" />
    <PackageReference Include="Lakona.Game.Client" Version="$gameClientVersion" />
    <ProjectReference Include="$sharedProj" />
  </ItemGroup>
"@
    }

    $csprojContent += @"
</Project>
"@

    Set-Content -LiteralPath (Join-Path $e2eDir "E2EVerification.csproj") -Value $csprojContent -Encoding UTF8

    # Write NuGet.config for package-based modes
    if ($Feed -ne "ProjectReference") {
        $source = if ($Feed -eq "LocalFeed") { $FeedDir }
        Write-NuGetConfig -Path (Join-Path $e2eDir "NuGet.config") -FeedDir $source
    }

    # Generate Program.cs (same LakonaGameClient approach for all modes)
    $transportUsing = Get-TransportUsing $Transport
    $serializerUsing = Get-SerializerUsing $Serializer
    $transportCtor = Get-TransportConstructor $Transport $Port
    $serializerCtor = Get-SerializerConstructor $Serializer

    $program = @"
using Client.Generated;
using Shared.Contracts.Game;
using Lakona.Game.Client;
$transportUsing
$serializerUsing

try
{
    var transport = $transportCtor;
    var serializer = $serializerCtor;
    var options = new LakonaGameClientOptions(transport, serializer);
    var callbacks = new E2ECallbacks();
    await using var client = new LakonaGameClient(options, callbacks);

    Console.WriteLine("[E2E] Connecting to server...");
    await client.ConnectAsync();
    Console.WriteLine("[E2E] Connected.");

    var reply = await client.Api.Shared.Game.LoginAsync(
        new LoginRequest { PlayerName = "E2ETest" });
    var pushedWorld = await callbacks.WaitForWorldAsync(TimeSpan.FromSeconds(3));

    Console.WriteLine("[E2E] Success={0}, PlayerId={1}, LoginTick={2}, PushTick={3}", reply.Success, reply.PlayerId, reply.World.Tick, pushedWorld.Tick);
    if (reply.Success && reply.PlayerId > 0 &&
        reply.World.Players.Exists(player => player.PlayerId == reply.PlayerId && player.Name == "E2ETest") &&
        pushedWorld.Tick > reply.World.Tick)
    {
        Console.WriteLine("[E2E] SUCCESS");
        return;
    }

    Console.Error.WriteLine("[E2E] FAIL: Unexpected login response.");
    Environment.Exit(1);
}
catch (Exception ex)
{
    Console.Error.WriteLine("[E2E] FAIL: {0}", ex);
    Environment.Exit(1);
}

internal sealed class E2ECallbacks : IGameCallback
{
    private readonly TaskCompletionSource<WorldSnapshot> _world = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public void OnWorldUpdated(WorldSnapshot snapshot)
    {
        _world.TrySetResult(snapshot);
    }

    public Task<WorldSnapshot> WaitForWorldAsync(TimeSpan timeout) => _world.Task.WaitAsync(timeout);
}
"@

    Set-Content -LiteralPath (Join-Path $e2eDir "Program.cs") -Value $program -Encoding UTF8
    return $e2eDir
}

# ═══════════════════════════════════════════════════════════════════════════════
# Server Dependency Patching (ProjectReference mode)
# ═══════════════════════════════════════════════════════════════════════════════

function Patch-ServerDependencies {
    param(
        [string]$ProjectDir,
        [string]$RepoRoot
    )

    # Patch the shared contract project and all server projects that may
    # reference Lakona packages.
    $projectFiles = @(
        Get-Item -LiteralPath (Join-Path $ProjectDir "Shared/Shared.csproj")
        Get-ChildItem -Path (Join-Path $ProjectDir "Server") -Recurse -Filter "*.csproj"
    )

    foreach ($csprojPath in $projectFiles) {
        $content = Get-Content $csprojPath -Raw -Encoding UTF8
        $modified = $false

        # Single pass: match all Lakona.* PackageReference elements,
        # both self-closing and those with child elements.
        $pattern = '(?s)<PackageReference\s+Include="(Lakona\.[^"]+)"\s+Version="[^"]*".*?(?:/>|</PackageReference>)'

        $matches = [regex]::Matches($content, $pattern)
        $replacements = @()
        foreach ($match in $matches) {
            $packageId = $match.Groups[1].Value
            $projectPath = Join-Path $RepoRoot "src/$packageId/$packageId.csproj"
            if (Test-Path $projectPath) {
                $replacements += [PSCustomObject]@{
                    Index = $match.Index
                    Length = $match.Length
                    OldValue = $match.Value
                    PackageId = $packageId
                }
            }
        }

        # Sort by index descending so we can replace without invalidating positions
        $replacements = $replacements | Sort-Object Index -Descending

        foreach ($r in $replacements) {
            $projectPath = Join-Path $RepoRoot "src/$($r.PackageId)/$($r.PackageId).csproj"
            $replacement = '<ProjectReference Include="' + $projectPath + '" />'
            $content = $content.Substring(0, $r.Index) + $replacement + $content.Substring($r.Index + $r.Length)
            $modified = $true
            Write-Host "    $($r.PackageId) -> ProjectReference" -ForegroundColor DarkGray
        }

        # Analyzer ProjectReferences do not flow transitively. Package mode gets
        # the RPC analyzer from Lakona.Rpc.Core, while source mode must attach
        # the internal analyzer project directly to projects that generate RPC.
        if ($content.Contains("<LakonaProjectRole>ServerApp</LakonaProjectRole>") -and
            -not $content.Contains("Lakona.Rpc.Analyzers.csproj")) {
            $analyzerProjectPath = Join-Path $RepoRoot "src/Lakona.Rpc.Analyzers/Lakona.Rpc.Analyzers.csproj"
            $analyzerReference = @"

  <ItemGroup>
    <ProjectReference Include="$analyzerProjectPath" OutputItemType="Analyzer" ReferenceOutputAssembly="false" />
  </ItemGroup>
"@
            $content = $content.Replace("</Project>", "$analyzerReference`n</Project>")
            $modified = $true
            Write-Host "    Lakona.Rpc.Analyzers -> ProjectReference (analyzer)" -ForegroundColor DarkGray
        }

        # Package mode gets the Hotfix generator from Lakona.Game.Server.
        # ProjectReference mode must
        # attach the internal compiler project directly.
        if ($content.Contains("<LakonaProjectRole>") -and
            -not $content.Contains("Lakona.Game.Server.Hotfix.Generators.csproj")) {
            $hotfixAnalyzerProjectPath = Join-Path $RepoRoot "src/Lakona.Game.Server.Hotfix.Generators/Lakona.Game.Server.Hotfix.Generators.csproj"
            $hotfixAnalyzerReference = @"

  <ItemGroup>
    <ProjectReference Include="$hotfixAnalyzerProjectPath" OutputItemType="Analyzer" ReferenceOutputAssembly="false" />
  </ItemGroup>
"@
            $content = $content.Replace("</Project>", "$hotfixAnalyzerReference`n</Project>")
            $modified = $true
            Write-Host "    Lakona.Game.Server.Hotfix.Generators -> ProjectReference (analyzer)" -ForegroundColor DarkGray
        }

        # buildTransitive assets do not flow through ProjectReference. Mirror
        # only the compiler-property wiring required by this source-mode
        # adapter, while generated package-mode projects stay free of it.
        $compilerVisibleProperties = @(
            "LakonaProjectRole"
        ) | Where-Object {
            $content.Contains("<$_>") -and
            -not $content.Contains("<CompilerVisibleProperty Include=`"$_`" />")
        }

        if ($compilerVisibleProperties.Count -gt 0) {
            $compilerVisibleItems = ($compilerVisibleProperties | ForEach-Object {
                "    <CompilerVisibleProperty Include=`"$_`" />"
            }) -join "`n"
            $compilerVisibleGroup = @"

  <ItemGroup>
$compilerVisibleItems
  </ItemGroup>
"@
            $content = $content.Replace("</Project>", "$compilerVisibleGroup`n</Project>")
            $modified = $true
            Write-Host "    CompilerVisibleProperty wiring -> source-mode adapter" -ForegroundColor DarkGray
        }

        if ($modified) {
            Set-Content -Path $csprojPath -Value $content -Encoding UTF8 -NoNewline
        }
    }

    Write-Host "  Patched shared and server csproj files for ProjectReference mode" -ForegroundColor DarkGray
}

# ═══════════════════════════════════════════════════════════════════════════════
# Main
# ═══════════════════════════════════════════════════════════════════════════════

$repoRoot = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
Set-Location $repoRoot

$workRoot = New-RunDirectory $repoRoot $WorkDir
Write-Host "Run directory: $workRoot"
$feedDir = Join-Path $workRoot "feed"
$packageCache = Join-Path $workRoot "packages"
$scaffoldRoot = Join-Path $workRoot "scaffolds"
$scaffoldRootRelative = [IO.Path]::GetRelativePath($repoRoot, $scaffoldRoot)
$logRoot = Join-Path $workRoot "logs"
$reportPath = Join-Path $workRoot "report.md"
$summaryPath = Join-Path $workRoot "summary.json"
New-Item -ItemType Directory -Path $scaffoldRoot, $logRoot | Out-Null

$env:DOTNET_CLI_DO_NOT_USE_MSBUILD_SERVER = "1"

$godotNupkgsPath = Join-Path $repoRoot "scripts/game/ci/mock-godot-nupkgs"
if (Test-Path $godotNupkgsPath) {
    $env:LAKONA_RPC_GODOT_NUPKGS = (Resolve-Path $godotNupkgsPath).Path
}

$engines = if ($Engine -eq "all") { @("unity", "tuanjie", "godot") } else { @($Engine) }
$transports = if ($Transport -eq "all") { @("tcp", "kcp", "websocket") } else { @($Transport) }
$serializers = if ($Serializer -eq "all") { @("json", "memorypack") } else { @($Serializer) }
$membershipProviders = if ($MembershipProvider -eq "all") { @("memory", "postgres", "redis", "mysql") } else { @($MembershipProvider) }
$total = $engines.Count * $transports.Count * $serializers.Count * $membershipProviders.Count

if ($FindAvailablePort) {
    $selectedPort = Find-AvailablePortBase -PreferredPort $Port -CaseCount $total
    if ($selectedPort -ne $Port) {
        Write-Host "Preferred port range starting at $Port is occupied; using $selectedPort instead." -ForegroundColor DarkYellow
        $Port = $selectedPort
    }
}

# ═══════════════════════════════════════════════════════════════════════════════
# Step 1: Pack local packages (LocalFeed mode only)
# ═══════════════════════════════════════════════════════════════════════════════

if ($Feed -eq "LocalFeed") {
    Write-Banner "[$Feed] Packing local Lakona packages"
    New-Item -ItemType Directory -Path $feedDir | Out-Null

    $packageProjects = Get-ChildItem -Path (Join-Path $repoRoot "src") -Recurse -Filter "Lakona.*.csproj" |
        Where-Object {
            [xml] $candidateProjectXml = Get-Content -LiteralPath $_.FullName -Raw
            $isPackable = @($candidateProjectXml.Project.PropertyGroup.IsPackable) | Select-Object -Last 1
            if ($null -eq $isPackable) {
                return $true
            }

            -not [string]::Equals(
                ([string] $isPackable).Trim(),
                "false",
                [System.StringComparison]::OrdinalIgnoreCase)
        } |
        Sort-Object FullName

    $packageInputProjects = @(
        foreach ($packageProject in $packageProjects) {
            [xml] $packageProjectXml = Get-Content -LiteralPath $packageProject.FullName -Raw
            foreach ($packageInput in $packageProjectXml.SelectNodes("/Project/ItemGroup/PackageInputProject")) {
                $include = ([string] $packageInput.Include).Trim()
                if ([string]::IsNullOrWhiteSpace($include)) {
                    continue
                }

                $inputPath = [System.IO.Path]::GetFullPath(
                    (Join-Path $packageProject.DirectoryName $include))
                if (-not (Test-Path -LiteralPath $inputPath -PathType Leaf)) {
                    throw "Package input project is missing: $inputPath"
                }

                Get-Item -LiteralPath $inputPath
            }
        }
    )
    $buildProjects = @($packageProjects) + $packageInputProjects |
        Sort-Object FullName -Unique

    $packSolution = Join-Path $workRoot "Lakona.LocalFeed.slnx"
    $solutionLines = [System.Collections.Generic.List[string]]::new()
    $solutionLines.Add("<Solution>")
    foreach ($project in $buildProjects) {
        $relativeProjectPath = [System.IO.Path]::GetRelativePath(
            $workRoot,
            $project.FullName).Replace("\", "/")
        $escapedProjectPath = [System.Security.SecurityElement]::Escape($relativeProjectPath)
        $solutionLines.Add("  <Project Path=`"$escapedProjectPath`" />")
    }
    $solutionLines.Add("</Solution>")
    $solutionLines | Set-Content -LiteralPath $packSolution -Encoding UTF8

    Write-Host "  Building $($buildProjects.Count) projects ($($packageProjects.Count) packages plus $($packageInputProjects.Count) package inputs) in one Release graph..." -ForegroundColor DarkGray
    dotnet build $packSolution -c Release --nologo -v q
    if ($LASTEXITCODE -ne 0) {
        throw "dotnet build failed for $packSolution."
    }

    Write-Host "  Packing $($packageProjects.Count) projects from the completed Release graph..." -ForegroundColor DarkGray
    dotnet pack $packSolution -c Release -o $feedDir --no-build --no-restore --nologo -v q
    if ($LASTEXITCODE -ne 0) {
        throw "dotnet pack failed for $packSolution."
    }

    $packages = @(Get-ChildItem -Path $feedDir -Filter "*.nupkg" -File |
        Where-Object { -not $_.Name.EndsWith(".snupkg", [System.StringComparison]::OrdinalIgnoreCase) })
    if ($packages.Count -ne $packageProjects.Count) {
        throw "Expected $($packageProjects.Count) local packages but found $($packages.Count) in $feedDir."
    }
}

# ═══════════════════════════════════════════════════════════════════════════════
# Step 2: Build Lakona.Tool
# ═══════════════════════════════════════════════════════════════════════════════

Write-Banner "[$Feed] Building Lakona.Tool"
dotnet build (Join-Path $repoRoot "src/Lakona.Tool/Lakona.Tool.csproj") --nologo -v q
if ($LASTEXITCODE -ne 0) {
    throw "Lakona.Tool build failed."
}

# Only generated projects use this fresh cache. Keep the checkout's build
# outputs independent of disposable E2E directories.
if ($Feed -ne "ProjectReference") {
    $env:NUGET_PACKAGES = $packageCache
    if ($Feed -eq "LocalFeed" -and $Engine -ne "godot") {
        Initialize-UnityPackageCache $feedDir $packageCache
    }
}

# ═══════════════════════════════════════════════════════════════════════════════
# Step 3: Test matrix
# ═══════════════════════════════════════════════════════════════════════════════

$results = New-Object System.Collections.Generic.List[object]
$index = 0

$lastCasePort = $Port + $total - 1
$lastClusterPort = $lastCasePort + 1000
$lastManagementPort = $lastCasePort + 2000
if ($Port -lt 1 -or $lastManagementPort -gt 65535) {
    throw "The base port $Port cannot provide $total consecutive business, cluster, and management ports in the valid range 1-65535."
}

foreach ($engineValue in $engines) {
    foreach ($transportValue in $transports) {
        foreach ($serializerValue in $serializers) {
          foreach ($membershipProviderValue in $membershipProviders) {
            $index++
            $casePort = $Port + $index - 1
            $clusterPort = $casePort + 1000
            $managementPort = $casePort + 2000
            $modeLabel = $Feed.Substring(0,1).ToUpperInvariant() + $Feed.Substring(1).ToLowerInvariant()
            $projectName = "E2E_${modeLabel}_${engineValue}_${transportValue}_${serializerValue}_${membershipProviderValue}" -replace "[^A-Za-z0-9_]", "_"
            $projectDir = Join-Path $scaffoldRoot $projectName
            $label = "[$index/$total] $Feed / $engineValue / $transportValue / $serializerValue / $membershipProviderValue"

            Write-Banner $label

            $result = [ordered]@{
                Engine = $engineValue
                Transport = $transportValue
                Serializer = $serializerValue
                MembershipProvider = $membershipProviderValue
                Feed = $Feed
                ServerHost = if ($Compose) { "Compose" } else { "Process" }
                Port = $casePort
                Scaffold = "FAIL"
                Build = "NOT RUN"
                Runtime = if ($runRuntime) { "NOT RUN" } else { "SKIP" }
                ProjectDir = $projectDir
                Error = ""
                ErrorDetail = ""
                LogPath = ""
            }

            $serverProc = $null
            $composeArgs = $null
            $composeStarted = $false

            try {
                $caseLogPrefix = Join-Path $logRoot $projectName

                # ── 3a. Scaffold ────────────────────────────────────────
                Write-Host "  Scaffolding..." -ForegroundColor Yellow
                $scaffoldResult = $null
                $scaffoldAttempt = 0
                $scaffoldMaxAttempts = 3
                do {
                    $scaffoldAttempt++
                    if ($scaffoldAttempt -gt 1) {
                        Write-Host "  Retry $scaffoldAttempt/$scaffoldMaxAttempts after file-lock delay..." -ForegroundColor DarkYellow
                        Start-Sleep -Seconds 3
                    }
                    $scaffoldResult = Invoke-LoggedNativeCommand `
                        -LogPath "$caseLogPrefix.scaffold.log" `
                        -FilePath "dotnet" `
                        -ArgumentList @(
                            "run",
                            "--project", (Join-Path $repoRoot "src/Lakona.Tool"),
                            "--no-build",
                            "--",
                            "new",
                            "--name", $projectName,
                            "--client-engine", $engineValue,
                            "--transport", $transportValue,
                            "--serializer", $serializerValue,
                            "--membership-provider", $membershipProviderValue,
                            "--nugetforunity-source", "embedded",
                            "--deploy-profile", $(if ($Compose) { "compose" } else { "none" }),
                            "--output", $scaffoldRootRelative)
                } while ($scaffoldResult.ExitCode -ne 0 -and $scaffoldAttempt -lt $scaffoldMaxAttempts -and
                    $scaffoldResult.Output -match 'being used by another process|sharing violation|由另一进程使用')

                if ($scaffoldResult.ExitCode -ne 0) {
                    $result.Error = "Scaffold failed."
                    $result.ErrorDetail = $scaffoldResult.Tail
                    $result.LogPath = $scaffoldResult.LogPath
                    continue
                }
                if ($Feed -eq "LocalFeed" -and $engineValue -ne "godot") {
                    Assert-UnityPackageCache $projectDir $feedDir $packageCache
                }
                $result.Scaffold = "PASS"
                $result.Build = "FAIL"
                Write-Host "  Scaffold: OK" -ForegroundColor Green

                # ── 3b. Resolve dependencies ────────────────────────────
                switch ($Feed) {
                    "ProjectReference" {
                        Patch-ServerDependencies -ProjectDir $projectDir `
                            -RepoRoot $repoRoot
                    }
                    "LocalFeed" {
                        $serverFeed = $feedDir
                        if ($Compose) {
                            # A relative source works both on the host and inside /src.
                            Copy-Item -LiteralPath $feedDir -Destination (Join-Path $projectDir ".e2e-feed") -Recurse
                            $serverFeed = ".e2e-feed"
                        }
                        Write-NuGetConfig -Path (Join-Path $projectDir "NuGet.config") `
                            -FeedDir $serverFeed
                        Write-Host "  NuGet.config written for local feed" -ForegroundColor DarkGray
                    }
                    "NuGetOrg" {
                        Write-NuGetConfig -Path (Join-Path $projectDir "NuGet.config")
                        Write-Host "  Using nuget.org packages (no local feed)" -ForegroundColor DarkGray
                    }
                }

                if ($Compose) {
                    $composeEnv = Join-Path $projectDir ".env.e2e"
                    Set-Content -LiteralPath $composeEnv -Value "LAKONA_CLIENT_PORT=$casePort"
                    $composeName = "lakona-e2e-$([Guid]::NewGuid().ToString('N').Substring(0, 12))"
                    $composeArgs = @("compose", "--project-name", $composeName, "--env-file", $composeEnv,
                        "-f", (Join-Path $projectDir "docker-compose.cluster.yml"))
                } else {
                    Set-GeneratedServerPort $projectDir $casePort $clusterPort $managementPort
                }

                # Verify scaffold output
                $serverSln = Join-Path $projectDir "Server/Server.slnx"
                if (-not (Test-Path $serverSln)) {
                    $result.Error = "Server.slnx not found after scaffold."
                    continue
                }

                # ── 3c. Build server ────────────────────────────────────
                Write-Host "  Building server..." -ForegroundColor Yellow
                if ($Compose) {
                    $buildResult = Invoke-LoggedNativeCommand -LogPath "$caseLogPrefix.server-build.log" `
                        -FilePath "docker" -ArgumentList ($composeArgs + @("build"))
                } else {
                    $buildResult = Invoke-LoggedNativeCommand `
                        -LogPath "$caseLogPrefix.server-build.log" `
                        -FilePath "dotnet" `
                        -ArgumentList @("build", $serverSln, "--nologo", "-v", "q")
                }
                if ($buildResult.ExitCode -ne 0) {
                    $result.Error = "Generated server build failed."
                    $result.ErrorDetail = $buildResult.Tail
                    $result.LogPath = $buildResult.LogPath
                    continue
                }
                $result.Build = "PASS"
                Write-Host "  Build: OK" -ForegroundColor Green

                # ── 3d. Runtime verification ────────────────────────────
                if (-not $runRuntime) {
                    continue
                }

                $result.Runtime = "FAIL"
                if (-not (Test-PortAvailable $casePort)) {
                    $result.Error = "Port $casePort already has a TCP listener or UDP endpoint."
                    continue
                }

                if (-not (Test-PortAvailable $clusterPort)) {
                    $result.Error = "Cluster port $clusterPort already has a TCP listener or UDP endpoint."
                    continue
                }

                if (-not (Test-PortAvailable $managementPort)) {
                    $result.Error = "Management port $managementPort already has a TCP listener or UDP endpoint."
                    continue
                }

                # Generate E2E verification client
                $e2eDir = New-E2EClient -ProjectDir $projectDir `
                    -Engine $engineValue `
                    -Transport $transportValue `
                    -Serializer $serializerValue `
                    -Port $casePort `
                    -Feed $Feed `
                    -FeedDir $feedDir `
                    -RepoRoot $repoRoot

                $clientBuildResult = Invoke-LoggedNativeCommand `
                    -LogPath "$caseLogPrefix.e2e-client-build.log" `
                    -FilePath "dotnet" `
                    -ArgumentList @("build", (Join-Path $e2eDir "E2EVerification.csproj"), "--nologo", "-v", "q")
                if ($clientBuildResult.ExitCode -ne 0) {
                    $result.Error = "E2E client build failed."
                    $result.ErrorDetail = $clientBuildResult.Tail
                    $result.LogPath = $clientBuildResult.LogPath
                    continue
                }

                # Start server
                Write-Host "  Starting server..." -ForegroundColor Yellow
                $serverOut = Join-Path $projectDir "server-out.txt"
                $serverErr = Join-Path $projectDir "server-err.txt"
                $serverProject = Join-Path $projectDir "Server/App/Server.App.csproj"

                if ($Compose) {
                    $composeStarted = $true
                    $startResult = Invoke-LoggedNativeCommand -LogPath "$caseLogPrefix.compose-up.log" `
                        -FilePath "docker" -ArgumentList ($composeArgs + @("up", "-d", "--no-build"))
                    if ($startResult.ExitCode -ne 0) { throw "Compose startup failed: $($startResult.Tail)" }
                } else {
                    $serverProc = Start-Process -FilePath "dotnet" `
                    -ArgumentList "run", "--project", "`"$serverProject`"", "--no-build" `
                    -NoNewWindow `
                    -PassThru `
                    -RedirectStandardOutput $serverOut `
                    -RedirectStandardError $serverErr
                }

                $ready = $false
                for ($i = 0; $i -lt 30; $i++) {
                    Start-Sleep -Seconds 1
                    if ($Compose) {
                        & docker @composeArgs logs --no-color server 2>&1 | Set-Content -LiteralPath $serverOut
                    } elseif ($serverProc.HasExited) {
                        break
                    }

                    if (Test-Path $serverOut) {
                        $serverText = Get-Content -LiteralPath $serverOut -Raw -ErrorAction SilentlyContinue
                        if ($serverText -match "Lakona server started successfully") {
                            $ready = $true
                            Write-Host "  Server ready (waited $i seconds)." -ForegroundColor Green
                            break
                        }
                    }
                }

                if (-not $ready) {
                    $result.Error = "Server did not become ready. See $serverOut and $serverErr."
                    $result.ErrorDetail = "Server stdout: $serverOut`nServer stderr: $serverErr"
                    $result.LogPath = $serverErr
                    continue
                }

                # Run E2E client
                Write-Host "  Running E2E verification..." -ForegroundColor Yellow
                $clientRunResult = Invoke-LoggedNativeCommand `
                    -LogPath "$caseLogPrefix.e2e-client-run.log" `
                    -FilePath "dotnet" `
                    -ArgumentList @("run", "--project", (Join-Path $e2eDir "E2EVerification.csproj"), "--no-build")
                if ($clientRunResult.ExitCode -ne 0) {
                    $result.Error = "Runtime E2E client failed."
                    $result.ErrorDetail = $clientRunResult.Tail
                    $result.LogPath = $clientRunResult.LogPath
                    continue
                }

                $result.Runtime = "PASS"
                Write-Host "  E2E: PASS" -ForegroundColor Green
            } catch {
                $result.Error = $_.Exception.Message
                $result.ErrorDetail = $_.Exception.ToString()
            } finally {
                Stop-ProcessTree $serverProc
                if ($null -ne $composeArgs) {
                    if ($composeStarted) {
                        & docker @composeArgs logs --no-color server 2>&1 | Set-Content -LiteralPath $serverOut
                    }
                    $cleanup = Invoke-LoggedNativeCommand -LogPath "$caseLogPrefix.compose-down.log" `
                        -FilePath "docker" -ArgumentList ($composeArgs + @("down", "--rmi", "local", "--volumes"))
                    if ($cleanup.ExitCode -ne 0) {
                        $result.Error = "$($result.Error) Compose cleanup failed: $($cleanup.Tail)".Trim()
                    }
                }
                $results.Add([pscustomobject]$result)
            }
          }
        }
    }
}

# ═══════════════════════════════════════════════════════════════════════════════
# Report
# ═══════════════════════════════════════════════════════════════════════════════

$passed = @($results | Where-Object {
    !$_.Error -and $_.Scaffold -eq "PASS" -and $_.Build -eq "PASS" -and $_.Runtime -in "PASS", "SKIP"
})
$passCount = $passed.Count
$failCount = $results.Count - $passCount
$runtimePassed = @($results | Where-Object Runtime -eq "PASS").Count
$runtimeSkipped = @($results | Where-Object Runtime -eq "SKIP").Count

ConvertTo-Json -InputObject $results -Depth 4 | Set-Content -LiteralPath $summaryPath -Encoding UTF8

$report = New-Object System.Collections.Generic.List[string]
$report.Add("# Lakona E2E Report ($Feed)")
$report.Add("")
$report.Add("- Generated at: $([DateTimeOffset]::UtcNow.ToString("u"))")
$report.Add("- Feed mode: $Feed")
$report.Add("- Server host: $(if ($Compose) { 'Compose' } else { 'Process' })")
$report.Add("- Membership provider selection: $MembershipProvider")
$report.Add("- Runtime verification: $runRuntime")
$report.Add("- Work directory: $workRoot")
$report.Add("- Logs: $logRoot")
if ($Feed -eq "LocalFeed") {
    $report.Add("- Local feed: $feedDir")
    $report.Add("- Isolated package cache: $packageCache")
}
$report.Add("- Cases passed: $passCount")
$report.Add("- Cases failed: $failCount")
$report.Add("- Runtime passed: $runtimePassed")
$report.Add("- Runtime skipped: $runtimeSkipped")
$report.Add("")
$report.Add("| Engine | Transport | Serializer | Membership | Feed | Port | Scaffold | Build | Runtime | Error | Details | Log |")
$report.Add("| --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- |")
foreach ($item in $results) {
    $errorText = Format-ReportCell $item.Error
    $detailText = Format-ReportCell $item.ErrorDetail
    $logText = Format-ReportCell $item.LogPath
    $report.Add("| $($item.Engine) | $($item.Transport) | $($item.Serializer) | $($item.MembershipProvider) | $($item.Feed) | $($item.Port) | $($item.Scaffold) | $($item.Build) | $($item.Runtime) | $errorText | $detailText | $logText |")
}

$report | Set-Content -LiteralPath $reportPath -Encoding UTF8

Write-Banner "Results"
$results | Format-Table Engine, Transport, Serializer, MembershipProvider, Port, Scaffold, Build, Runtime -AutoSize
Write-Host ""
Write-Host "Report: $reportPath"
Write-Host "Summary: $summaryPath"
Write-Host "Cases passed: $passCount | Failed: $failCount | Runtime passed: $runtimePassed | Runtime skipped: $runtimeSkipped"

if (-not $KeepScaffolds) {
    $disposable = @($passed.ProjectDir)
    if (!$failCount -and $Feed -ne "ProjectReference") {
        $disposable += $packageCache, $feedDir
    }
    foreach ($path in $disposable) {
        if ($path -and (Test-Path -LiteralPath $path)) {
            $target = [IO.Path]::GetFullPath($path)
            if (!$target.StartsWith($workRoot + [IO.Path]::DirectorySeparatorChar, [StringComparison]::Ordinal)) {
                throw "Unexpected cleanup target: $target"
            }
            Remove-Item -LiteralPath $target -Recurse -Force
        }
    }
}

if ($failCount -gt 0) {
    exit 1
}
