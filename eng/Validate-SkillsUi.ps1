[CmdletBinding()]
param([switch]$SkipBuild)

$ErrorActionPreference = 'Stop'
$repo = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$project = Join-Path $repo 'tests\LLMGateway.SkillsSmoke\LLMGateway.SkillsSmoke.csproj'
if (-not $SkipBuild) {
    & dotnet build $project -c Release -m:1 -v:minimal
    if ($LASTEXITCODE -ne 0) { throw 'Skills UI smoke build failed.' }
}
$executable = Join-Path $repo 'tests\LLMGateway.SkillsSmoke\bin\Release\net10.0-windows10.0.26100.0\win-x64\LLMGateway.SkillsSmoke.exe'
$artifacts = Join-Path $repo 'artifacts'
New-Item -ItemType Directory -Path $artifacts -Force | Out-Null
$report = Join-Path $artifacts ('skills-ui-' + [Guid]::NewGuid().ToString('N') + '.json')
$process = Start-Process -FilePath $executable -ArgumentList @('--report', ('"' + $report + '"')) -WindowStyle Hidden -PassThru
if (-not $process.WaitForExit(45000)) {
    $process.Kill()
    throw 'Skills UI smoke timed out after 45 seconds.'
}
if (-not (Test-Path -LiteralPath $report)) { throw "Skills UI smoke did not produce a report (exit $($process.ExitCode))." }
$result = Get-Content -LiteralPath $report -Raw | ConvertFrom-Json
if (-not $result.Passed -or $process.ExitCode -ne 0) { throw "Skills UI smoke failed: $($result.Error)" }
Write-Host "Skills UI smoke passed: $($result.Checks.Count) checks across 3 Frame navigations. Report: $report"
