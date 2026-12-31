[CmdletBinding()]
param(
    [string]$PublishDirectory,
    [ValidateSet('x64', 'arm64')]
    [string]$Architecture,
    [switch]$RequireAgentProgress
)

$ErrorActionPreference = 'Stop'
$repo = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$versionProps = [xml](Get-Content -LiteralPath (Join-Path $repo 'Directory.Build.props') -Raw)
$expectedVersion = [string]$versionProps.Project.PropertyGroup.ProductVersion
$expectedFourPart = [string]$versionProps.Project.PropertyGroup.ProductVersionFourPart
if ([string]::IsNullOrWhiteSpace($expectedVersion) -or [string]::IsNullOrWhiteSpace($expectedFourPart)) {
    throw 'Directory.Build.props must declare ProductVersion and ProductVersionFourPart.'
}

[xml]$appProject = Get-Content (Join-Path $repo 'src\LLMGateway.App\LLMGateway.App.csproj')
[xml]$serverProject = Get-Content (Join-Path $repo 'src\LLMGateway.Server\LLMGateway.Server.csproj')
[xml]$packageManifest = Get-Content (Join-Path $repo 'src\LLMGateway.App\Package.appxmanifest')

# The production app uses the WinUI component package rather than the full
# Windows App SDK metapackage. Keep the remaining component versions aligned to
# the versions selected by metapackage 2.3.1, and prevent AI/ML payloads from
# re-entering the self-contained publish output unnoticed.
$appSdkReferences = @{}
foreach ($itemGroup in @($appProject.Project.ItemGroup)) {
    foreach ($packageReference in @($itemGroup.PackageReference)) {
        if ($null -eq $packageReference) { continue }
        $packageId = [string]$packageReference.Include
        if ($packageId.StartsWith('Microsoft.WindowsAppSDK', [System.StringComparison]::OrdinalIgnoreCase)) {
            $appSdkReferences[$packageId] = [string]$packageReference.Version
        }
    }
}
$expectedAppSdkReferences = [ordered]@{
    'Microsoft.WindowsAppSDK.WinUI' = '2.3.0'
    'Microsoft.WindowsAppSDK.Foundation' = '2.3.5'
    'Microsoft.WindowsAppSDK.InteractiveExperiences' = '2.1.3'
    'Microsoft.WindowsAppSDK.Runtime' = '2.3.1'
}
if ($appSdkReferences.ContainsKey('Microsoft.WindowsAppSDK')) {
    throw 'The production app must not reference the full Microsoft.WindowsAppSDK metapackage; review the component-only publish gate before changing this.'
}
foreach ($packageId in $expectedAppSdkReferences.Keys) {
    if (-not $appSdkReferences.ContainsKey($packageId) -or $appSdkReferences[$packageId] -ne $expectedAppSdkReferences[$packageId]) {
        throw "The production app must reference $packageId $($expectedAppSdkReferences[$packageId]) to keep the Windows App SDK 2.3.1 component graph aligned."
    }
}
foreach ($unusedComponent in @('Microsoft.WindowsAppSDK.AI', 'Microsoft.WindowsAppSDK.ML', 'Microsoft.WindowsAppSDK.Widgets', 'Microsoft.WindowsAppSDK.DWrite')) {
    if ($appSdkReferences.ContainsKey($unusedComponent)) {
        throw "The production app directly references unused Windows App SDK component $unusedComponent. Reassess its runtime payload before publishing."
    }
}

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
    foreach ($relativePath in @(
        'tools\gemini-dev\gateway_dev.py',
        'tools\gemini-dev\dev_review.py',
        'tools\gemini-dev\dev_workspace.py',
        'tools\gemini-dev\WORKFLOW.md',
        'tools\gemini-dev\fixtures\baseline.xml',
        'tools\gemini-dev\fixtures\candidate.xml')) {
        $path = Join-Path $PublishDirectory $relativePath
        if (-not (Test-Path -LiteralPath $path -PathType Leaf) -or (Get-Item -LiteralPath $path).Length -le 0) {
            throw "Desktop installer payload lacks Gemini developer tools file $relativePath."
        }
    }
    if ($RequireAgentProgress) {
        foreach ($name in @('lg-progress.exe', 'lg-progress.dll', 'lg-progress.deps.json', 'lg-progress.runtimeconfig.json')) {
            $path = Join-Path $PublishDirectory $name
            if (-not (Test-Path -LiteralPath $path -PathType Leaf) -or (Get-Item -LiteralPath $path).Length -le 0) {
                throw "Desktop installer payload lacks companion file $name."
            }
        }
        $companion = Get-Content -LiteralPath (Join-Path $PublishDirectory 'lg-progress.runtimeconfig.json') -Raw | ConvertFrom-Json
        $desktop = Get-Content -LiteralPath (Join-Path $PublishDirectory 'LLMGateway.runtimeconfig.json') -Raw | ConvertFrom-Json
        $companionRuntime = @($companion.runtimeOptions.includedFrameworks | Where-Object name -eq 'Microsoft.NETCore.App')
        $desktopRuntime = @($desktop.runtimeOptions.includedFrameworks | Where-Object name -eq 'Microsoft.NETCore.App')
        if ($companionRuntime.Count -ne 1 -or $desktopRuntime.Count -ne 1 -or
            $companionRuntime[0].version -ne $desktopRuntime[0].version) {
            throw 'Agent progress requires the same self-contained .NET runtime as the desktop app.'
        }
    }
    $xbf = @($files | Where-Object Extension -eq '.xbf')
    $pri = @($files | Where-Object Extension -eq '.pri')
    if ($xbf.Count -lt 3) { throw "Publish output contains only $($xbf.Count) XBF files; expected at least 3." }
    if ($pri.Count -lt 1) { throw 'Publish output does not contain a PRI file.' }
    foreach ($requiredRuntimeFile in @('coreclr.dll', 'hostfxr.dll', 'hostpolicy.dll', 'Microsoft.UI.Xaml.dll')) {
        if ($files.Name -notcontains $requiredRuntimeFile) {
            throw "Publish output is missing self-contained runtime file $requiredRuntimeFile."
        }
    }
    foreach ($unusedMlRuntimeFile in @('onnxruntime.dll', 'DirectML.dll')) {
        if ($files.Name -contains $unusedMlRuntimeFile) {
            throw "Publish output unexpectedly contains unused Windows App SDK ML runtime file $unusedMlRuntimeFile. Reassess the component references before publishing."
        }
    }
    if ($files.Name -contains 'LLMGateway.Server.exe') { throw 'Publish output contains embedded server apphost.' }
    if ($files.Name -contains 'LLMGateway.App.exe') { throw 'Publish output contains legacy app entrypoint.' }

    if (-not [string]::IsNullOrWhiteSpace($Architecture)) {
        $expectedMachine = switch ($Architecture) {
            'x64' { 0x8664 }
            'arm64' { 0xAA64 }
            default { throw "Unsupported architecture: $Architecture" }
        }

        function Get-PeMachineType {
            param([Parameter(Mandatory = $true)][string]$Path)
            $stream = [System.IO.File]::OpenRead($Path)
            try {
                $reader = [System.IO.BinaryReader]::new($stream)
                try {
                    if ($stream.Length -lt 0x40) { return $null }
                    $stream.Position = 0x3C
                    $peOffset = $reader.ReadInt32()
                    if ($peOffset -lt 0 -or ($peOffset + 6) -gt $stream.Length) { return $null }
                    $stream.Position = $peOffset
                    if ($reader.ReadUInt32() -ne 0x00004550) { return $null }
                    return $reader.ReadUInt16()
                } finally {
                    $reader.Dispose()
                }
            } finally {
                $stream.Dispose()
            }
        }

        $entryPoint = $files | Where-Object Name -eq 'LLMGateway.exe' | Select-Object -First 1
        if ($null -eq $entryPoint) { throw 'Publish output does not contain LLMGateway.exe.' }
        $entryMachine = Get-PeMachineType -Path $entryPoint.FullName
        if ($entryMachine -ne $expectedMachine) {
            throw ("Publish entry point architecture is 0x{0:X4}, expected 0x{1:X4} for {2}." -f $entryMachine, $expectedMachine, $Architecture)
        }

        $nativeFiles = @('coreclr.dll', 'e_sqlite3.dll', 'Microsoft.UI.Xaml.dll')
        if ($RequireAgentProgress) { $nativeFiles += 'lg-progress.exe' }
        foreach ($requiredNativeFile in $nativeFiles) {
            $nativeFile = $files | Where-Object Name -eq $requiredNativeFile | Select-Object -First 1
            if ($null -eq $nativeFile) { throw "Publish output is missing native file $requiredNativeFile." }
            $machine = Get-PeMachineType -Path $nativeFile.FullName
            if ($machine -ne $expectedMachine) {
                throw ("{0} architecture is 0x{1:X4}, expected 0x{2:X4} for {3}." -f $requiredNativeFile, $machine, $expectedMachine, $Architecture)
            }
        }
    }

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
