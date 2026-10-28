[CmdletBinding()]
param(
    [ValidateSet('x64', 'arm64')]
    [string]$Architecture = 'x64',
    [string]$Output,
    [string]$MicrosoftToDoClientId,
    [switch]$SkipRestore,
    [switch]$KeepStaging
)

$ErrorActionPreference = 'Stop'
$repo = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$props = [xml](Get-Content -LiteralPath (Join-Path $repo 'Directory.Build.props') -Raw)
$version = [string]$props.Project.PropertyGroup.ProductVersion
$versionFourPart = [string]$props.Project.PropertyGroup.ProductVersionFourPart
if ([string]::IsNullOrWhiteSpace($version) -or [string]::IsNullOrWhiteSpace($versionFourPart)) {
    throw 'Directory.Build.props must declare ProductVersion and ProductVersionFourPart.'
}
if ($version -notmatch '^\d+\.\d+\.\d+$' -or $versionFourPart -ne "$version.0") {
    throw "Invalid product version configuration: $version / $versionFourPart."
}
if (-not [string]::IsNullOrWhiteSpace($MicrosoftToDoClientId) -and
    $MicrosoftToDoClientId -notmatch '^[0-9a-fA-F]{8}-(?:[0-9a-fA-F]{4}-){3}[0-9a-fA-F]{12}$') {
    throw 'MicrosoftToDoClientId must be a Microsoft Entra application ID (GUID). It is public configuration; do not pass a client secret.'
}

$runtimeIdentifier = switch ($Architecture) {
    'x64' { 'win-x64' }
    'arm64' { 'win-arm64' }
    default { throw "Unsupported architecture: $Architecture" }
}
$installerArchitecture = switch ($Architecture) {
    'x64' { 'x64compatible' }
    'arm64' { 'arm64' }
}
$msBuildPlatform = switch ($Architecture) {
    'x64' { 'x64' }
    'arm64' { 'ARM64' }
}

