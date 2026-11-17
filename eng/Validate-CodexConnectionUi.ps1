[CmdletBinding()]
param(
    [switch]$SkipBuild,
    [switch]$Interactive,
    [ValidateSet(480, 920)][int]$Width = 920,
    [ValidateSet('Light', 'Dark')][string]$Theme = 'Light',
    [switch]$SkipModelDrag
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
if ($SkipModelDrag) { $arguments += '--internal-model-drag' }
$process = Start-Process -FilePath $executable -ArgumentList $arguments -PassThru
$dragReady = [IO.Path]::ChangeExtension($report, '.drag-ready')
if (-not $SkipModelDrag) {
    $previousWorkflowId = $env:WINAPP_UI_WORKFLOW_ID
    $env:WINAPP_UI_WORKFLOW_ID = [Guid]::NewGuid().ToString('N')
    try {
    $readyDeadline = [DateTime]::UtcNow.AddSeconds(45)
    while (-not (Test-Path -LiteralPath $dragReady) -and -not $process.HasExited -and [DateTime]::UtcNow -lt $readyDeadline) {
        Start-Sleep -Milliseconds 100
    }
    if (Test-Path -LiteralPath $dragReady) {
        $windows = @(winapp ui list-windows -a $process.Id --json | ConvertFrom-Json)
        $window = $windows | Where-Object { $_.hwnd -and $_.hwnd -ne '0' -and $_.title -ne 'PopupHost' } | Select-Object -First 1
        if (-not $window) { throw 'Codex connection UI smoke window was not discoverable for model drag.' }
        $hwnd = [string]$window.hwnd
        $inspection = winapp ui inspect -w $hwnd --interactive --json | ConvertFrom-Json
        function Get-Elements($nodes) {
            foreach ($node in $nodes) {
                if ($null -ne $node) { $node; Get-Elements $node.children }
            }
        }
        $elements = @(Get-Elements @($inspection.windows | ForEach-Object { $_.elements }))
        $alpha = $elements | Where-Object { $_.name -eq 'Alpha 模型' } | Select-Object -First 1
        $beta = $elements | Where-Object { $_.name -eq 'Beta 模型' } | Select-Object -First 1
        if (-not $alpha -or -not $beta) { throw 'Alpha/Beta model cards were not present in UI Automation.' }
        $inspection | ConvertTo-Json -Depth 20 | Set-Content -LiteralPath ([IO.Path]::ChangeExtension($report, '.uia.json')) -Encoding utf8
        winapp ui focus $alpha.selector -w $hwnd --json | Out-Null
        if ($LASTEXITCODE -ne 0) { throw 'Could not focus the model card before dragging.' }
        $targetX = [int]($beta.x + $beta.width / 2)
        $targetY = [int]($beta.y + [Math]::Max(1, $beta.height - 1))
        winapp ui drag $alpha.selector "$targetX,$targetY" -w $hwnd --hold-ms 500 --dwell-ms 800 --json | Out-Null
        if ($LASTEXITCODE -ne 0) { throw 'Model card drag command failed.' }
        Start-Sleep -Milliseconds 1000
        winapp ui yield | Out-Null
    }
    } finally {
        $env:WINAPP_UI_WORKFLOW_ID = $previousWorkflowId
    }
    if ($process.HasExited) {
        throw "Codex connection UI smoke exited before external model drag completed. Process ID: $($process.Id)."
    }
}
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
if (-not $SkipModelDrag -and $result.ModelDragVerification -notmatch '^External winapp pointer drag') {
    throw "Codex connection UI smoke did not use the required external pointer path. Report: $report"
}
Write-Host "Codex connection UI smoke passed: $($result.Checks.Count) checks. Report: $report"
Write-Host "Screenshots: $($result.Screenshots.Count). Manual visual review is required."
foreach ($warning in $result.CaptureWarnings) { Write-Warning "Screenshot unavailable: $warning" }
if ($Interactive) { Write-Host "Isolated preview remains open. Process ID: $($process.Id). Close its window when finished." }
[pscustomobject]@{ Passed = $result.Passed; ProcessId = $process.Id; Report = $report; Screenshots = $result.Screenshots }
