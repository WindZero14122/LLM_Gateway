[CmdletBinding()]
param([switch]$SkipBuild)

$ErrorActionPreference = 'Stop'
$repo = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$project = Join-Path $repo 'tests\LLMGateway.ProjectMemorySmoke\LLMGateway.ProjectMemorySmoke.csproj'
$executable = Join-Path $repo 'tests\LLMGateway.ProjectMemorySmoke\bin\Release\net10.0-windows10.0.26100.0\win-x64\LLMGateway.ProjectMemorySmoke.exe'
$artifacts = Join-Path $repo 'artifacts'
$runId = [Guid]::NewGuid().ToString('N')
New-Item -ItemType Directory -Path $artifacts -Force | Out-Null

if (-not $SkipBuild) {
    & dotnet build $project -c Release -m:1 -v:minimal
    if ($LASTEXITCODE -ne 0) { throw 'Project memory UI smoke build failed.' }
}

if (-not (Test-Path -LiteralPath $executable -PathType Leaf)) {
    throw "Project memory smoke executable is missing: $executable"
}

foreach ($mode in @('memories', 'empty')) {
    $report = Join-Path $artifacts "project-memory-ui-$runId-$mode.json"
    $stdout = Join-Path $artifacts "project-memory-ui-$runId-$mode.out.log"
    $stderr = Join-Path $artifacts "project-memory-ui-$runId-$mode.err.log"
    $variables = @{
        LLMGATEWAY_PROJECT_MEMORY_SMOKE_EMPTY = if ($mode -eq 'empty') { '1' } else { '0' }
        LLMGATEWAY_PROJECT_MEMORY_SMOKE_REPORT = $report
    }
    $process = Start-Process -FilePath $executable `
        -Environment $variables -WorkingDirectory (Split-Path -Parent $executable) `
        -RedirectStandardOutput $stdout -RedirectStandardError $stderr -WindowStyle Hidden -PassThru
    if (-not $process.WaitForExit(60000)) {
        $process.Kill()
        throw "Project memory $mode UI smoke timed out after 60 seconds. Report: $report"
    }
    if (-not (Test-Path -LiteralPath $report -PathType Leaf)) {
        throw "Project memory $mode UI smoke produced no report (exit $($process.ExitCode)). See $stderr"
    }
    $result = Get-Content -LiteralPath $report -Raw | ConvertFrom-Json
    if (-not $result.Passed -or $process.ExitCode -ne 0) {
        throw "Project memory $mode UI smoke failed at '$($result.Stage)': $($result.Error). Report: $report"
    }
    Write-Host "Project memory $mode UI smoke passed: $($result.Checks.Count) checks. Report: $report"
    foreach ($screenshot in $result.Screenshots) { Write-Host "Screenshot: $screenshot" }
}
