[CmdletBinding()]
param(
    [string]$PublishDirectory,
    [string]$ServerAssemblyPath
)

$ErrorActionPreference = 'Stop'
if ([string]::IsNullOrWhiteSpace($ServerAssemblyPath)) {
    if ([string]::IsNullOrWhiteSpace($PublishDirectory)) {
        throw 'Provide PublishDirectory or ServerAssemblyPath.'
    }
    $ServerAssemblyPath = Join-Path $PublishDirectory 'LLMGateway.Server.dll'
}
if (-not (Test-Path -LiteralPath $ServerAssemblyPath -PathType Leaf)) {
    throw "Codex replay artifact is missing: $ServerAssemblyPath"
}

# Inspect metadata and string literals without loading or executing the artifact.
$bytes = [System.IO.File]::ReadAllBytes($ServerAssemblyPath)
$utf8 = [System.Text.Encoding]::UTF8.GetString($bytes)
$unicode = [System.Text.Encoding]::Unicode.GetString($bytes)
$required = @(
    'ResponsesAgentMessagePortability',
    'NormalizeRequest',
    'TryCreatePortable',
    'OpaqueMessageNotPortable',
    'preserveNativeAgentMessages',
    'ResponsesReplayBlocker',
    'CommandCodeResponsePolicy',
    'RequiresPostToolContinuation',
    'CopyResponsesBodyWithContinuationAsync'
)
$missing = @($required | Where-Object {
    -not $utf8.Contains($_, [System.StringComparison]::Ordinal) -and
    -not $unicode.Contains($_, [System.StringComparison]::Ordinal)
})
if ($missing.Count -gt 0) {
    throw "Codex replay feature is incomplete in '$ServerAssemblyPath'. Missing artifact markers: $($missing -join ', ')."
}
Write-Host 'Codex agent-message replay and CommandCode post-tool continuation are both present in the Server artifact.'
