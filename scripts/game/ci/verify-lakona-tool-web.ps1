#Requires -Version 7.0
[CmdletBinding()]
param(
    [string] $FeedDir,
    [string] $Revision,
    [string[]] $DependencySource = @('https://api.nuget.org/v3/index.json')
)

$ErrorActionPreference = 'Stop'
$root = (Resolve-Path "$PSScriptRoot/../../..").Path
. "$root/scripts/nuget/ReleaseCandidates.ps1"
. "$root/scripts/nuget/CandidateRestore.ps1"
$node = (Get-Command node -CommandType Application | Select-Object -First 1).Source
& $node -e 'if (Number(process.versions.node.split(".")[0]) < 22) process.exit(1)'
if ($LASTEXITCODE) { throw 'Web verification requires Node 22 or later.' }

$work = Join-Path $root ".tmp/web-$([guid]::NewGuid().ToString('N'))"
[void](New-Item -ItemType Directory -Path $work)
Write-Host "Web verification workspace: $work"
if ($FeedDir) {
    $FeedDir = (Resolve-Path -LiteralPath $FeedDir).Path
    $manifest = Read-LakonaCandidateManifest $FeedDir $Revision
} else {
    $FeedDir = Join-Path $work 'feed'
    $manifest = New-LakonaCandidateFeed $root $work $FeedDir $Revision
}

function Invoke-WebCheck([string] $Program, [string[]] $Arguments, [int] $Seconds) {
    $info = [Diagnostics.ProcessStartInfo]::new($Program)
    $info.UseShellExecute = $false
    $info.CreateNoWindow = $true
    foreach ($arg in $Arguments) { $info.ArgumentList.Add($arg) }
    $child = [Diagnostics.Process]::Start($info)
    try {
        if (!$child.WaitForExit($Seconds * 1000)) { throw "Timed out running $Program $Arguments" }
        if ($child.ExitCode) { throw "$Program exited with code $($child.ExitCode): $Arguments" }
    } finally {
        if (!$child.HasExited) { $child.Kill($true); $child.WaitForExit() }
        $child.Dispose()
    }
}

$cache = Join-Path $work 'cache'
$saved = Enter-LakonaCandidateCache $cache
try {
    $project = Join-Path $work 'WebCheck'
    $client = Join-Path $project 'Client'
    $config = "$work/Web.NuGet.Config"
    Write-LakonaCandidateConfig $config $FeedDir $DependencySource
    $tool = Install-LakonaCandidateTool $manifest $work $FeedDir
    $env:RestoreConfigFile = $config
    Invoke-WebCheck $tool @('new', '--name', 'WebCheck', '--output', $work, '--client-engine', 'web') 240
    Invoke-WebCheck $node @("$root/tests/Web/lifecycle.mjs", $client) 60
    Invoke-WebCheck $node @("$root/tests/Web/page.mjs") 30
    Invoke-WebCheck $node @("$root/tests/Web/unity-bridge.mjs") 30
    # A separate output layout starts the generated host without the fixed-port development preview.
    Invoke-WebCheck dotnet @('build', "$project/Server/Hotfix/Server.Hotfix.csproj", '-c', 'Release',
        '--artifacts-path', "$work/out", '--nologo', '-v', 'q') 180
    Assert-LakonaCandidateRestore $manifest "$work/out" $cache 'Lakona.Game.Web'
    $app = "$work/out/bin/Server.App/release"
    $info = [Diagnostics.ProcessStartInfo]::new('dotnet')
    $info.WorkingDirectory = $app
    $info.ArgumentList.Add('Server.App.dll')
    $info.UseShellExecute = $false
    $info.CreateNoWindow = $true
    $info.RedirectStandardOutput = $true
    $listeners = @()
    try {
        foreach ($name in 'Lakona__Endpoints__0__Port', 'Lakona__Management__Http__Port', 'Lakona__Cluster__Endpoint') {
            $listener = [Net.Sockets.TcpListener]::new([Net.IPAddress]::Loopback, 0)
            $listeners += $listener
            $listener.Start()
            $port = $listener.LocalEndpoint.Port
            $info.Environment[$name] = if ($name -eq 'Lakona__Cluster__Endpoint') { "tcp://127.0.0.1:$port" } else { "$port" }
        }
    } finally { foreach ($listener in $listeners) { $listener.Stop() } }
    $server = [Diagnostics.Process]::Start($info)
    try {
        $deadline = [DateTime]::UtcNow.AddSeconds(45)
        do {
            $read = $server.StandardOutput.ReadLineAsync()
            $remaining = $deadline - [DateTime]::UtcNow
            if ($remaining.Ticks -le 0 -or !$read.Wait($remaining)) { throw 'Web starter readiness timed out.' }
            if ($null -eq $read.Result) { throw 'Web starter exited before becoming ready.' }
            Write-Host $read.Result
        } until ($read.Result.Contains('Lakona server started successfully'))
        $drain = $server.StandardOutput.ReadToEndAsync()
        Invoke-WebCheck $node @("$root/tests/Web/arena.mjs", $client, $info.Environment['Lakona__Endpoints__0__Port']) 60
        if ($server.HasExited) { throw 'Web starter exited during the arena test.' }
        Write-Host 'Generated Web SDK lifecycle and live arena recovery passed.'
    } catch {
        if ($server.HasExited -and $drain) { Write-Host $drain.GetAwaiter().GetResult() }
        throw
    } finally {
        if (!$server.HasExited) { $server.Kill($true); $server.WaitForExit() }
        $server.Dispose()
    }
} finally { Exit-LakonaCandidateCache $saved }
