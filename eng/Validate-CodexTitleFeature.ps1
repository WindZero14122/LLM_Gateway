[CmdletBinding()]
param(
    [string]$PublishDirectory,
    [string]$AppAssemblyPath,
    [string]$CoreAssemblyPath,
    [string]$ServerAssemblyPath
)

$ErrorActionPreference = 'Stop'

if (-not [string]::IsNullOrWhiteSpace($PublishDirectory)) {
    $resolvedDirectory = (Resolve-Path -LiteralPath $PublishDirectory -ErrorAction Stop).Path
    if ([string]::IsNullOrWhiteSpace($AppAssemblyPath)) {
        $AppAssemblyPath = Join-Path $resolvedDirectory 'LLMGateway.dll'
    }
    if ([string]::IsNullOrWhiteSpace($CoreAssemblyPath)) {
        $CoreAssemblyPath = Join-Path $resolvedDirectory 'LLMGateway.Core.dll'
    }
    if ([string]::IsNullOrWhiteSpace($ServerAssemblyPath)) {
        $ServerAssemblyPath = Join-Path $resolvedDirectory 'LLMGateway.Server.dll'
    }
}

function Get-AssemblyTextEncodings {
    param([Parameter(Mandatory = $true)][string]$Path)

    if (-not (Test-Path -LiteralPath $Path -PathType Leaf)) {
        throw "Codex title feature artifact is missing: $Path"
    }

    $bytes = [System.IO.File]::ReadAllBytes($Path)
    return @(
        [System.Text.Encoding]::UTF8.GetString($bytes),
        [System.Text.Encoding]::Unicode.GetString($bytes)
    )
}

function Assert-ArtifactContains {
    param(
        [Parameter(Mandatory = $true)][string]$Path,
        [Parameter(Mandatory = $true)][string[]]$RequiredStrings
    )

    $contents = Get-AssemblyTextEncodings -Path $Path
    $missing = @($RequiredStrings | Where-Object {
        $expected = $_
        -not ($contents | Where-Object { $_.Contains($expected, [System.StringComparison]::Ordinal) })
    })
    if ($missing.Count -gt 0) {
        throw "Codex title feature is incomplete in '$Path'. Missing artifact markers: $($missing -join ', ')."
    }
}

Assert-ArtifactContains -Path $ServerAssemblyPath -RequiredStrings @(
    'CodexThreadTitleMarker',
    'TryWriteMarkedThreadTitleAsync',
    'ClassifyThreadTitleRequest',
    'TryMarkStreamWithResult',
    'CreateFallbackResponse',
    'AllowThreadTitleQuotaFallback',
    'gateway.session_title_metadata_source',
    'local_quota_fallback',
    'ResolveThreadTitleAsync',
    'CodexInternalModelRouteResolver'
)

Assert-ArtifactContains -Path $CoreAssemblyPath -RequiredStrings @(
    'CodexInternalModels',
    'IsThreadTitleModel',
    'CurrentThreadTitle'
)

Assert-ArtifactContains -Path $AppAssemblyPath -RequiredStrings @(
    'CodexSessionTitlePrefixSwitch',
    'CodexSessionTitlePrefixSwitch_Toggled',
    'RefreshCodexSessionTitlePrefixAvailability'
)

Write-Host 'Codex session title marker is present in both the published App and Server assemblies.'
Write-Host 'The hidden native title route and exact title-model guard are present in the published Core and Server assemblies.'