$artifactsRoot = [System.IO.Path]::GetFullPath((Join-Path $repo 'artifacts')).TrimEnd('\')
$artifactsPrefix = $artifactsRoot + '\'
if ([string]::IsNullOrWhiteSpace($Output)) {
    $Output = Join-Path $artifactsRoot "LLMGateway-Setup-$version-$Architecture.exe"
}
$resolvedOutput = if ([System.IO.Path]::IsPathRooted($Output) -and [System.IO.Path]::GetPathRoot($Output) -match "^[a-zA-Z]:\\") {
    [System.IO.Path]::GetFullPath($Output)
} else {
    [System.IO.Path]::GetFullPath((Join-Path $repo $Output))
}
if (-not $resolvedOutput.StartsWith($artifactsPrefix, [System.StringComparison]::OrdinalIgnoreCase)) {
    throw "Installer output must be a file below $artifactsRoot."
}
if ([System.IO.Path]::GetExtension($resolvedOutput) -ne '.exe') {
    throw 'Installer output must use the .exe extension.'
}

$installerScript = Join-Path $repo 'installer\LLMGateway.iss'
$installerLanguageFile = Join-Path $repo 'installer\ChineseSimplified.isl'
$installerLanguageLicense = Join-Path $repo 'installer\ChineseSimplified.LICENSE.txt'
$validateScript = Join-Path $PSScriptRoot 'Validate-Project.ps1'
if (-not (Test-Path -LiteralPath $installerScript -PathType Leaf)) {
    throw "Inno Setup script is missing: $installerScript"
}
if (-not (Test-Path -LiteralPath $installerLanguageFile -PathType Leaf)) {
    throw "Inno Setup Simplified Chinese language file is missing: $installerLanguageFile"
}
if (-not (Test-Path -LiteralPath $installerLanguageLicense -PathType Leaf)) {
    throw "Inno Setup Simplified Chinese translation license is missing: $installerLanguageLicense"
}

$installerDefinition = Get-Content -LiteralPath $installerScript -Raw
$languageEntries = [regex]::Matches($installerDefinition, '(?m)^Name:\s*"[^"]+";\s*MessagesFile:[^\r\n]*')
if ($languageEntries.Count -ne 1 -or $languageEntries[0].Value -notmatch '^Name:\s*"chinesesimplified";\s*MessagesFile:\s*"ChineseSimplified\.isl"\s*$') {
    throw 'Installer must use exactly the repository Simplified Chinese language definition.'
}
$languageDefinition = [System.IO.File]::ReadAllText($installerLanguageFile)
$simplifiedChineseName = [char]0x7B80 + [char]0x4F53 + [char]0x4E2D + [char]0x6587
if ($languageDefinition -notmatch ('(?m)^LanguageName=' + $simplifiedChineseName + '\s*$') -or
    $languageDefinition -notmatch '(?m)^LanguageID=\$0804\s*$' -or
    $languageDefinition -notmatch '(?m)^LanguageCodePage=936\s*$') {
    throw 'Installer language file is not the expected Simplified Chinese definition.'
}
if ($installerDefinition -notmatch '(?m)^Filename:\s*"\{app\}\\LLMGateway\.exe";\s*Description:\s*"启动 Gateway";\s*Flags:\s*nowait postinstall skipifsilent\s*$') {
    throw 'Installer must offer the default-checked, silent-safe Launch Gateway run entry.'
}

$compiler = Get-Command 'ISCC.exe' -ErrorAction SilentlyContinue | Select-Object -ExpandProperty Source -First 1
if ([string]::IsNullOrWhiteSpace($compiler)) {
    $knownCompiler = 'D:\Inno Setup\ISCC.exe'
    if (Test-Path -LiteralPath $knownCompiler -PathType Leaf) {
        $compiler = $knownCompiler
    }
}
if ([string]::IsNullOrWhiteSpace($compiler) -or -not (Test-Path -LiteralPath $compiler -PathType Leaf)) {
    throw 'Inno Setup compiler ISCC.exe was not found. Install Inno Setup, then run this script again.'
}

$tempRoot = [System.IO.Path]::GetFullPath([System.IO.Path]::GetTempPath()).TrimEnd('\')
$stageName = "LLMGateway-Installer-$version-$Architecture-$([Guid]::NewGuid().ToString('N'))"
$stageDirectory = [System.IO.Path]::GetFullPath((Join-Path $tempRoot $stageName))
$tempPrefix = $tempRoot + '\'
if (-not $stageDirectory.StartsWith($tempPrefix, [System.StringComparison]::OrdinalIgnoreCase) -or
    [System.IO.Path]::GetFileName($stageDirectory) -ne $stageName) {
    throw 'Refusing to use a staging path outside the current user temporary directory.'
}

$previousVersionEnv = $env:LLMGATEWAY_PRODUCT_VERSION
$previousSourceEnv = $env:LLMGATEWAY_APP_SOURCE
$previousOutputEnv = $env:LLMGATEWAY_OUTPUT_DIR
$previousFilenameEnv = $env:LLMGATEWAY_OUTPUT_FILENAME
$previousMsbuildNodeReuse = $env:MSBUILDDISABLENODEREUSE
$previousMsbuildServer = $env:DOTNET_CLI_USE_MSBUILD_SERVER

try {
    $env:MSBUILDDISABLENODEREUSE = '1'
    $env:DOTNET_CLI_USE_MSBUILD_SERVER = '0'
    New-Item -ItemType Directory -Path $stageDirectory | Out-Null
    $outputDirectory = Split-Path -Parent $resolvedOutput
    New-Item -ItemType Directory -Path $outputDirectory -Force | Out-Null

    if (-not $SkipRestore) {
        $restoreArgs = @(
            'restore', (Join-Path $repo 'LLMGateway.slnx'),
            '--configfile', (Join-Path $repo 'NuGet.Config'),
            '-r', $runtimeIdentifier,
            '-p:EnableMsixTooling=false'
        )
        & dotnet @restoreArgs
        if ($LASTEXITCODE -ne 0) { throw "dotnet restore failed with exit code $LASTEXITCODE." }
    }

    $publishArgs = @(
        'publish', (Join-Path $repo 'src\LLMGateway.App\LLMGateway.App.csproj'),
        '-c', 'Release',
        '-r', $runtimeIdentifier,
        '--no-restore',
        "-p:Platform=$msBuildPlatform",
        "-p:PlatformTarget=$msBuildPlatform",
        '-p:WindowsPackageType=None',
        '-p:WindowsAppSDKSelfContained=true',
        '-p:SelfContained=true',
        '-p:PublishTrimmed=false',
        '-p:EnableMsixTooling=false',
        "-o:$stageDirectory"
    )
    if (-not [string]::IsNullOrWhiteSpace($MicrosoftToDoClientId)) {
        $publishArgs += "-p:MicrosoftToDoClientId=$MicrosoftToDoClientId"
    }
    & dotnet @publishArgs
    if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed with exit code $LASTEXITCODE." }

    & $validateScript -PublishDirectory $stageDirectory -Architecture $Architecture

    $env:LLMGATEWAY_PRODUCT_VERSION = $version
    $env:LLMGATEWAY_INSTALLER_ARCHITECTURE = $installerArchitecture
    $env:LLMGATEWAY_APP_SOURCE = $stageDirectory
    $env:LLMGATEWAY_OUTPUT_DIR = $outputDirectory
    $env:LLMGATEWAY_OUTPUT_FILENAME = [System.IO.Path]::GetFileNameWithoutExtension($resolvedOutput)
    & $compiler '/Qp' $installerScript
    if ($LASTEXITCODE -ne 0) { throw "Inno Setup compilation failed with exit code $LASTEXITCODE." }

    $setupFile = $resolvedOutput
    if (-not (Test-Path -LiteralPath $setupFile -PathType Leaf)) {
        throw "Inno Setup completed but the versioned installer was not found under $outputDirectory."
    }

    $setupInfo = Get-Item -LiteralPath $setupFile
    $expectedFileVersion = $versionFourPart
    if ($setupInfo.VersionInfo.FileVersion.Trim() -ne $expectedFileVersion) {
        throw "Installer FileVersion is '$($setupInfo.VersionInfo.FileVersion)', expected '$expectedFileVersion'."
    }
    if ($setupInfo.Length -lt 1MB) {
        throw "Installer is unexpectedly small ($($setupInfo.Length) bytes); the self-contained payload may be missing."
    }

    $hash = (Get-FileHash -LiteralPath $setupFile -Algorithm SHA256).Hash
    Write-Host "Built version-bound LLM Gateway installer: $setupFile"
    Write-Host "Architecture: $Architecture ($runtimeIdentifier)"
    Write-Host "Version: $version ($expectedFileVersion); size: $([Math]::Round($setupInfo.Length / 1MB, 1)) MiB; SHA-256: $hash"
    Write-Host 'The installer was compiled only; it was not run or installed.'
} finally {
    $env:LLMGATEWAY_PRODUCT_VERSION = $previousVersionEnv
    $env:LLMGATEWAY_APP_SOURCE = $previousSourceEnv
    $env:LLMGATEWAY_OUTPUT_DIR = $previousOutputEnv
    $env:LLMGATEWAY_OUTPUT_FILENAME = $previousFilenameEnv
    $env:MSBUILDDISABLENODEREUSE = $previousMsbuildNodeReuse
    $env:DOTNET_CLI_USE_MSBUILD_SERVER = $previousMsbuildServer

    if (-not $KeepStaging -and (Test-Path -LiteralPath $stageDirectory)) {
        $resolvedStage = (Resolve-Path -LiteralPath $stageDirectory).Path
        if ($resolvedStage.StartsWith($tempPrefix, [System.StringComparison]::OrdinalIgnoreCase) -and
            [System.IO.Path]::GetFileName($resolvedStage) -eq $stageName) {
            Remove-Item -LiteralPath $resolvedStage -Recurse -Force
        } else {
            Write-Warning "Staging cleanup skipped because the resolved path is unexpected: $resolvedStage"
        }
    }
}
