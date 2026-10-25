[CmdletBinding()]
param(
    [string]$PublishDirectory,
    [ValidateSet('x64', 'arm64')]
    [string]$Architecture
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
    foreach ($requiredRuntimeFile in @('coreclr.dll', 'hostfxr.dll', 'hostpolicy.dll')) {
        if ($files.Name -notcontains $requiredRuntimeFile) {
            throw "Publish output is missing self-contained runtime file $requiredRuntimeFile."
        }
    }
    if ($files.Name -contains 'LLMGateway.Server.exe') { throw 'Publish output contains embedded server apphost.' }
    if ($files.Name -contains 'LLMGateway.App.exe') { throw 'Publish output contains legacy app entrypoint.' }

    & (Join-Path $PSScriptRoot 'Validate-CodexTitleFeature.ps1') -PublishDirectory $PublishDirectory
    & (Join-Path $PSScriptRoot 'Validate-CodexReplayFeature.ps1') -PublishDirectory $PublishDirectory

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

        foreach ($requiredNativeFile in @('coreclr.dll', 'e_sqlite3.dll')) {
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
