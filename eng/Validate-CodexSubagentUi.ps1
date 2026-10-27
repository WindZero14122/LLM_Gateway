[CmdletBinding()]
param([switch]$SkipBuild)

$ErrorActionPreference = 'Stop'
$repo = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$project = Join-Path $repo 'tests\LLMGateway.CodexSubagentSmoke\LLMGateway.CodexSubagentSmoke.csproj'
if (-not $SkipBuild) {
    & dotnet build $project -c Release -m:1 -nodeReuse:false -v:minimal
    if ($LASTEXITCODE -ne 0) { throw 'Codex subagent UI smoke build failed.' }
}
$executable = Join-Path $repo 'tests\LLMGateway.CodexSubagentSmoke\bin\Release\net10.0-windows10.0.26100.0\win-x64\LLMGateway.CodexSubagentSmoke.exe'
if (-not (Test-Path -LiteralPath $executable -PathType Leaf)) { throw "Missing smoke executable: $executable" }
$artifacts = Join-Path $repo 'artifacts'
New-Item -ItemType Directory -Path $artifacts -Force | Out-Null
$report = Join-Path $artifacts ('codex-subagent-ui-' + [Guid]::NewGuid().ToString('N') + '.json')
$process = Start-Process -FilePath $executable -ArgumentList @('--report', ('"' + $report + '"')) -WindowStyle Hidden -PassThru
if (-not $process.WaitForExit(45000)) {
    $process.Kill()
    throw 'Codex subagent UI smoke timed out after 45 seconds.'
}
if (-not (Test-Path -LiteralPath $report -PathType Leaf)) {
    throw "Codex subagent UI smoke did not produce a report. Process ID: $($process.Id)."
}
$result = Get-Content -LiteralPath $report -Raw | ConvertFrom-Json
if (-not $result.Passed -or $process.ExitCode -ne 0) {
    throw "Codex subagent UI smoke failed: $($result.Error). Report: $report"
}
Write-Host "Codex subagent UI smoke passed: $($result.Checks.Count) checks. Report: $report"
[pscustomobject]@{ Passed = $result.Passed; ProcessId = $process.Id; Report = $report; Checks = $result.Checks }
