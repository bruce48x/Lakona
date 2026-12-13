#Requires -Version 7.0

<#
.SYNOPSIS
Runs the Unity RPC tester shutdown regressions for WebSocket, TCP and KCP.
.DESCRIPTION
Copies each sample from the working tree into a fresh .tmp/ut
directory, restores its NuGetForUnity dependencies and runs the shared PlayMode
fixture. Requires .NET, an activated Unity editor and access to the package feeds.
The scratch projects, Unity logs and NUnit XML are retained for diagnosis.
.EXAMPLE
pwsh -File scripts/rpc/test-unity-sample-shutdown.ps1 -UnityPath "/path/to/Unity"
.EXAMPLE
pwsh -File scripts/rpc/test-unity-sample-shutdown.ps1 -Sample Rpc.Unity.MemoryPack.Tcp -PackageSource ./artifacts/nuget
#>
[CmdletBinding()]
param(
    [ValidateSet("Rpc.Unity.Json.Websocket", "Rpc.Unity.MemoryPack.Tcp", "Rpc.Unity.MemoryPack.Kcp")]
    [string[]]$Sample = @("Rpc.Unity.Json.Websocket", "Rpc.Unity.MemoryPack.Tcp", "Rpc.Unity.MemoryPack.Kcp"),
    [string]$UnityPath = $env:UNITY_PATH,
    [string]$NuGetForUnityPath,
    [string]$PackageSource,
    [ValidateRange(30, 3600)]
    [int]$TimeoutSeconds = 600
)

& "$PSScriptRoot/../unity/test-samples.ps1" -ShutdownOnly -Sample $Sample -UnityPath $UnityPath `
    -NuGetForUnityPath $NuGetForUnityPath -PackageSource $PackageSource -TimeoutSeconds $TimeoutSeconds
