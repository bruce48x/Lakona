[CmdletBinding()]
param(
    [Parameter(Mandatory)] [string] $Revision,
    [Parameter(Mandatory)] [string] $FeedDir,
    [Parameter(Mandatory)] [string] $ManifestHash,
    [string[]] $DependencySource = @('https://api.nuget.org/v3/index.json'),
    [string] $WorkDir = 'artifacts/tool-skill-smoke'
)

$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'ReleaseCandidates.ps1')
. (Join-Path $PSScriptRoot 'ReleaseChannel.ps1')
. (Join-Path $PSScriptRoot 'CandidateRestore.ps1')
$root = (Resolve-Path (Join-Path $PSScriptRoot '../..')).Path
$feed = (Resolve-Path -LiteralPath $FeedDir).Path
$manifest = Get-VerifiedRelease $feed $Revision $ManifestHash
$work = (New-Item -ItemType Directory -Path $WorkDir -ErrorAction Stop).FullName
$cache = Join-Path $work 'packages'
$saved = Enter-LakonaCandidateCache $cache
try {
    $tool = Install-LakonaCandidateTool $manifest $work $feed
    & $tool new --name SkillSmoke --output $work --client-engine console --transport kcp --serializer memorypack
    if ($LASTEXITCODE) { throw 'The packed Lakona.Tool could not create a project.' }
    Assert-LakonaGeneratedSkills (Join-Path $root 'skills') (Join-Path $work 'SkillSmoke/.agents/skills')

    $project = Join-Path $work 'SkillSmoke'
    $config = Join-Path $project 'NuGet.Config'
    Write-LakonaCandidateConfig $config $feed $DependencySource
    foreach ($path in @('Server/Server.slnx', 'Client/Client.csproj')) {
        $target = Join-Path $project $path
        dotnet restore $target --configfile $config
        if ($LASTEXITCODE) { throw "Could not restore $target from the tested feed." }
        $directory = Split-Path $target
        Assert-LakonaCandidateRestore $manifest $directory $cache "Lakona.Game.$(Split-Path $directory -Leaf)"
    }
} finally {
    Exit-LakonaCandidateCache $saved
}
