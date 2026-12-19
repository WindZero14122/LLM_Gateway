[CmdletBinding()]
param([switch]$SkipBuild, [switch]$RequireRealBlur)

$ErrorActionPreference = 'Stop'
$repo = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$project = Join-Path $repo 'tests\LLMGateway.VideoSettingsSmoke\LLMGateway.VideoSettingsSmoke.csproj'
$executable = Join-Path $repo 'tests\LLMGateway.VideoSettingsSmoke\bin\Release\net10.0-windows10.0.26100.0\win-x64\LLMGateway.VideoSettingsSmoke.exe'
$artifactPath = if ($RequireRealBlur) { 'artifacts\frosted-backdrop-strict' } else { 'artifacts\frosted-backdrop-ui' }
$artifacts = Join-Path $repo $artifactPath
$head = (git -C $repo rev-parse HEAD).Trim()
if ($LASTEXITCODE -ne 0 -or $head -notmatch '^[a-f0-9]{40}$') { throw 'Unable to identify the tested commit.' }
if ($RequireRealBlur -and ($SkipBuild -or (git -C $repo status --porcelain))) {
    throw 'Strict release acceptance requires a clean checkout and a fresh build of the exact commit.'
}
$wtTmp = Join-Path $repo 'tmp'
New-Item -ItemType Directory -Path $artifacts -Force | Out-Null
New-Item -ItemType Directory -Path $wtTmp -Force | Out-Null

$env:TEMP = $wtTmp
$env:TMP = $wtTmp
$env:MSBUILDDISABLENODEREUSE = '1'
$env:DOTNET_CLI_USE_MSBUILD_SERVER = '0'
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'

if (-not $SkipBuild) {
    & dotnet build $project -c Release --no-restore --no-incremental -m:1 -nodeReuse:false -v:minimal
    if ($LASTEXITCODE -ne 0) { throw 'Frosted backdrop UI smoke build failed.' }
}

if (-not (Test-Path -LiteralPath $executable -PathType Leaf)) {
    throw "Frosted backdrop smoke executable is missing: $executable"
}

$report = Join-Path $artifacts 'frosted-backdrop-report.json'
if (Test-Path -LiteralPath $report -PathType Leaf) {
    Remove-Item -LiteralPath $report
}
$arguments = @('--frosted-backdrop', '--report', ('"' + $report + '"'), '--tested-commit', $head)
if ($RequireRealBlur) { $arguments += '--require-real-blur' }
$process = Start-Process -FilePath $executable `
    -ArgumentList $arguments `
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
$expectedMode = if ($RequireRealBlur) { 'StrictReleaseAcceptance' } else { 'HostedVerification' }
if ($result.Diagnostics.BlurMode -ne $expectedMode -or $result.Diagnostics.TestedCommit -ne $head) {
    throw 'Frosted backdrop UI smoke report has an unexpected blur mode or commit.'
}
$blur = $result.Diagnostics.RealBlurAcceptance
if ($RequireRealBlur -and $blur -ne 'PASS') {
    throw 'Exact-head release acceptance requires real blur in both themes.'
}
if ($blur -notin @('PASS', 'INCONCLUSIVE')) {
    throw 'The report has no explicit real-blur outcome.'
}
Write-Host "Real blur acceptance: $blur ($expectedMode)."
Write-Host "Frosted backdrop UI smoke passed: $($result.Checks.Count) checks. Report: $report"
foreach ($shot in $result.Screenshots) { Write-Host "Screenshot: $shot" }
foreach ($note in $result.CaptureNotes) { Write-Host "Note: $note" }
