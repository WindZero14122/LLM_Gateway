[CmdletBinding()]
param(
    [string]$Output,
    [ValidateSet('win-x64', 'win-x86', 'win-arm64')]
    [string]$RuntimeIdentifier = 'win-x64',
    [switch]$SkipRestore
)

$ErrorActionPreference = 'Stop'
$repo = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
if ([string]::IsNullOrWhiteSpace($Output)) {
    $Output = Join-Path $repo 'artifacts\LLMGateway-App-0.10.10'
}
$appProject = Join-Path $repo 'src\LLMGateway.App\LLMGateway.App.csproj'
$artifactsRoot = [System.IO.Path]::GetFullPath((Join-Path $repo 'artifacts')).TrimEnd('\')
$resolvedOutput = if ([System.IO.Path]::IsPathFullyQualified($Output)) {
    [System.IO.Path]::GetFullPath($Output)
} else {
    [System.IO.Path]::GetFullPath((Join-Path $repo $Output))
}
$artifactsPrefix = $artifactsRoot + '\'
if (-not $resolvedOutput.StartsWith($artifactsPrefix, [System.StringComparison]::OrdinalIgnoreCase)) {
    throw "Publish output must be a child directory of $artifactsRoot"
}
$Output = $resolvedOutput

if (-not $SkipRestore) {
    dotnet restore (Join-Path $repo 'LLMGateway.slnx') -r $RuntimeIdentifier -p:EnableMsixTooling=false
}

if (Test-Path -LiteralPath $Output) {
    Remove-Item -LiteralPath $Output -Recurse -Force
}

$publishArgs = @(
    'publish', $appProject,
    '-c', 'Release',
    '-r', $RuntimeIdentifier,
    '--no-restore',
    '-p:WindowsPackageType=None',
    '-p:WindowsAppSDKSelfContained=true',
    '-p:SelfContained=true',
    '-p:PublishTrimmed=false',
    '-p:EnableMsixTooling=false',
    "-o:$Output"
)

dotnet @publishArgs
& (Join-Path $PSScriptRoot 'Validate-Project.ps1') -PublishDirectory $Output
Write-Host "Published LLM Gateway to $Output"
