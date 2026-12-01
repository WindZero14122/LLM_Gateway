$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'InstallerPolicy.ps1')

$script:Assertions = 0
function Assert-Condition {
    param([bool]$Condition, [string]$Message)
    if (-not $Condition) { throw $Message }
    $script:Assertions++
}

function Assert-Rejected {
    param([scriptblock]$Action, [string]$Message)
    $rejected = $false
    try { & $Action } catch { $rejected = $true }
    Assert-Condition -Condition $rejected -Message $Message
}

$temporaryRoot = Join-Path ([System.IO.Path]::GetTempPath()) "LLMGateway-InstallerPolicy-$([Guid]::NewGuid().ToString('N'))"
$releaseRoot = Join-Path $temporaryRoot 'Release'
New-Item -ItemType Directory -Path $releaseRoot -Force | Out-Null

$script:OriginalPathItemLookup = (Get-Command Get-OptionalFileSystemItem -CommandType Function).ScriptBlock
$script:SyntheticPathItems = [System.Collections.Generic.Dictionary[string, object]]::new([System.StringComparer]::OrdinalIgnoreCase)
function Get-OptionalFileSystemItem {
    param([Parameter(Mandatory = $true)][string]$Path)
    if ($script:SyntheticPathItems.ContainsKey($Path)) {
        return $script:SyntheticPathItems[$Path]
    }
    return (& $script:OriginalPathItemLookup -Path $Path)
}

try {
    $validOutput = Join-Path $releaseRoot 'nested\setup.exe'
    $validatedOutput = Assert-InstallerOutputPath -RepositoryRoot $temporaryRoot -ReleaseRoot $releaseRoot -OutputPath $validOutput
    Assert-Condition -Condition ($validatedOutput -eq [System.IO.Path]::GetFullPath($validOutput)) -Message 'A normal nested Release output was rejected or changed.'

    Assert-Rejected -Action {
        Assert-InstallerOutputPath -RepositoryRoot $temporaryRoot -ReleaseRoot $releaseRoot -OutputPath (Join-Path $temporaryRoot 'outside.exe')
    } -Message 'An output outside Release was accepted.'

    $syntheticParent = Join-Path $releaseRoot 'synthetic-parent'
    New-Item -ItemType Directory -Path $syntheticParent -Force | Out-Null
    $script:SyntheticPathItems[$syntheticParent] = [pscustomobject]@{
        Attributes = [System.IO.FileAttributes]::ReparsePoint
        PSIsContainer = $true
    }
    Assert-Rejected -Action {
        Assert-InstallerOutputPath -RepositoryRoot $temporaryRoot -ReleaseRoot $releaseRoot -OutputPath (Join-Path $syntheticParent 'setup.exe')
    } -Message 'A reparse point in an output parent was accepted.'
    $script:SyntheticPathItems.Remove($syntheticParent) | Out-Null

    $syntheticTarget = Join-Path $releaseRoot 'setup.exe'
    $script:SyntheticPathItems[$syntheticTarget] = [pscustomobject]@{
        Attributes = [System.IO.FileAttributes]::ReparsePoint
        PSIsContainer = $false
    }
    Assert-Rejected -Action {
        Assert-InstallerOutputPath -RepositoryRoot $temporaryRoot -ReleaseRoot $releaseRoot -OutputPath $syntheticTarget
    } -Message 'A reparse point at the existing output target was accepted.'
    $script:SyntheticPathItems.Remove($syntheticTarget) | Out-Null

    $script:SyntheticPathItems[$releaseRoot] = [pscustomobject]@{
        Attributes = [System.IO.FileAttributes]::ReparsePoint
        PSIsContainer = $true
    }
    Assert-Rejected -Action {
        Assert-InstallerOutputPath -RepositoryRoot $temporaryRoot -ReleaseRoot $releaseRoot -OutputPath (Join-Path $releaseRoot 'setup.exe')
    } -Message 'A reparse point at Release was accepted.'
    $script:SyntheticPathItems.Remove($releaseRoot) | Out-Null

    $regularOutput = Join-Path $releaseRoot 'regular.exe'
    [System.IO.File]::WriteAllText($regularOutput, 'synthetic installer placeholder')
    Assert-InstallerOutputPath -RepositoryRoot $temporaryRoot -ReleaseRoot $releaseRoot -OutputPath $regularOutput | Out-Null
    Assert-Condition -Condition $true -Message 'A normal existing output target was rejected.'

    $fileParent = Join-Path $releaseRoot 'not-a-directory'
    [System.IO.File]::WriteAllText($fileParent, 'synthetic parent')
    Assert-Rejected -Action {
        Assert-InstallerOutputPath -RepositoryRoot $temporaryRoot -ReleaseRoot $releaseRoot -OutputPath (Join-Path $fileParent 'setup.exe')
    } -Message 'A non-directory output parent was accepted.'

    $installerPath = Join-Path $PSScriptRoot '..\installer\LLMGateway.iss'
    $definition = Get-Content -LiteralPath $installerPath -Raw
    Assert-InstallerSetupSemantics -Definition $definition
    Assert-Condition -Condition $true -Message 'Installer setup semantics were rejected.'

    $invalidDefinitions = @(
        $definition.Replace('AppId={{A4DD2E28-7463-4C51-9C6B-2B4171495BC2}', 'AppId={{00000000-0000-0000-0000-000000000000}'),
        $definition.Replace('DefaultDirName={localappdata}\Programs\LLMGateway', 'DefaultDirName={autopf}\LLMGateway'),
        $definition.Replace('DisableDirPage=no', 'DisableDirPage=yes'),
        $definition.Replace('DisableDirPage=no', "DisableDirPage=no`r`nDisableDirPage=yes")
    )
    foreach ($invalidDefinition in $invalidDefinitions) {
        Assert-Rejected -Action { Assert-InstallerSetupSemantics -Definition $invalidDefinition } -Message 'An invalid or duplicate installer setup setting was accepted.'
    }

    foreach ($sourcePath in @(
        (Join-Path $PSScriptRoot 'Build-Installer.ps1'),
        (Join-Path $PSScriptRoot 'InstallerPolicy.ps1'),
        (Join-Path $PSScriptRoot 'Test-InstallerPolicy.ps1')
    )) {
        $tokens = $null
        $parseErrors = $null
        [System.Management.Automation.Language.Parser]::ParseFile($sourcePath, [ref]$tokens, [ref]$parseErrors) | Out-Null
        if ($parseErrors.Count -gt 0) {
            throw "PowerShell syntax validation failed for ${sourcePath}: $($parseErrors[0].Message)"
        }
        $script:Assertions++
    }

    Write-Host "Installer policy checks passed: $script:Assertions assertions. Reparse cases used synthetic filesystem metadata; no links or compiled installers were created."
} finally {
    if (Test-Path -LiteralPath $temporaryRoot) {
        $resolvedTemporaryRoot = [System.IO.Path]::GetFullPath((Resolve-Path -LiteralPath $temporaryRoot).Path).TrimEnd('\')
        $expectedTemporaryRoot = [System.IO.Path]::GetFullPath([System.IO.Path]::GetTempPath()).TrimEnd('\')
        if (-not $resolvedTemporaryRoot.StartsWith(($expectedTemporaryRoot + '\'), [System.StringComparison]::OrdinalIgnoreCase)) {
            throw "Refusing to remove unexpected installer policy test path: $resolvedTemporaryRoot"
        }
        Remove-Item -LiteralPath $resolvedTemporaryRoot -Recurse -Force
    }
}
