[CmdletBinding()]
param(
    [switch]$SkipBuild,
    [switch]$Interactive,
    [ValidateSet(480, 920)][int]$Width = 920,
    [ValidateSet('Light', 'Dark')][string]$Theme = 'Light'
)

$ErrorActionPreference = 'Stop'
$repo = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$project = Join-Path $repo 'tests\LLMGateway.CodexConnectionSmoke\LLMGateway.CodexConnectionSmoke.csproj'
if (-not $SkipBuild) {
    & dotnet build $project -c Release -m:1 -nodeReuse:false -v:minimal
    if ($LASTEXITCODE -ne 0) { throw 'Codex connection UI smoke build failed.' }
}
$executable = Join-Path $repo 'tests\LLMGateway.CodexConnectionSmoke\bin\Release\net10.0-windows10.0.26100.0\win-x64\LLMGateway.CodexConnectionSmoke.exe'
if (-not (Test-Path -LiteralPath $executable -PathType Leaf)) { throw "Missing smoke executable: $executable" }
$artifacts = Join-Path $repo 'artifacts'
New-Item -ItemType Directory -Path $artifacts -Force | Out-Null
$report = Join-Path $artifacts ('codex-connection-ui-' + [Guid]::NewGuid().ToString('N') + '.json')
$arguments = @('--report', ('"' + $report + '"'))
if ($Interactive) { $arguments += @('--interactive', '--width', "$Width", '--theme', $Theme.ToLowerInvariant()) }
$process = Start-Process -FilePath $executable -ArgumentList $arguments -WindowStyle Hidden -PassThru
if ($Interactive) {
    $deadline = [DateTime]::UtcNow.AddSeconds(45)
    while (-not (Test-Path -LiteralPath $report) -and -not $process.HasExited -and [DateTime]::UtcNow -lt $deadline) {
        Start-Sleep -Milliseconds 200
    }
} elseif (-not $process.WaitForExit(45000)) {
    $process.Kill()
    throw 'Codex connection UI smoke timed out after 45 seconds.'
}
if (-not (Test-Path -LiteralPath $report)) {
    throw "Codex connection UI smoke did not produce a report. Process ID: $($process.Id)."
}
$result = Get-Content -LiteralPath $report -Raw | ConvertFrom-Json
if (-not $result.Passed -or ($process.HasExited -and $process.ExitCode -ne 0)) {
    throw "Codex connection UI smoke failed: $($result.Error). Report: $report"
}
Write-Host "Codex connection UI smoke passed: $($result.Checks.Count) checks. Report: $report"
Write-Host "Screenshots: $($result.Screenshots.Count). Manual visual review is required."
foreach ($warning in $result.CaptureWarnings) { Write-Warning "Screenshot unavailable: $warning" }
if ($Interactive) { Write-Host "Isolated preview remains open. Process ID: $($process.Id). Close its window when finished." }
[pscustomobject]@{ Passed = $result.Passed; ProcessId = $process.Id; Report = $report; Screenshots = $result.Screenshots }
