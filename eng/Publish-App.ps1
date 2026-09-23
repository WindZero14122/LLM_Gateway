[CmdletBinding()]
param(
    [string]$Output,
    [switch]$SkipRestore
)

$ErrorActionPreference = 'Stop'
$buildScript = Join-Path $PSScriptRoot 'Build-Installer.ps1'
$arguments = @{}
if (-not [string]::IsNullOrWhiteSpace($Output)) { $arguments.Output = $Output }
if ($SkipRestore) { $arguments.SkipRestore = $true }

& $buildScript @arguments
