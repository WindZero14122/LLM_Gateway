[CmdletBinding()]
param([switch]$SkipBuild)
$ErrorActionPreference = 'Stop'
$repo = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
if (-not $SkipBuild) {
    & dotnet build (Join-Path $repo 'tests\LLMGateway.DiagnosticsSmoke\LLMGateway.DiagnosticsSmoke.csproj') -c Release -m:1 -p:UseSharedCompilation=false -p:RestoreIgnoreFailedSources=true -v:minimal
    if ($LASTEXITCODE -ne 0) { throw 'Diagnostic UI smoke build failed.' }
}
$executable = Join-Path $repo 'tests\LLMGateway.DiagnosticsSmoke\bin\Release\net10.0-windows10.0.26100.0\win-x64\LLMGateway.DiagnosticsSmoke.exe'
$artifacts = Join-Path $repo 'artifacts'
New-Item -ItemType Directory -Path $artifacts -Force | Out-Null
$report = Join-Path $artifacts ('diagnostics-ui-' + [Guid]::NewGuid().ToString('N') + '.json')
$process = Start-Process -FilePath $executable -ArgumentList @('--report', ('"' + $report + '"')) -WindowStyle Hidden -PassThru
if (-not $process.WaitForExit(45000)) { $process.Kill(); throw 'Diagnostic UI smoke timed out.' }
if (-not (Test-Path -LiteralPath $report)) { throw "Diagnostic UI smoke produced no report. Exit code: $($process.ExitCode)." }
$result = Get-Content -LiteralPath $report -Raw | ConvertFrom-Json
if (-not $result.Passed -or $process.ExitCode -ne 0) { throw "Diagnostic UI smoke failed: $($result.Error). Report: $report" }
Write-Host "Diagnostic UI smoke passed: $($result.Checks.Count) checks. Report: $report"
Write-Host "Screenshots: $($result.Screenshots -join ', ')"
