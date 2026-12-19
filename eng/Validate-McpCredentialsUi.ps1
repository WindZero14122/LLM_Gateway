[CmdletBinding()]
param([switch]$SkipBuild)

$ErrorActionPreference = 'Stop'
$repo = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$project = Join-Path $repo 'tests\LLMGateway.McpCredentialsSmoke\LLMGateway.McpCredentialsSmoke.csproj'
if (-not $SkipBuild) {
    & dotnet build $project -c Release -m:1 -v:minimal
    if ($LASTEXITCODE -ne 0) { throw 'MCP credentials UI smoke build failed.' }
}
$executable = Join-Path $repo 'tests\LLMGateway.McpCredentialsSmoke\bin\Release\net10.0-windows10.0.26100.0\win-x64\LLMGateway.McpCredentialsSmoke.exe'
$artifacts = Join-Path $repo 'artifacts'
New-Item -ItemType Directory -Path $artifacts -Force | Out-Null
$report = Join-Path $artifacts ('mcp-credentials-ui-' + [Guid]::NewGuid().ToString('N') + '.json')
$process = Start-Process -FilePath $executable -ArgumentList @('--report', ('"' + $report + '"')) -WindowStyle Hidden -PassThru
if (-not $process.WaitForExit(45000)) {
    $process.Kill()
    throw 'MCP credentials UI smoke timed out after 45 seconds.'
}
if (-not (Test-Path -LiteralPath $report)) { throw "MCP credentials UI smoke did not produce a report (exit $($process.ExitCode))." }
$result = Get-Content -LiteralPath $report -Raw | ConvertFrom-Json
if (-not $result.Passed -or $process.ExitCode -ne 0) { throw "MCP credentials UI smoke failed: $($result.Error)" }
Write-Host "MCP credentials UI smoke passed: $($result.Checks.Count) checks. Report: $report"
