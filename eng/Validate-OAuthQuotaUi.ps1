[CmdletBinding()]
param([switch]$SkipBuild)

$ErrorActionPreference = 'Stop'
$repo = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$project = Join-Path $repo 'tests\LLMGateway.OAuthQuotaSmoke\LLMGateway.OAuthQuotaSmoke.csproj'
if (-not $SkipBuild) {
    & dotnet build $project -c Release -m:1 -nodeReuse:false -v:minimal
    if ($LASTEXITCODE -ne 0) { throw 'OAuth quota UI smoke build failed.' }
}
$executable = Join-Path $repo 'tests\LLMGateway.OAuthQuotaSmoke\bin\Release\net10.0-windows10.0.26100.0\win-x64\LLMGateway.OAuthQuotaSmoke.exe'
if (-not (Test-Path -LiteralPath $executable -PathType Leaf)) { throw "Missing smoke executable: $executable" }
$artifacts = Join-Path $repo 'artifacts'
New-Item -ItemType Directory -Path $artifacts -Force | Out-Null
$report = Join-Path $artifacts ('oauth-quota-ui-' + [Guid]::NewGuid().ToString('N') + '.json')
$process = Start-Process -FilePath $executable -ArgumentList @('--report', ('"' + $report + '"')) -WindowStyle Hidden -PassThru
if (-not $process.WaitForExit(45000)) {
    $process.Kill()
    throw 'OAuth quota UI smoke timed out after 45 seconds.'
}
if (-not (Test-Path -LiteralPath $report)) { throw "OAuth quota UI smoke did not produce a report (exit $($process.ExitCode))." }
$result = Get-Content -LiteralPath $report -Raw | ConvertFrom-Json
if (-not $result.Passed -or $process.ExitCode -ne 0) { throw "OAuth quota UI smoke failed: $($result.Error). Report: $report" }
Write-Host "OAuth quota UI smoke passed: $($result.Checks.Count) checks. Report: $report"
Write-Host "Screenshots: $($result.Screenshots.Count)."
