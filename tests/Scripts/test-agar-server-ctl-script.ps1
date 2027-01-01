#Requires -Version 7.0

$ErrorActionPreference = "Stop"

$scriptRoot = Split-Path -Parent $MyInvocation.MyCommand.Path
$repoRoot = Resolve-Path (Join-Path $scriptRoot "../..")
$controlScript = Join-Path $repoRoot "samples/Game.Unity.Agar/server-ctl.ps1"
$composeFile = Join-Path $repoRoot "samples/Game.Unity.Agar/docker-compose.yml"

if (-not (Test-Path -LiteralPath $controlScript)) {
    throw "Missing Agar server control script: $controlScript"
}

$composeContent = Get-Content -Raw -LiteralPath $composeFile

# Run the real controller with process-local doubles. Never contact Docker or
# probe a developer's server, even when those programs are installed.
$events = [Collections.Generic.List[string]]::new()
$probeStatus = 200
$failCommand = ''
function Invoke-TestCompose {
    $global:LASTEXITCODE = 0
    if ($args[0] -eq 'info') { return }
    if ($args[2] -ne $composeFile -or ($args[0..1] -join ' ') -ne 'compose --file' -or
        ($args[3..4] -join ' ') -ne '--profile single') { throw "Unexpected Docker arguments: $args" }
    $events.Add(($args[5..($args.Count - 1)] -join ' '))
    if ($args[5] -eq $failCommand) { $global:LASTEXITCODE = 7 }
}
function Invoke-TestReadiness {
    param([uri]$Uri, $Method, $TimeoutSec, [switch]$UseBasicParsing)
    if ($Uri.AbsolutePath -ne '/_lakona/health/ready') { throw "Unexpected readiness URL $Uri" }
    $events.Add("probe $($Uri.Port)")
    [pscustomobject]@{ StatusCode = $probeStatus }
}
function Assert-Sequence([string[]]$Expected) {
    if (($events -join '|') -ne ($Expected -join '|')) {
        throw "Expected [$Expected], observed [$events]"
    }
    $events.Clear()
}
Set-Alias -Scope Script -Name docker -Value Invoke-TestCompose
Set-Alias -Scope Script -Name Invoke-WebRequest -Value Invoke-TestReadiness
$env:AGAR_GATEWAY_MANAGEMENT_PORT = '29301'
$env:AGAR_DATA_MANAGEMENT_PORT = '29302'
$env:AGAR_BATTLE_MANAGEMENT_PORT = '29303'
$stopGames = 'stop single-1 data-1 gateway-1 battle-1'
$infrastructure = 'up --detach --wait postgres redis'
& $controlScript start
Assert-Sequence @($stopGames, $infrastructure, 'up --detach --build postgres redis data-1 gateway-1 battle-1',
    'probe 29301', 'probe 29302', 'probe 29303')
& $controlScript start -Topology single -NoBuild
Assert-Sequence @($stopGames, $infrastructure, 'up --detach postgres redis single-1', 'probe 29301')
& $controlScript stop
Assert-Sequence @('down')
$failCommand = 'stop'
try {
    & $controlScript start
    throw 'The script ignored the failed stop.'
} catch {
    if ($_.Exception.Message -notmatch 'exit code 7') { throw }
}
Assert-Sequence @($stopGames)
$probeStatus = 503
& $controlScript status -Topology single
if ($LASTEXITCODE -ne 1) { throw 'An unhealthy node must make status fail.' }
Assert-Sequence @('ps postgres redis single-1', 'probe 29301')

$requiredComposeFragments = @(
    'single-1:',
    'profiles:',
    '- single',
    'container_name: lakona-agar-single-1',
    'Lakona__Node__Roles: ''["gateway","data","battle"]''',
    '"Transport": "websocket"',
    '"Transport": "kcp"'
)

foreach ($fragment in $requiredComposeFragments) {
    if (-not $composeContent.Contains($fragment)) {
        throw "Expected '$fragment' in $composeFile"
    }
}

Write-Host "Game.Unity.Agar server control contract: PASS"
