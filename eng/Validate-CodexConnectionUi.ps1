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
Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
public static class ForegroundWindowProbe
{
    [DllImport("user32.dll")]
    public static extern IntPtr GetForegroundWindow();
}
'@

function Stop-SmokeProcess([System.Diagnostics.Process]$Process) {
    if ($Process.HasExited) { return }
    $Process.Kill()
    if (-not $Process.WaitForExit(5000)) {
        throw "Smoke process $($Process.Id) did not exit within 5 seconds after termination was requested."
    }
}

function Wait-ForForegroundWindow([IntPtr]$WindowHandle) {
    $deadline = [DateTime]::UtcNow.AddSeconds(5)
    do {
        if ([ForegroundWindowProbe]::GetForegroundWindow() -eq $WindowHandle) { return }
        Start-Sleep -Milliseconds 100
    } while ([DateTime]::UtcNow -lt $deadline)
    throw "The smoke window did not become the foreground input target: expected=$WindowHandle, actual=$([ForegroundWindowProbe]::GetForegroundWindow())."
}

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
$previousWorkflowId = $env:WINAPP_UI_WORKFLOW_ID
$env:WINAPP_UI_WORKFLOW_ID = [Guid]::NewGuid().ToString('N')
try {
    if (-not $SkipModelDrag) {
        $readyDeadline = [DateTime]::UtcNow.AddSeconds(45)
        while (-not (Test-Path -LiteralPath $dragReady) -and -not $process.HasExited -and [DateTime]::UtcNow -lt $readyDeadline) {
            Start-Sleep -Milliseconds 100
        }
        if ($process.HasExited) {
            throw "Codex connection UI smoke exited before external model drag preparation. Process ID: $($process.Id)."
        }
        if (-not (Test-Path -LiteralPath $dragReady)) {
            throw "Codex connection UI smoke did not produce drag-ready data. Report: $report"
        }

        $ready = Get-Content -LiteralPath $dragReady -Raw | ConvertFrom-Json
        if ([double]$ready.DipDistance -lt 8 -or [double]$ready.PixelDistance -lt 8) {
            throw "Model card drag distance is below the production 8 DIP threshold: $($ready.DipDistance) DIP / $($ready.PixelDistance) px."
        }
        $windows = @(winapp ui list-windows -a $process.Id --json | ConvertFrom-Json)
        $window = $windows | Where-Object {
            $_.hwnd -and $_.hwnd -ne '0' -and $_.title -eq 'Codex connection UI acceptance (isolated)'
        } | Select-Object -First 1
        if (-not $window) { throw 'Codex connection UI smoke window was not discoverable for model drag.' }
        if ([long]$window.hwnd -ne [long]$ready.WindowHandle) {
            throw "Prepared model-card coordinates belong to a different window. Prepared=$($ready.WindowHandle), discovered=$($window.hwnd)."
        }
        $hwnd = [string]$window.hwnd

        $inspection = winapp ui inspect -w $hwnd --interactive --json | ConvertFrom-Json
        $inspection | ConvertTo-Json -Depth 20 | Set-Content -LiteralPath ([IO.Path]::ChangeExtension($report, '.uia.json')) -Encoding utf8
        function Get-Elements($nodes) {
            foreach ($node in $nodes) {
                if ($null -ne $node) { $node; Get-Elements $node.children }
            }
        }
        $elements = @(Get-Elements @($inspection.windows | ForEach-Object { $_.elements }))
        $alpha = $elements | Where-Object { $_.name -eq 'Alpha 模型' } | Select-Object -First 1
        $beta = $elements | Where-Object { $_.name -eq 'Beta 模型' } | Select-Object -First 1
        if (-not $alpha -or -not $beta) { throw 'Alpha/Beta model cards were not present in UI Automation.' }

        $focus = winapp ui focus $alpha.selector -w $hwnd --json 2>&1
        if ($LASTEXITCODE -ne 0) {
            throw "Could not focus the model-card window before dragging: $($focus -join ' ')"
        }
        Wait-ForForegroundWindow ([IntPtr][long]$ready.WindowHandle)

        # The smoke host is DPI-unaware, so its client-to-screen conversion does
        # not necessarily match the physical coordinates used by WinApp UIA.
        $target = '{0},{1}' -f [int]($beta.x + $beta.width / 2),
            [int]($beta.y + [Math]::Max(1, $beta.height - 1))
        $drag = winapp ui drag $alpha.selector $target -w $hwnd --hold-ms 500 --dwell-ms 800 --json 2>&1
        if ($LASTEXITCODE -ne 0) {
            throw "Model card drag command failed: $($drag -join ' ')"
        }
        [pscustomobject]@{ Ready = $ready; Focus = $focus; Drag = $drag; Hwnd = $hwnd } |
            ConvertTo-Json -Depth 12 | Set-Content -LiteralPath ([IO.Path]::ChangeExtension($report, '.drag-input.json')) -Encoding utf8
    }
} catch {
    Stop-SmokeProcess $process
    throw
} finally {
    try { if (-not $process.HasExited) { winapp ui yield | Out-Null } } catch { }
    $env:WINAPP_UI_WORKFLOW_ID = $previousWorkflowId
}
if (-not $SkipModelDrag -and $process.HasExited) {
    throw "Codex connection UI smoke exited before external model drag completed. Process ID: $($process.Id)."
}
if ($Interactive) {
    $deadline = [DateTime]::UtcNow.AddSeconds(45)
    do {
        Start-Sleep -Milliseconds 200
        $complete = $false
        if (Test-Path -LiteralPath $report) {
            try {
                $result = Get-Content -LiteralPath $report -Raw | ConvertFrom-Json
                $complete = [bool]$result.Complete -and $result.Stage -eq 'finished'
            } catch {
                $complete = $false
            }
        }
    } while (-not $complete -and -not $process.HasExited -and [DateTime]::UtcNow -lt $deadline)
    if (-not $complete -and -not $process.HasExited) {
        $process.Kill()
        throw 'Codex connection UI smoke did not reach a complete final report in interactive mode.'
    }
} elseif (-not $process.WaitForExit(45000)) {
    Stop-SmokeProcess $process
    throw 'Codex connection UI smoke timed out after 45 seconds.'
}
if (-not (Test-Path -LiteralPath $report)) {
    throw "Codex connection UI smoke did not produce a report. Process ID: $($process.Id)."
}
$result = Get-Content -LiteralPath $report -Raw | ConvertFrom-Json
if (-not $result.Complete -or $result.Stage -ne 'finished' -or -not $result.Passed -or
    ($process.HasExited -and $process.ExitCode -ne 0)) {
    Stop-SmokeProcess $process
    throw "Codex connection UI smoke failed: $($result.Error). Report: $report"
}
if (-not $SkipModelDrag -and (-not $result.ExternalDragVerified -or $result.ModelDragVerification -notmatch 'was verified')) {
    throw "Codex connection UI smoke did not use the required external pointer path. Report: $report"
}
$mode = if ($SkipModelDrag) { 'commit-path fallback only; external drag NOT verified' } else { 'external pointer drag verified' }
Write-Host "Codex connection UI smoke passed: $($result.Checks.Count) checks ($mode). Report: $report"
Write-Host "Screenshots: $($result.Screenshots.Count). Manual visual review is required."
foreach ($warning in $result.CaptureWarnings) { Write-Warning "Screenshot unavailable: $warning" }
if ($Interactive) { Write-Host "Isolated preview remains open. Process ID: $($process.Id). Close its window when finished." }
[pscustomobject]@{ Passed = $result.Passed; ExternalDragVerified = [bool]$result.ExternalDragVerified; ProcessId = $process.Id; Report = $report; Screenshots = $result.Screenshots }
