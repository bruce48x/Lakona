#Requires -Version 7.0
$ErrorActionPreference = 'Stop'
$repoRoot = (Resolve-Path (Join-Path $PSScriptRoot '../..')).Path
$sampleRoot = Join-Path $repoRoot 'samples/Game.Godot.Chat'
$target = Join-Path $sampleRoot 'test-game-godot-chat-e2e.ps1'
$errors = $null
$ast = [System.Management.Automation.Language.Parser]::ParseFile($target, [ref]$null, [ref]$errors)
if ($errors.Count) { throw ($errors | Out-String) }
foreach ($definition in $ast.FindAll({ param($node)
    $node -is [System.Management.Automation.Language.FunctionDefinitionAst]
}, $false)) {
    . ([scriptblock]::Create($definition.Extent.Text))
}

# Simulate a concurrent edit in a disposable source tree.
$parent = [IO.Path]::GetFullPath([IO.Path]::GetTempPath())
$fixture = Join-Path $parent "chat-watcher-$([guid]::NewGuid().ToString('N'))"
$source = Join-Path $fixture 'source'
$service = 'Server/Hotfix/Chat/ChatService.cs'
$artifactsRoot = Join-Path $fixture 'run'
try {
    Copy-ChatSample $sampleRoot $source
    $original = Join-Path $source $service
    $stale = Join-Path $source 'Server/App/bin'
    New-Item -ItemType Directory -Path $stale | Out-Null
    'old' | Set-Content -LiteralPath (Join-Path $stale 'stale.dll')
    Copy-ChatSample $source $artifactsRoot
    'concurrent edit' | Set-Content -LiteralPath $original
    Set-ChatServiceWatcherLog -Token 'isolated-token'
    if ((Get-Content -LiteralPath $original) -ne 'concurrent edit') { throw 'Watcher modified the source.' }
    if (!(Select-String -LiteralPath (Join-Path $artifactsRoot $service) -SimpleMatch 'isolated-token' -Quiet)) {
        throw 'Watcher did not change the isolated copy.'
    }
    if (Test-Path -LiteralPath "$artifactsRoot/Server/App/bin") { throw 'Stale build outputs leaked into the run.' }
    $harnessDir = Join-Path $artifactsRoot 'client-harness'
    Write-HarnessProject
    [xml]$project = Get-Content "$harnessDir/Game.Godot.Chat.E2E.Client.csproj" -Raw
    $shared = $project.SelectSingleNode('//ProjectReference[@TargetFramework="net10.0"]')
    if ($shared.Include -ne (Join-Path $artifactsRoot 'Shared/Shared.csproj')) {
        throw 'Verifier and server must use the same Shared snapshot.'
    }
} finally {
    if ((Split-Path $fixture -Parent) -eq [IO.Path]::TrimEndingDirectorySeparator($parent) -and
        (Test-Path -LiteralPath $fixture)) {
        Remove-Item -LiteralPath $fixture -Recurse -Force
    }
}
Write-Host 'Game.Godot.Chat E2E script contract: PASS'
