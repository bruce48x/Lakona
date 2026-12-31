# The installer and the update feed both use a stable three-part Hub version.
param([string] $RepositoryRoot = (Join-Path $PSScriptRoot '../..'))

$ErrorActionPreference = 'Stop'
$project = Join-Path $RepositoryRoot 'src/Lakona.Hub/Lakona.Hub.csproj'
$nodes = @(Select-Xml -LiteralPath $project -XPath '/Project/PropertyGroup/Version')
if ($nodes.Count -ne 1) { throw 'Expected one declared Lakona.Hub version.' }
$text = $nodes[0].Node.InnerText.Trim()
$candidate = $null
if (![version]::TryParse($text, [ref]$candidate) -or $candidate.Build -lt 0 -or
    $candidate.Revision -ge 0 -or $candidate.ToString() -cne $text) {
    throw "A stable three-part Hub version is required. Found '$text'."
}

$tags = & git -C $RepositoryRoot tag --list 'hub-v*'
if ($LASTEXITCODE -ne 0) { throw 'Could not read Hub release tags.' }
foreach ($tag in $tags) {
    $published = $null
    if ($tag -cmatch '^hub-v(\d+\.\d+\.\d+)$' -and
        [version]::TryParse($Matches[1], [ref]$published) -and $candidate -le $published) {
        throw "Hub $text must be higher than the existing release $tag."
    }
}

$text
