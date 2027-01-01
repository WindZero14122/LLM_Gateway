[CmdletBinding()]
param(
    [ValidateSet('x64', 'arm64')]
    [string]$Architecture = 'x64',
    [string]$Output,
    [string]$MicrosoftToDoClientId,
    [switch]$SkipRestore,
    [switch]$KeepStaging,
    [switch]$LegacyInno
)

$ErrorActionPreference = 'Stop'
$repo = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$installerPolicyScript = Join-Path $PSScriptRoot 'InstallerPolicy.ps1'
if (-not (Test-Path -LiteralPath $installerPolicyScript -PathType Leaf)) {
    throw "Installer policy helper is missing: $installerPolicyScript"
}
. $installerPolicyScript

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
$releaseRoot = [System.IO.Path]::GetFullPath((Join-Path $repo 'Release')).TrimEnd('\')
if ([string]::IsNullOrWhiteSpace($Output)) {
    $suffix = if ($LegacyInno) { '-LegacyInno' } else { '' }
    $Output = Join-Path $releaseRoot "LLMGateway-Setup-$version-$Architecture$suffix.exe"
}
$resolvedOutput = if ([System.IO.Path]::IsPathRooted($Output) -and [System.IO.Path]::GetPathRoot($Output) -match "^[a-zA-Z]:\\") {
    [System.IO.Path]::GetFullPath($Output)
} else {
    [System.IO.Path]::GetFullPath((Join-Path $repo $Output))
}
if ([System.IO.Path]::GetExtension($resolvedOutput) -ne '.exe') {
    throw 'Installer output must use the .exe extension.'
}

Assert-PathIsChildOf -Root $repo -Candidate $artifactsRoot -Description 'Artifacts root'
Assert-PathIsChildOf -Root $repo -Candidate $releaseRoot -Description 'Release root'
Assert-DirectoryWithoutReparsePoint -Path $repo
Assert-InstallerOutputPath -RepositoryRoot $repo -ReleaseRoot $releaseRoot -OutputPath $resolvedOutput
if (-not (Test-Path -LiteralPath $releaseRoot)) {
    New-Item -ItemType Directory -Path $releaseRoot -Force | Out-Null
}
Assert-DirectoryWithoutReparsePoint -Path $releaseRoot
if (-not (Test-Path -LiteralPath $artifactsRoot)) {
    New-Item -ItemType Directory -Path $artifactsRoot -Force | Out-Null
}
Assert-DirectoryWithoutReparsePoint -Path $artifactsRoot

$installerScript = Join-Path $repo 'installer\LLMGateway.iss'
$installerLanguageFile = Join-Path $repo 'installer\ChineseSimplified.isl'
$installerLanguageLicense = Join-Path $repo 'installer\ChineseSimplified.LICENSE.txt'
$validateScript = Join-Path $PSScriptRoot 'Validate-Project.ps1'
$projectCommandScript = Join-Path $PSScriptRoot 'ProjectScopedCommand.ps1'
if (-not (Test-Path -LiteralPath $installerScript -PathType Leaf)) {
    throw "Inno Setup script is missing: $installerScript"
}
if (-not (Test-Path -LiteralPath $installerLanguageFile -PathType Leaf)) {
    throw "Inno Setup Simplified Chinese language file is missing: $installerLanguageFile"
}
if (-not (Test-Path -LiteralPath $installerLanguageLicense -PathType Leaf)) {
    throw "Inno Setup Simplified Chinese translation license is missing: $installerLanguageLicense"
}
if (-not (Test-Path -LiteralPath $projectCommandScript -PathType Leaf)) {
    throw "Project-scoped child process helper is missing: $projectCommandScript"
}
. $projectCommandScript
. (Join-Path $PSScriptRoot 'FluentInstallerBundle.ps1')

$installerDefinition = Get-Content -LiteralPath $installerScript -Raw
Assert-InstallerSetupSemantics -Definition $installerDefinition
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
if ($installerDefinition -notmatch '(?m)^CloseApplications=yes\s*$' -or
    $installerDefinition -notmatch '(?m)^RestartApplications=no\s*$') {
    throw 'Installer must request normal closure, never force it, and leave applications closed after an upgrade.'
}
if ($installerDefinition -notmatch '(?ms)^\[Code\]\s*.*?function PrepareToInstall\(var NeedsRestart: Boolean\): String;.*?InstallerExit.*?SetEvent') {
    throw 'Installer must request an orderly application exit before replacing installed files.'
}
if ($installerDefinition -notmatch "(?ms)WaitForSingleObject\(InstanceMutex,\s*20000\);.*?else\s+begin\s+Result\s*:=\s*'[^']+';") {
    throw 'Installer must return an error rather than continuing if the application is still running.'
}
if ($installerDefinition -match '\bExec\s*\(\s*ExpandConstant\s*\(\s*''\{app\}\\LLMGateway\.exe''') {
    throw 'Installer shutdown must not launch the installed executable: older versions do not recognize the shutdown argument.'
}
$installerPayloadEntries = [regex]::Matches($installerDefinition, '(?m)^Source:\s*"\{#AppSource\}\\\*";[^\r\n]*')
if ($installerPayloadEntries.Count -ne 1 -or $installerPayloadEntries[0].Value -notmatch 'Excludes:\s*"\*\.pdb"') {
    throw 'Installer payload must exclude PDB symbol files while preserving all runtime files.'
}
$installDeleteSection = [regex]::Match($installerDefinition, '(?ms)^\[InstallDelete\]\s*(?<content>.*?)(?=^\[|\z)')
if (-not $installDeleteSection.Success -or $installDeleteSection.Groups['content'].Value -match '(?m)\bName:\s*"[^"\r\n]*[*?]') {
    throw 'Installer must define exact obsolete payload deletions without wildcard paths.'
}
$expectedObsoleteFiles = @(
    'App.xbf',
    'InspirationPage.xbf',
    'InspirationWindow.xbf',
    'MainPage.xbf',
    'MainWindow.xbf',
    'OAuthQuotaReferenceView.xbf',
    'ProjectMemoryPage.xbf',
    'SidebarCostPage.xbf',
    'SidebarCostQuotaCard.xbf',
    'SidebarFilesPage.xbf',
    'SkillsPage.xbf',
    'LLMGateway.pri',
    'onnxruntime.dll',
    'DirectML.dll',
    'LLMGateway.pdb',
    'LLMGateway.Core.pdb',
    'LLMGateway.Infrastructure.pdb',
    'LLMGateway.Providers.pdb',
    'LLMGateway.Server.pdb'
)
$actualObsoleteFiles = @([regex]::Matches($installDeleteSection.Groups['content'].Value, '(?m)^Type:\s*files;\s*Name:\s*"\{app\}\\([^"\r\n]+)"\s*$') | ForEach-Object { $_.Groups[1].Value })
if ($actualObsoleteFiles.Count -ne $expectedObsoleteFiles.Count -or
    (@($actualObsoleteFiles | Sort-Object) -join "`n") -ne (@($expectedObsoleteFiles | Sort-Object) -join "`n")) {
    throw 'Installer [InstallDelete] must match the exact obsolete XAML/ONNX/DirectML/PDB file allowlist.'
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

$stagingRoot = [System.IO.Path]::GetFullPath((Join-Path $artifactsRoot 'installer-staging')).TrimEnd('\')
$stagingPrefix = $stagingRoot + '\'
$stageName = "LLMGateway-Installer-$version-$Architecture-$([Guid]::NewGuid().ToString('N'))"
$stageDirectory = [System.IO.Path]::GetFullPath((Join-Path $stagingRoot $stageName))
Assert-PathIsChildOf -Root $artifactsRoot -Candidate $stagingRoot -Description 'Installer staging root'
Assert-PathIsChildOf -Root $stagingRoot -Candidate $stageDirectory -Description 'Installer stage directory'
if (-not $stageDirectory.StartsWith($stagingPrefix, [System.StringComparison]::OrdinalIgnoreCase) -or
    [System.IO.Path]::GetFileName($stageDirectory) -ne $stageName -or
    $stageName -notmatch '^LLMGateway-Installer-\d+\.\d+\.\d+-(x64|arm64)-[0-9a-f]{32}$') {
    throw 'Refusing to use a staging path outside artifacts/installer-staging or with an unexpected name.'
}
if (Test-Path -LiteralPath $stagingRoot) {
    Assert-DirectoryWithoutReparsePoint -Path $stagingRoot
} else {
    New-Item -ItemType Directory -Path $stagingRoot -Force | Out-Null
    Assert-DirectoryWithoutReparsePoint -Path $stagingRoot
}
if (Test-Path -LiteralPath $stageDirectory) {
    throw "The unique installer staging directory already exists: $stageDirectory"
}

$previousVersionEnv = $env:LLMGATEWAY_PRODUCT_VERSION
$previousSourceEnv = $env:LLMGATEWAY_APP_SOURCE
$previousOutputEnv = $env:LLMGATEWAY_OUTPUT_DIR
$previousFilenameEnv = $env:LLMGATEWAY_OUTPUT_FILENAME
$previousMsbuildNodeReuse = $env:MSBUILDDISABLENODEREUSE
$previousMsbuildServer = $env:DOTNET_CLI_USE_MSBUILD_SERVER
$previousInstallerArchitectureEnv = $env:LLMGATEWAY_INSTALLER_ARCHITECTURE
$stageDirectoryCreated = $false
$bundleWork = "$stageDirectory-fluent"
$bundleWorkCreated = $false
$previousSharedEnv = $env:LLMGATEWAY_SHARED_BUNDLE

try {
    $env:LLMGATEWAY_SHARED_BUNDLE = '0'
    $env:MSBUILDDISABLENODEREUSE = '1'
    $env:DOTNET_CLI_USE_MSBUILD_SERVER = '0'
    New-Item -ItemType Directory -Path $stageDirectory | Out-Null
    $stageDirectoryCreated = $true
    Assert-DirectoryWithoutReparsePoint -Path $stageDirectory
    $outputDirectory = Split-Path -Parent $resolvedOutput
    Assert-InstallerOutputPath -RepositoryRoot $repo -ReleaseRoot $releaseRoot -OutputPath $resolvedOutput
    New-Item -ItemType Directory -Path $outputDirectory -Force | Out-Null
    Assert-InstallerOutputPath -RepositoryRoot $repo -ReleaseRoot $releaseRoot -OutputPath $resolvedOutput

    $appProject = Join-Path $repo 'src\LLMGateway.App\LLMGateway.App.csproj'
    # Restore and publish must agree on the build properties that select runtime packs.
    $packageProperties = @(
        '-p:Configuration=Release',
        "-p:Platform=$msBuildPlatform",
        "-p:PlatformTarget=$msBuildPlatform",
        '-p:WindowsPackageType=None',
        '-p:WindowsAppSDKSelfContained=true',
        '-p:SelfContained=true',
        '-p:PublishReadyToRun=true',
        '-p:PublishTrimmed=false',
        '-p:EnableMsixTooling=false'
    )
    if (-not [string]::IsNullOrWhiteSpace($MicrosoftToDoClientId)) {
        $packageProperties += "-p:MicrosoftToDoClientId=$MicrosoftToDoClientId"
    }

    $companionProject = Join-Path $repo 'tools\LLMGateway.AgentProgress\LLMGateway.AgentProgress.csproj'
    $companionProperties = @(
        '-p:Configuration=Release', "-p:Platform=$msBuildPlatform", "-p:PlatformTarget=$msBuildPlatform",
        '-p:SelfContained=true', '-p:PublishReadyToRun=true', '-p:PublishTrimmed=false'
    )
    if (-not $SkipRestore) {
        $companionRestore = @('restore', $companionProject, '--configfile', (Join-Path $repo 'NuGet.Config'),
            '-r', $runtimeIdentifier) + $companionProperties
        Invoke-ProjectScopedCommand -RepositoryRoot $repo -FilePath 'dotnet' -ArgumentList $companionRestore
        $restoreArgs = @(
            'restore', $appProject,
            '--configfile', (Join-Path $repo 'NuGet.Config'),
            '-r', $runtimeIdentifier
        ) + $packageProperties
        Invoke-ProjectScopedCommand -RepositoryRoot $repo -FilePath 'dotnet' -ArgumentList $restoreArgs
    }

    $publishArgs = @(
        'publish', $appProject,
        '-r', $runtimeIdentifier,
        '--no-restore',
        "-o:$stageDirectory"
    ) + $packageProperties
    Invoke-ProjectScopedCommand -RepositoryRoot $repo -FilePath 'dotnet' -ArgumentList $publishArgs

    # Place the companion beside the existing self-contained App runtime, never over it.
    $companionStage = Join-Path $stageDirectory 'agent-progress-staging'
    Assert-PathIsChildOf -Root $stageDirectory -Candidate $companionStage -Description 'Agent progress staging'
    if (Test-Path -LiteralPath $companionStage) { throw 'Agent progress staging already exists.' }
    New-Item -ItemType Directory -Path $companionStage | Out-Null
    Assert-DirectoryWithoutReparsePoint -Path $companionStage
    $companionPublish = @('publish', $companionProject, '-r', $runtimeIdentifier,
        '--no-restore', "-o:$companionStage", '-warnaserror:CS8012') + $companionProperties
    Invoke-ProjectScopedCommand -RepositoryRoot $repo -FilePath 'dotnet' -ArgumentList $companionPublish

    $companionFiles = @('lg-progress.exe', 'lg-progress.dll', 'lg-progress.deps.json', 'lg-progress.runtimeconfig.json')
    $companionPayload = @(Get-ChildItem -LiteralPath $companionStage -File -Recurse -Force)
    foreach ($item in $companionPayload) {
        if (($item.Attributes -band [System.IO.FileAttributes]::ReparsePoint) -ne 0) {
            throw 'Agent progress publish unexpectedly contains a reparse point.'
        }
        $relative = $item.FullName.Substring($companionStage.Length + 1)
        if ($companionFiles -contains $relative -or $item.Extension -ieq '.pdb') { continue }
        $shared = Join-Path $stageDirectory $relative
        if (-not (Test-Path -LiteralPath $shared -PathType Leaf)) {
            throw "Desktop payload lacks companion runtime dependency $relative."
        }
        if ((Get-FileHash -LiteralPath $shared).Hash -ne (Get-FileHash -LiteralPath $item.FullName).Hash) {
            throw "Agent progress and desktop shared payloads disagree on $relative."
        }
    }
    foreach ($file in $companionFiles) {
        $source = Join-Path $companionStage $file
        $dest = Join-Path $stageDirectory $file
        if (-not (Test-Path -LiteralPath $source -PathType Leaf) -or (Test-Path -LiteralPath $dest)) {
            throw "Cannot add companion file $file without overwriting existing payload."
        }
        Copy-Item -LiteralPath $source -Destination $dest
        if ((Get-FileHash -LiteralPath $source).Hash -ne (Get-FileHash -LiteralPath $dest).Hash) {
            throw "Staged agent progress file failed SHA-256 verification: $file."
        }
    }
    $resolvedCompanion = (Resolve-Path -LiteralPath $companionStage).Path
    if (-not [string]::Equals($resolvedCompanion, (Join-Path $stageDirectory 'agent-progress-staging'),
            [System.StringComparison]::OrdinalIgnoreCase)) { throw 'Unexpected resolved companion staging path.' }
    Assert-DirectoryWithoutReparsePoint -Path $resolvedCompanion
    $companionReparse = Get-ChildItem -LiteralPath $resolvedCompanion -Force -Recurse |
        Where-Object { ($_.Attributes -band [System.IO.FileAttributes]::ReparsePoint) -ne 0 } |
        Select-Object -First 1
    if ($null -ne $companionReparse) { throw 'Refusing to clean companion staging containing reparse points.' }
    Remove-Item -LiteralPath $resolvedCompanion -Recurse -Force

    foreach ($requiredResource in @('MainPage.xbf', 'ProjectMemoryPage.xbf', 'LLMGateway.pri', 'Assets/AppIcon.ico',
            'Assets/Fonts/MiSansVF.ttf', 'ThirdPartyNotices/MiSans-LICENSE.pdf', 'SidebarTerminalPage.xbf',
            'Assets/Terminal/index.html', 'Assets/Terminal/terminal.js', 'Assets/Terminal/xterm.js',
            'Assets/Terminal/xterm.css', 'Assets/Terminal/addon-fit.js', 'Assets/Terminal/VENDORING.md',
            'Assets/Terminal/LICENSE-xterm.txt', 'Assets/Terminal/LICENSE-addon-fit.txt')) {
        $resourcePath = Join-Path $stageDirectory $requiredResource
        if (-not (Test-Path -LiteralPath $resourcePath -PathType Leaf)) {
            throw "Published app is missing UI resource $requiredResource."
        }
        if ((Get-Item -LiteralPath $resourcePath).Length -le 0) {
            throw "Published UI resource $requiredResource is empty."
        }
    }
    $publishedProjectMemoryPage = Get-Item -LiteralPath (Join-Path $stageDirectory 'ProjectMemoryPage.xbf')
    $projectMemorySource = Get-Item -LiteralPath (Join-Path $repo 'src\LLMGateway.App\ProjectMemoryPage.xaml')
    if ($publishedProjectMemoryPage.LastWriteTimeUtc -lt $projectMemorySource.LastWriteTimeUtc) {
        throw 'Published ProjectMemoryPage.xbf is older than its XAML source; refusing to build an installer with stale UI resources.'
    }
    $publishedMainPage = Get-Item -LiteralPath (Join-Path $stageDirectory 'MainPage.xbf')
    $mainPageSource = Get-Item -LiteralPath (Join-Path $repo 'src\LLMGateway.App\MainPage.xaml')
    if ($publishedMainPage.LastWriteTimeUtc -lt $mainPageSource.LastWriteTimeUtc) {
        throw 'Published MainPage.xbf is older than its XAML source; refusing to build an installer with stale UI resources.'
    }
    & $validateScript -PublishDirectory $stageDirectory -Architecture $Architecture -RequireAgentProgress

    $env:LLMGATEWAY_PRODUCT_VERSION = $version
    $env:LLMGATEWAY_INSTALLER_ARCHITECTURE = $installerArchitecture
    $env:LLMGATEWAY_APP_SOURCE = $stageDirectory
    $env:LLMGATEWAY_OUTPUT_DIR = $outputDirectory
    $env:LLMGATEWAY_OUTPUT_FILENAME = [System.IO.Path]::GetFileNameWithoutExtension($resolvedOutput)
    Assert-InstallerOutputPath -RepositoryRoot $repo -ReleaseRoot $releaseRoot -OutputPath $resolvedOutput
    if ($LegacyInno) {
        Invoke-ProjectScopedCommand -RepositoryRoot $repo -FilePath $compiler -ArgumentList @('/Qp', $installerScript)
    } else {
        Assert-PathIsChildOf -Root $stagingRoot -Candidate $bundleWork -Description 'Fluent bundle work directory'
        New-Item -ItemType Directory -Path $bundleWork | Out-Null
        $bundleWorkCreated = $true
        Build-FluentInstallerBundle -RepositoryRoot $repo -InnoCompiler $compiler -InnoScript $installerScript `
            -Payload $stageDirectory -Work $bundleWork -Output $resolvedOutput -Platform $msBuildPlatform `
            -RuntimeIdentifier $runtimeIdentifier -Version $version -VersionFourPart $versionFourPart
    }

    $setupFile = $resolvedOutput
    if (-not (Test-Path -LiteralPath $setupFile -PathType Leaf)) {
        throw "Inno Setup completed but the versioned installer was not found under $outputDirectory."
    }

    $setupInfo = Get-Item -LiteralPath $setupFile
    $expectedFileVersion = $versionFourPart
    if ($setupInfo.VersionInfo.FileVersion.Trim() -ne $expectedFileVersion) {
        throw "Installer FileVersion is '$($setupInfo.VersionInfo.FileVersion)', expected '$expectedFileVersion'."
    }
    $hash = (Get-FileHash -LiteralPath $setupFile -Algorithm SHA256).Hash
    Write-Host "Built version-bound LLM Gateway installer: $setupFile"
    Write-Host "Architecture: $Architecture ($runtimeIdentifier)"
    Write-Host "Version: $version ($expectedFileVersion); SHA-256: $hash"
    Write-Host 'The installer was compiled only; it was not run or installed.'
} finally {
    $env:LLMGATEWAY_SHARED_BUNDLE = $previousSharedEnv
    $env:LLMGATEWAY_PRODUCT_VERSION = $previousVersionEnv
    $env:LLMGATEWAY_APP_SOURCE = $previousSourceEnv
    $env:LLMGATEWAY_OUTPUT_DIR = $previousOutputEnv
    $env:LLMGATEWAY_OUTPUT_FILENAME = $previousFilenameEnv
    $env:LLMGATEWAY_INSTALLER_ARCHITECTURE = $previousInstallerArchitectureEnv
    $env:MSBUILDDISABLENODEREUSE = $previousMsbuildNodeReuse
    $env:DOTNET_CLI_USE_MSBUILD_SERVER = $previousMsbuildServer

    if ($bundleWorkCreated -and (Test-Path -LiteralPath $bundleWork)) {
        try {
            Assert-DirectoryWithoutReparsePoint -Path $stagingRoot
            Assert-DirectoryWithoutReparsePoint -Path $bundleWork
            $resolvedBundle = (Resolve-Path -LiteralPath $bundleWork).Path
            Assert-PathIsChildOf -Root $stagingRoot -Candidate $resolvedBundle -Description 'Fluent cleanup target'
            if ($resolvedBundle -ne $bundleWork -or (Get-ChildItem -LiteralPath $resolvedBundle -Force -Recurse -Attributes ReparsePoint | Select-Object -First 1)) {
                throw 'Unexpected Fluent bundle work tree.'
            }
            Remove-Item -LiteralPath $resolvedBundle -Recurse -Force
        } catch { Write-Warning "Fluent bundle cleanup skipped: $($_.Exception.Message)" }
    }

    if ($KeepStaging -and $stageDirectoryCreated -and (Test-Path -LiteralPath $stageDirectory)) {
        Write-Host "Installer staging retained at: $stageDirectory"
    } elseif ($stageDirectoryCreated -and (Test-Path -LiteralPath $stageDirectory)) {
        try {
            Assert-DirectoryWithoutReparsePoint -Path $artifactsRoot
            Assert-DirectoryWithoutReparsePoint -Path $stagingRoot
            Assert-DirectoryWithoutReparsePoint -Path $stageDirectory
            $resolvedStagingRoot = (Resolve-Path -LiteralPath $stagingRoot).Path.TrimEnd('\')
            $resolvedStage = (Resolve-Path -LiteralPath $stageDirectory).Path.TrimEnd('\')
            if (-not $resolvedStage.StartsWith(($resolvedStagingRoot + '\'), [System.StringComparison]::OrdinalIgnoreCase) -or
                [System.IO.Path]::GetFileName($resolvedStage) -ne $stageName) {
                throw "Resolved staging path is outside the expected installer staging root: $resolvedStage"
            }

            $nestedReparsePoint = Get-ChildItem -LiteralPath $resolvedStage -Force -Recurse -ErrorAction Stop |
                Where-Object { ($_.Attributes -band [System.IO.FileAttributes]::ReparsePoint) -ne 0 } |
                Select-Object -First 1
            if ($nestedReparsePoint) {
                throw "Staging tree contains a reparse point: $($nestedReparsePoint.FullName)"
            }
            Remove-Item -LiteralPath $resolvedStage -Recurse -Force
        } catch {
            Write-Warning "Installer staging cleanup skipped: $($_.Exception.Message)"
        }
    }
}
