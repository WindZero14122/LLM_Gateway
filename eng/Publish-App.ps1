[CmdletBinding()]
param(
    [ValidateSet('x64', 'arm64')]
    [string]$Architecture = 'x64',
    [string]$Output,
    [switch]$SkipRestore
)

$ErrorActionPreference = 'Stop'
$buildScript = Join-Path $PSScriptRoot 'Build-Installer.ps1'
$arguments = @{}
if (-not [string]::IsNullOrWhiteSpace($Architecture)) { $arguments.Architecture = $Architecture }
if (-not [string]::IsNullOrWhiteSpace($Output)) { $arguments.Output = $Output }
if ($SkipRestore) { $arguments.SkipRestore = $true }

& $buildScript @arguments
