[CmdletBinding()]
param(
    [ValidateSet("Rpc.Unity.MemoryPack.Tcp", "Rpc.Unity.Json.Websocket", "Rpc.Unity.MemoryPack.Kcp", "Rpc.Godot.MixedTransport")]
    [string]$Sample = "Rpc.Unity.MemoryPack.Tcp",

    [ValidateSet("Debug", "Release")]
    [string]$Configuration = "Debug",

    [ValidateSet("quiet", "minimal", "normal", "detailed", "diagnostic")]
    [string]$Verbosity = "minimal",

    [int]$Port,
    [switch]$Run,
    [switch]$SkipBuild,
    [switch]$NoRestore,
    [switch]$AllowParallel,
    [switch]$DisableBuildServer,
    [switch]$IgnoreFailedSources,

    [Parameter(ValueFromRemainingArguments = $true)]
    [string[]]$ServerArgs = @()
)

$ErrorActionPreference = "Stop"

$repoRoot = Resolve-Path (Join-Path $PSScriptRoot "../..")

$sampleConfig = @{
    "Rpc.Unity.MemoryPack.Tcp" = @{
        Project = "samples/Rpc.Unity.MemoryPack.Tcp/Server/Server/Server.csproj"
        AssemblyName = "Samples.Server"
        Contracts = "samples/Rpc.Unity.MemoryPack.Tcp/Shared"
    }
    "Rpc.Unity.Json.Websocket" = @{
        Project = "samples/Rpc.Unity.Json.Websocket/Server/Server/Server.csproj"
        AssemblyName = "Samples.Server"
        Contracts = "samples/Rpc.Unity.Json.Websocket/Shared"
    }
    "Rpc.Unity.MemoryPack.Kcp" = @{
        Project = "samples/Rpc.Unity.MemoryPack.Kcp/Server/Server/Server.csproj"
        AssemblyName = "Samples.Server"
        Contracts = "samples/Rpc.Unity.MemoryPack.Kcp/Shared"
    }
    "Rpc.Godot.MixedTransport" = @{
        Project = "samples/Rpc.Godot.MixedTransport/Server/Server/Server.csproj"
        AssemblyName = "Agar.MixedTransport.Server"
        Contracts = "samples/Rpc.Godot.MixedTransport/Shared/Interfaces"
    }
}

$config = $sampleConfig[$Sample]
if ($null -eq $config) {
    throw "Unsupported sample: $Sample"
}

$projectPath = Join-Path $repoRoot $config.Project
$projectDir = Split-Path -Parent $projectPath
$assemblyName = $config.AssemblyName
$contractsPath = Join-Path $repoRoot $config.Contracts
$targetDllPath = Join-Path $projectDir ("bin/{0}/net10.0/{1}.dll" -f $Configuration, $assemblyName)

foreach ($path in @($projectPath, $contractsPath)) {
    if (-not (Test-Path $path)) {
        throw "Required path not found: $path"
    }
}

$env:DOTNET_CLI_HOME = Join-Path $repoRoot ".dotnet"
$env:DOTNET_SKIP_FIRST_TIME_EXPERIENCE = "1"
$env:NUGET_PACKAGES = Join-Path $repoRoot ".nuget\packages"
$env:MSBUILDDISABLENODEREUSE = "1"

foreach ($path in @($env:DOTNET_CLI_HOME, $env:NUGET_PACKAGES)) {
    if (-not (Test-Path $path)) {
        New-Item -ItemType Directory -Path $path | Out-Null
    }
}

function Invoke-DotNet {
    param(
        [Parameter(Mandatory = $true)]
        [string]$Command,

        [string[]]$Arguments = @()
    )

    Write-Host "==> dotnet $Command $($Arguments -join ' ')" -ForegroundColor Cyan
    & dotnet $Command @Arguments
    if ($LASTEXITCODE -ne 0) {
        throw "dotnet $Command failed with exit code $LASTEXITCODE"
    }
}

function Get-MsBuildArgs {
    if ($AllowParallel) {
        return @("-m")
    }

    return @("-m:1", "/nr:false")
}

# Servers belong to the foreground terminal that launched them. Other clones
# and transports share assembly names and may be running at the same time.
if (-not $SkipBuild) {
    $buildArgs = @($projectPath, "-c", $Configuration, "-v", $Verbosity) + (Get-MsBuildArgs)
    if ($DisableBuildServer) {
        $buildArgs += "--disable-build-servers"
    }
    if ($NoRestore) {
        $buildArgs += "--no-restore"
    } else {
        if (-not $AllowParallel) {
            $buildArgs += "/p:RestoreDisableParallel=true"
        }
        if ($IgnoreFailedSources) {
            $buildArgs += "--ignore-failed-sources"
        }
    }

    Invoke-DotNet -Command "build" -Arguments $buildArgs
}

if ($Run) {
    if (-not (Test-Path $targetDllPath)) {
        throw "Built server assembly not found: $targetDllPath"
    }

    $runArgs = @($targetDllPath)

    if ($PSBoundParameters.ContainsKey("Port")) {
        $runArgs += $Port.ToString()
    }

    if ($ServerArgs.Count -gt 0) {
        $runArgs += $ServerArgs
    }

    Write-Host "==> dotnet $($runArgs -join ' ')" -ForegroundColor Cyan
    & dotnet @runArgs
    $serverExit = $LASTEXITCODE
    if ($serverExit -ne 0) {
        Write-Warning "If the port is in use, stop the previous server in its terminal or select a different -Port."
    }
    exit $serverExit
}
