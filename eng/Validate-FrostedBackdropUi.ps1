[CmdletBinding()]
param([switch]$SkipBuild)

$ErrorActionPreference = 'Stop'
$repo = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$project = Join-Path $repo 'tests\LLMGateway.VideoSettingsSmoke\LLMGateway.VideoSettingsSmoke.csproj'
$executable = Join-Path $repo 'tests\LLMGateway.VideoSettingsSmoke\bin\Release\net10.0-windows10.0.26100.0\win-x64\LLMGateway.VideoSettingsSmoke.exe'
$artifacts = Join-Path $repo 'artifacts\frosted-backdrop-ui'
$wtTmp = Join-Path $repo 'tmp'
New-Item -ItemType Directory -Path $artifacts -Force | Out-Null
New-Item -ItemType Directory -Path $wtTmp -Force | Out-Null

$env:TEMP = $wtTmp
$env:TMP = $wtTmp
$env:MSBUILDDISABLENODEREUSE = '1'
$env:DOTNET_CLI_USE_MSBUILD_SERVER = '0'
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'

if (-not $SkipBuild) {
    & dotnet build $project -c Release --no-restore -m:1 -nodeReuse:false -v:minimal
    if ($LASTEXITCODE -ne 0) { throw 'Frosted backdrop UI smoke build failed.' }
}

if (-not (Test-Path -LiteralPath $executable -PathType Leaf)) {
    throw "Frosted backdrop smoke executable is missing: $executable"
}

$report = Join-Path $artifacts 'frosted-backdrop-report.json'
if (Test-Path -LiteralPath $report -PathType Leaf) {
    Remove-Item -LiteralPath $report
}
$process = Start-Process -FilePath $executable `
    -ArgumentList @('--frosted-backdrop', '--report', ('"' + $report + '"')) `
    -WindowStyle Hidden -PassThru
if (-not $process.WaitForExit(60000)) {
    $process.Kill()
    throw 'Frosted backdrop UI smoke timed out after 60 seconds.'
}
if (-not (Test-Path -LiteralPath $report -PathType Leaf)) {
    throw "Frosted backdrop UI smoke did not produce a report (exit $($process.ExitCode))."
}
$result = Get-Content -LiteralPath $report -Raw | ConvertFrom-Json
if (-not $result.Passed -or $process.ExitCode -ne 0) {
    throw "Frosted backdrop UI smoke failed: $($result.Error)"
}
Write-Host "Frosted backdrop UI smoke passed: $($result.Checks.Count) checks. Report: $report"
foreach ($shot in $result.Screenshots) { Write-Host "Screenshot: $shot" }
foreach ($note in $result.CaptureNotes) { Write-Host "Note: $note" }
