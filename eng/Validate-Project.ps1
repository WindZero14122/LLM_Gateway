[CmdletBinding()]
param(
    [string]$PublishDirectory
)

$ErrorActionPreference = 'Stop'
$repo = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$expectedVersion = '0.12.10'
$expectedFourPart = '0.12.10.0'

[xml]$appProject = Get-Content (Join-Path $repo 'src\LLMGateway.App\LLMGateway.App.csproj')
[xml]$serverProject = Get-Content (Join-Path $repo 'src\LLMGateway.Server\LLMGateway.Server.csproj')
$props = Get-Content (Join-Path $repo 'Directory.Build.props') -Raw
if ($props -notmatch "<ProductVersion>$([regex]::Escape($expectedVersion))</ProductVersion>") {
    throw 'Directory.Build.props does not declare the expected product version.'
}

[xml]$packageManifest = Get-Content (Join-Path $repo 'src\LLMGateway.App\Package.appxmanifest')
$packageVersion = $packageManifest.Package.Identity.Version
if ($packageVersion -ne $expectedFourPart) {
    throw "Package manifest version is $packageVersion, expected $expectedFourPart."
}

[xml]$appManifest = Get-Content (Join-Path $repo 'src\LLMGateway.App\app.manifest')
$appManifestVersion = $appManifest.assembly.assemblyIdentity.version
if ($appManifestVersion -ne $expectedFourPart) {
    throw "Application manifest version is $appManifestVersion, expected $expectedFourPart."
}

if ($PublishDirectory) {
    if (-not (Test-Path $PublishDirectory)) {
        throw "Publish directory does not exist: $PublishDirectory"
    }

    $files = Get-ChildItem $PublishDirectory -File -Recurse
    $xbf = @($files | Where-Object Extension -eq '.xbf')
    $pri = @($files | Where-Object Extension -eq '.pri')
    if ($xbf.Count -lt 3) { throw "Publish output contains only $($xbf.Count) XBF files; expected at least 3." }
    if ($pri.Count -lt 1) { throw 'Publish output does not contain a PRI file.' }
    if ($files.Name -contains 'LLMGateway.Server.exe') { throw 'Publish output contains embedded server apphost.' }
    if ($files.Name -contains 'LLMGateway.App.exe') { throw 'Publish output contains legacy app entrypoint.' }

    $root = (Resolve-Path $PublishDirectory).Path.TrimEnd('\\') + '\\'
    $nestedGenerated = $files | Where-Object {
        $relative = $_.FullName.Substring($root.Length)
        $relative -match '(^|\\)(bin|obj|artifacts|publish-intermediate)(\\|$)'
    }
    if ($nestedGenerated) {
        throw "Publish output contains nested build artifacts: $($nestedGenerated[0].FullName)"
    }
}

Write-Host "Project validation passed for version $expectedVersion ($expectedFourPart)."
