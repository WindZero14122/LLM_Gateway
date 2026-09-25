[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)]
    [ValidatePattern('^(?:[0-9a-fA-F]{40}|[0-9a-fA-F]{64})$')]
    [string]$UploadedCommit,

    [Parameter(Mandatory = $true)]
    [string]$Branch,

    [switch]$Apply
)

$ErrorActionPreference = 'Stop'
$repoRoot = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$artifactRoot = [System.IO.Path]::GetFullPath((Join-Path $repoRoot 'artifacts')).TrimEnd('\')
$artifactPrefix = $artifactRoot + '\'

function Get-VerifiedRemoteCommit {
    param(
        [Parameter(Mandatory = $true)]
        [string]$ExpectedCommit,

        [Parameter(Mandatory = $true)]
        [string]$TargetBranch
    )

    & git -C $repoRoot check-ref-format --branch $TargetBranch *> $null
    if ($LASTEXITCODE -ne 0) {
        throw "Invalid Git branch name: $TargetBranch"
    }

    $ref = "refs/heads/$TargetBranch"
    $remoteOutput = @(& git -C $repoRoot ls-remote --exit-code --heads origin $ref 2>&1)
    if ($LASTEXITCODE -ne 0 -or $remoteOutput.Count -ne 1) {
        throw "Could not verify origin/$TargetBranch. No installers were changed."
    }

    $remoteFields = ([string]$remoteOutput[0]).Trim() -split '\s+'
    if ($remoteFields.Count -lt 2 -or $remoteFields[1] -cne $ref) {
        throw "GitHub did not return the exact branch ref $ref. No installers were changed."
    }

    if ($remoteFields[0] -ine $ExpectedCommit) {
        throw "Uploaded commit does not match origin/$TargetBranch (remote: $($remoteFields[0])). No installers were changed."
    }

    return $remoteFields[0]
}

if (-not (Test-Path -LiteralPath $artifactRoot -PathType Container)) {
    throw "Installer directory does not exist: $artifactRoot"
}

$artifactDirectory = Get-Item -LiteralPath $artifactRoot -Force
if (($artifactDirectory.Attributes -band [System.IO.FileAttributes]::ReparsePoint) -ne 0) {
    throw "Refusing to prune through a linked artifacts directory: $artifactRoot"
}

# Require a live remote match before even presenting candidates. A failed or
# unavailable GitHub check must never be interpreted as permission to prune.
$verifiedCommit = Get-VerifiedRemoteCommit -ExpectedCommit $UploadedCommit -TargetBranch $Branch

$installers = @(
    foreach ($file in Get-ChildItem -LiteralPath $artifactRoot -File -Filter 'LLMGateway-Setup-*.exe') {
        if ($file.Name -notmatch '^LLMGateway-Setup-(\d+\.\d+\.\d+)\.exe$') {
            throw "Unexpected installer filename; refusing to guess its age: $($file.FullName)"
        }

        [PSCustomObject]@{
            Version = [version]$Matches[1]
            Path    = [System.IO.Path]::GetFullPath($file.FullName)
            Name    = $file.Name
        }
    }
) | Sort-Object -Property Version -Descending

if ($installers.Count -le 2) {
    Write-Output "Verified origin/$Branch at $verifiedCommit. There are only $($installers.Count) installer(s); nothing to prune."
    return
}

$keep = @($installers | Select-Object -First 2)
$remove = @($installers | Select-Object -Skip 2)

Write-Output "Verified origin/$Branch at $verifiedCommit."
Write-Output "Keeping: $($keep.Name -join ', ')"
Write-Output 'Older installers to move to the Recycle Bin:'
$remove | ForEach-Object { Write-Output "  $($_.Path)" }

if (-not $Apply) {
    Write-Output 'Preview only. Re-run with -Apply after confirming the uploaded commit to move these files to the Recycle Bin.'
    return
}

# Re-check immediately before the filesystem change in case the branch moved.
$verifiedCommit = Get-VerifiedRemoteCommit -ExpectedCommit $UploadedCommit -TargetBranch $Branch
Add-Type -AssemblyName Microsoft.VisualBasic

foreach ($installer in $remove) {
    $resolvedFile = (Resolve-Path -LiteralPath $installer.Path).Path
    if (-not $resolvedFile.StartsWith($artifactPrefix, [System.StringComparison]::OrdinalIgnoreCase)) {
        throw "Refusing to move a file outside the artifacts directory: $resolvedFile"
    }

    $fileItem = Get-Item -LiteralPath $resolvedFile -Force
    if ($fileItem.PSIsContainer -or
        ($fileItem.Attributes -band [System.IO.FileAttributes]::ReparsePoint) -ne 0 -or
        $fileItem.DirectoryName -ine $artifactRoot) {
        throw "Refusing to move an unexpected target: $resolvedFile"
    }

    [Microsoft.VisualBasic.FileIO.FileSystem]::DeleteFile(
        $resolvedFile,
        [Microsoft.VisualBasic.FileIO.UIOption]::OnlyErrorDialogs,
        [Microsoft.VisualBasic.FileIO.RecycleOption]::SendToRecycleBin
    )
    Write-Output "Moved to Recycle Bin: $($installer.Name)"
}
