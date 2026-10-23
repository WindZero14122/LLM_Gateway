[CmdletBinding()]
param([switch]$SkipBuild)

$ErrorActionPreference = 'Stop'
$repo = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$project = Join-Path $repo 'tests\LLMGateway.VideoSettingsSmoke\LLMGateway.VideoSettingsSmoke.csproj'
if (-not $SkipBuild) {
    & dotnet build $project -c Release -m:1 -v:minimal
    if ($LASTEXITCODE -ne 0) { throw 'Video settings UI smoke build failed.' }
}
$executable = Join-Path $repo 'tests\LLMGateway.VideoSettingsSmoke\bin\Release\net10.0-windows10.0.26100.0\win-x64\LLMGateway.VideoSettingsSmoke.exe'
$artifacts = Join-Path $repo 'artifacts'
New-Item -ItemType Directory -Path $artifacts -Force | Out-Null
$report = Join-Path $artifacts ('video-settings-ui-' + [Guid]::NewGuid().ToString('N') + '.json')
$process = Start-Process -FilePath $executable -ArgumentList @('--report', ('"' + $report + '"')) -WindowStyle Hidden -PassThru
if (-not $process.WaitForExit(45000)) {
    $process.Kill()
    throw 'Video settings UI smoke timed out after 45 seconds.'
}
if (-not (Test-Path -LiteralPath $report)) { throw "Video settings UI smoke did not produce a report (exit $($process.ExitCode))." }
$result = Get-Content -LiteralPath $report -Raw | ConvertFrom-Json
if (-not $result.Passed -or $process.ExitCode -ne 0) { throw "Video settings UI smoke failed: $($result.Error)" }
Write-Host "Video settings UI smoke passed: $($result.Checks.Count) checks. Report: $report"
