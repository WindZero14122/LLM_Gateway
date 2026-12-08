[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$AppExecutable,
    [Parameter(Mandatory)][string]$WinAppExecutable,
    [Parameter(Mandatory)][string]$ArtifactDirectory,
    [Parameter(Mandatory)][ValidatePattern('^[a-f0-9]{40}$')][string]$Revision
)

$ErrorActionPreference = 'Stop'
if ($env:GITHUB_ACTIONS -ne 'true' -or -not $env:RUNNER_TEMP) {
    throw 'This pilot only runs on the disposable GitHub Actions runner.'
}
if (-not [Environment]::UserInteractive -or (Get-Process -Id $PID).SessionId -eq 0) {
    throw 'No interactive Windows desktop is available to launch and capture the app.'
}

Add-Type -AssemblyName System.Drawing
Add-Type -AssemblyName System.Windows.Forms
Add-Type -TypeDefinition @'
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;

public static class SidebarPilotWindows
{
    private delegate bool EnumCallback(IntPtr hwnd, IntPtr data);
    [DllImport("user32.dll")] private static extern bool EnumWindows(EnumCallback callback, IntPtr data);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint processId);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowText(IntPtr hwnd, StringBuilder buffer, int capacity);
    [DllImport("user32.dll")] public static extern bool MoveWindow(IntPtr hwnd, int x, int y, int width, int height, bool repaint);
    [DllImport("user32.dll")] public static extern bool SetCursorPos(int x, int y);

    public static IntPtr[] VisibleWindows(int processId, string titlePrefix)
    {
        var windows = new List<IntPtr>();
        EnumWindows(delegate(IntPtr hwnd, IntPtr data) {
            uint owner;
            GetWindowThreadProcessId(hwnd, out owner);
            if (owner != processId || !IsWindowVisible(hwnd)) return true;
            var title = new StringBuilder(256);
            GetWindowText(hwnd, title, title.Capacity);
            if (title.ToString().StartsWith(titlePrefix, StringComparison.Ordinal)) windows.Add(hwnd);
            return true;
        }, IntPtr.Zero);
        return windows.ToArray();
    }
}
'@

function Invoke-WinApp {
    param([string[]]$Command, [switch]$AllowFailure)
    & $WinAppExecutable @Command
    $result = $LASTEXITCODE
    if (-not $AllowFailure -and $result -ne 0) {
        throw "WinApp CLI ($($Command[1])) failed with exit code $result."
    }
    $script:WinAppExit = $result
}

function Wait-ForAppWindow {
    param([System.Diagnostics.Process]$Process, [string]$TitlePrefix)
    $deadline = [DateTime]::UtcNow.AddSeconds(90)
    do {
        $Process.Refresh()
        if ($Process.HasExited) {
            throw "Native app exited before showing '$TitlePrefix' (code $($Process.ExitCode))."
        }
        $visible = @([SidebarPilotWindows]::VisibleWindows($Process.Id, $TitlePrefix))
        if ($visible.Count -eq 1) { return $visible[0] }
        if ($visible.Count -gt 1) { throw "Multiple windows with unexpected title prefix '$TitlePrefix'." }
        Start-Sleep -Milliseconds 300
    } until ([DateTime]::UtcNow -ge $deadline)
    throw "No matching top-level window for PID $($Process.Id) appeared for '$TitlePrefix'."
}

function Wait-Element {
    param([string]$Id, [switch]$Gone)
    $command = @('ui', 'wait-for', $Id, '-w', $mainWindow, '--timeout', '18000')
    if ($Gone) { $command += '--gone' }
    Invoke-WinApp -Command $command | Out-Host
}

function Get-Element {
    param([string]$Id)
    $json = Invoke-WinApp -Command @('ui', 'get-property', $Id, '-w', $mainWindow, '-p', 'Name', '--json')
    $element = ($json -join [Environment]::NewLine | ConvertFrom-Json).element
    if ($null -eq $element) { throw "No UI Automation element for $Id." }
    return $element
}

function Activate-Element {
    param([string]$Id, [string]$Action = 'invoke')
    Invoke-WinApp -Command @('ui', 'invoke', $Id, '-w', $mainWindow, '--action', $Action) -AllowFailure | Out-Host
    if ($script:WinAppExit -ne 0) {
        Invoke-WinApp -Command @('ui', 'click', $Id, '-w', $mainWindow) | Out-Host
    }
}

function Test-DiagnosticsState {
    param([ValidateSet('Collapsed','Expanded')][string]$Expected)
    $json = Invoke-WinApp -Command @('ui', 'get-property', 'StatisticsDiagnosticsExpander', '-w', $mainWindow, '-p', 'ExpandCollapseState', '--json')
    $state = ($json -join [Environment]::NewLine | ConvertFrom-Json).properties.ExpandCollapseState
    if ($state -cne $Expected) { throw "Expected diagnostic expander to be $Expected; observed '$state'." }

    if ($Expected -eq 'Expanded') {
        Wait-Element 'DiagnosticsTraceInput'
    } else {
        $info = Invoke-WinApp -Command @('ui', 'get-property', 'DiagnosticsTraceInput', '-w', $mainWindow, '-p', 'Name', '--json') -AllowFailure
        if ($script:WinAppExit -eq 0) {
            $inputPeer = ($info -join [Environment]::NewLine | ConvertFrom-Json).element
            if ($null -ne $inputPeer -and -not $inputPeer.isOffscreen) {
                throw 'Diagnostics input is visible even though the expander is collapsed.'
            }
        }
    }
    Write-Host "Diagnostics expander is $state."
}

function Assert-NavigationOrder {
    $expected = [ordered]@{
        NavItemHome = '首页'
        NavItemRacePools = '路由'
        NavItemConnections = '连接'
        NavItemProviders = '供应商'
        NavItemProjectMemory = '项目'
        NavItemSkills = '技能'
        NavItemSearch = '搜索'
        NavItemKeys = 'Key'
        NavItemUsage = '统计'
        NavItemSettings = '设置'
        NavItemAbout = '关于'
    }
    $positions = @()
    $lastY = -1
    foreach ($id in $expected.Keys) {
        $element = Get-Element $id
        if ($element.name -cne $expected[$id] -or $element.isOffscreen -or $element.y -le $lastY) {
            throw "Unexpected main-navigation AutomationId/name or visual order for $id."
        }
        $lastY = $element.y
        $positions += @{ id = $id; label = $element.name; y = $element.y }
    }
    Wait-Element 'NavItemLogs' -Gone
    return $positions
}

function Add-SyntheticUsageFixture {
    $database = Join-Path $data 'gateway.db'
    if (-not (Test-Path -LiteralPath $database -PathType Leaf)) { throw 'No synthetic runner ledger exists.' }
    $py = @'
import datetime
from pathlib import Path
import sqlite3
import sys
db = Path(sys.argv[1]).resolve()
fixture_root = Path(sys.argv[2]).resolve()
assert db.parent.name == "gateway-data" and db.parent.parent == fixture_root
ts = datetime.datetime.now(datetime.timezone.utc).strftime("%Y-%m-%d %H:%M:%S")
values = {
    "Id": "nav-visual-fixture-request",
    "StartedAtUtc": ts,
    "FinishedAtUtc": ts,
    "PublicModelId": "fixture-visual-model",
    "IsStreaming": 0,
    "FinalStatus": "Succeeded",
    "FinalStatusCode": 200,
    "DurationMilliseconds": 125,
    "CreatedAtUtc": ts,
}
with sqlite3.connect(f"file:{db.as_posix()}?mode=rw", uri=True, timeout=5) as connection:
    known = {field[1] for field in connection.execute("PRAGMA table_info(logical_requests)")}
    assert set(values) <= known, known
    cols = list(values)
    connection.execute(
        f"INSERT INTO logical_requests ({','.join(cols)}) VALUES ({','.join(['?']*len(cols))})",
        [values[col] for col in cols],
    )
'@
    $encoded = [Convert]::ToBase64String([Text.Encoding]::UTF8.GetBytes($py))
    & python -c "import base64; exec(base64.b64decode('$encoded'))" $database $captureRoot
    if ($LASTEXITCODE -ne 0) { throw 'Could not write synthetic request metadata into the isolated runner database.' }
}

function Read-ValidPng {
    param([string]$Path, [int]$MinWidth, [int]$MinHeight)
    if (-not (Test-Path -LiteralPath $Path -PathType Leaf)) { return $null }
    $bitmap = $null
    try {
        $bitmap = New-Object System.Drawing.Bitmap($Path)
        if ($bitmap.RawFormat.Guid -ne [System.Drawing.Imaging.ImageFormat]::Png.Guid -or
            $bitmap.Width -lt $MinWidth -or $bitmap.Height -lt $MinHeight) { return $null }

        # WGC or GDI can return success with a black frame. Use a dense grid
        # because the fresh unbound window legitimately has little content.
        # Ignore the thin outer chrome so it cannot make a blank client pass.
        $colors = New-Object 'System.Collections.Generic.HashSet[int]'
        $minLum = 255
        $maxLum = 0
        $opaque = 0
        for ($x = 12; $x -lt ($bitmap.Width - 12); $x += 3) {
            for ($y = 12; $y -lt ($bitmap.Height - 12); $y += 2) {
                $sample = $bitmap.GetPixel($x, $y)
                if ($sample.A -lt 128) { continue }
                $opaque++
                [void]$colors.Add($sample.ToArgb())
                $lum = [int](0.2126 * $sample.R + 0.7152 * $sample.G + 0.0722 * $sample.B)
                $minLum = [Math]::Min($minLum, $lum)
                $maxLum = [Math]::Max($maxLum, $lum)
            }
        }
        $contrast = $maxLum - $minLum
        Write-Host "PNG quality: $($bitmap.Width)x$($bitmap.Height), $opaque sampled opaque pixels, $($colors.Count) colors, luminance range $contrast."
        if ($opaque -lt 1000 -or $colors.Count -lt 4 -or $contrast -lt 25) { return $null }
        return @{ width = $bitmap.Width; height = $bitmap.Height; sampled_colors = $colors.Count; luminance_range = $contrast }
    } catch {
        Write-Warning ('PNG validation failed: ' + $_.Exception.GetType().Name)
        return $null
    } finally {
        if ($null -ne $bitmap) { $bitmap.Dispose() }
    }
}

function Save-AppWindow {
    param([IntPtr]$Handle, [string]$Name, [int]$MinWidth, [int]$MinHeight)
    # Prevent hovering native tooltips from expanding the same-process capture.
    [void][SidebarPilotWindows]::SetCursorPos($workArea.Left + 2, $workArea.Top + 2)
    Start-Sleep -Milliseconds 350
    $pending = Join-Path $captureRoot "$Name.png"
    $destination = Join-Path $ArtifactDirectory "$Name.png"
    $target = $Handle.ToInt64().ToString()
    foreach ($capture in @('screen', 'window')) {
        if (Test-Path -LiteralPath $pending) { Remove-Item -LiteralPath $pending -Force }
        $command = @('ui', 'screenshot', '-w', $target, '-o', $pending)
        if ($capture -eq 'screen') { $command += '--capture-screen' }
        Invoke-WinApp -Command $command -AllowFailure | Out-Host
        if ($script:WinAppExit -ne 0) { continue }
        $image = Read-ValidPng -Path $pending -MinWidth $MinWidth -MinHeight $MinHeight
        if ($null -eq $image) {
            Write-Warning "$Name ($capture) did not produce a sufficiently detailed window PNG."
            continue
        }
        Move-Item -LiteralPath $pending -Destination $destination
        $image['file'] = "$Name.png"
        $image['capture'] = $capture
        $image['sha256'] = (Get-FileHash -LiteralPath $destination -Algorithm SHA256).Hash.ToLowerInvariant()
        return $image
    }
    throw "No usable PNG could be captured for the verified window '$Name'."
}

$executable = (Resolve-Path -LiteralPath $AppExecutable).Path
$captureRoot = Join-Path $env:RUNNER_TEMP ("sidebar-pilot-fixture-" + [Guid]::NewGuid().ToString('N'))
$profile = Join-Path $captureRoot 'profile'
$local = Join-Path $profile 'AppData\Local'
$roaming = Join-Path $profile 'AppData\Roaming'
$data = Join-Path $captureRoot 'gateway-data'
$codex = Join-Path $captureRoot 'codex-home'
$tempDir = Join-Path $captureRoot 'temp'
New-Item -ItemType Directory -Force -Path $ArtifactDirectory, $data, $local, $roaming, $codex, $tempDir | Out-Null

$start = New-Object System.Diagnostics.ProcessStartInfo
$start.FileName = $executable
$start.WorkingDirectory = Split-Path -Parent $executable
$start.UseShellExecute = $false
$start.EnvironmentVariables['LLMGATEWAY_DATA_DIRECTORY'] = $data
$start.EnvironmentVariables['USERPROFILE'] = $profile
$start.EnvironmentVariables['HOME'] = $profile
$start.EnvironmentVariables['APPDATA'] = $roaming
$start.EnvironmentVariables['LOCALAPPDATA'] = $local
$start.EnvironmentVariables['CODEX_HOME'] = $codex
$start.EnvironmentVariables['TEMP'] = $tempDir
$start.EnvironmentVariables['TMP'] = $tempDir

$manifest = [ordered]@{
    revision = $Revision
    data = 'fresh runner profile and one synthetic metadata row; no API keys or request payloads'
    automation_engine = 'Microsoft WinApp CLI v0.8.0'
    navigation = @()
    status = 'incomplete'
    images = @()
}
$app = $null
try {
    $app = [System.Diagnostics.Process]::Start($start)
    $main = Wait-ForAppWindow -Process $app -TitlePrefix 'LLM Gateway'
    $mainWindow = $main.ToInt64().ToString()
    $workArea = [System.Windows.Forms.Screen]::PrimaryScreen.WorkingArea
    $wideWidth = [Math]::Min(1180, $workArea.Width - 24)
    $height = [Math]::Min(780, $workArea.Height - 24)
    if ($wideWidth -lt 920 -or $height -lt 620) { throw 'The runner display is too small for the native smoke.' }

    foreach ($size in @('normal', 'narrow')) {
        $width = if ($size -eq 'normal') { $wideWidth } else { 720 }
        if (-not [SidebarPilotWindows]::MoveWindow($main, $workArea.Left + 12, $workArea.Top + 12, $width, $height, $true)) {
            throw "Could not set the actual main window to $size width."
        }
        Start-Sleep -Milliseconds 800
        Activate-Element 'NavItemHome' -Action 'select'
        Wait-Element 'HomeOpenRequestLogs'
        Wait-Element 'OpenExternalSidebarButton'
        Wait-Element 'ChangeGatewayPortButton'
        if ($size -eq 'normal') {
            Wait-Element 'HomeRecentRequestsEmpty'
            Start-Sleep -Seconds 4
            $manifest.navigation = Assert-NavigationOrder
        } else {
            Wait-Element 'HomeRecentRequestsEmpty' -Gone
            Wait-Element 'fixture-visual-model'
        }
        $minWidth = if ($size -eq 'normal') { 900 } else { 680 }
        $manifest.images += Save-AppWindow -Handle $main -Name "home-$size" -MinWidth $minWidth -MinHeight 580

        # First access comes from Home, not Settings, to exercise lazy log/diagnostic initialization.
        Activate-Element 'HomeOpenRequestLogs'
        Wait-Element 'UsageRequestLogsTab'
        Wait-Element 'StatisticsRefreshLogs'
        Wait-Element 'StatisticsDiagnosticsExpander'
        Test-DiagnosticsState 'Collapsed'
        if ($size -eq 'normal') {
            Wait-Element '暂无请求日志'
            $manifest.images += Save-AppWindow -Handle $main -Name 'statistics-logs-empty' -MinWidth $minWidth -MinHeight 580
            Add-SyntheticUsageFixture
        }
        Activate-Element 'StatisticsRefreshLogs'
        Wait-Element 'fixture-visual-model'
        $manifest.images += Save-AppWindow -Handle $main -Name "statistics-logs-$size" -MinWidth $minWidth -MinHeight 580

        Activate-Element 'StatisticsDiagnosticsExpander' -Action 'expand'
        Test-DiagnosticsState 'Expanded'
        Invoke-WinApp -Command @('ui', 'set-value', 'DiagnosticsTraceInput', 'GW-00000000000000000000000000000001', '-w', $mainWindow) | Out-Host
        Activate-Element 'DiagnosticsLookup'
        Wait-Element '未找到该追溯码对应的记录'
        $manifest.images += Save-AppWindow -Handle $main -Name "statistics-logs-expanded-$size" -MinWidth $minWidth -MinHeight 580
        Activate-Element 'StatisticsDiagnosticsExpander' -Action 'collapse'
        Test-DiagnosticsState 'Collapsed'
        Wait-Element 'fixture-visual-model'

        Activate-Element 'UsageOverviewTab' -Action 'select'
        Wait-Element 'UsageRangeCombo'
        Wait-Element 'RefreshUsageButton'
        $manifest.images += Save-AppWindow -Handle $main -Name "statistics-overview-$size" -MinWidth $minWidth -MinHeight 580
        if ($size -eq 'normal') {
            Activate-Element 'UsageRaceTab' -Action 'select'
            Wait-Element 'UsageRacePreviousPageButton'
            Activate-Element 'UsageSearchTab' -Action 'select'
            Wait-Element 'SearchUsagePreviousPageButton'
            Activate-Element 'UsageRequestLogsTab' -Action 'select'
            Wait-Element 'fixture-visual-model'
        }
        Activate-Element 'NavItemAbout' -Action 'select'
        Wait-Element 'AboutVersion'
        Wait-Element 'AboutGatewayStatus'
        Wait-Element 'AboutApiBase'
        Wait-Element '项目主页'
        Wait-Element '版本记录'
        Wait-Element 'AboutCopyVersion'
        $manifest.images += Save-AppWindow -Handle $main -Name "about-$size" -MinWidth $minWidth -MinHeight 580
        $version = Get-Element 'AboutVersion'
        $expectedVersion = '1.2.0+' + $Revision
        if ($version.name -cne "版本 v$expectedVersion") {
            throw 'The About accessible name failed to retain the full source revision.'
        }
        Set-Clipboard -Value 'fixture-before-version-copy'
        Activate-Element 'AboutCopyVersion'
        Start-Sleep -Milliseconds 400
        if ((Get-Clipboard -Raw) -cne $expectedVersion) {
            throw 'Copy full version did not put the real complete build version on the runner clipboard.'
        }
    }
    $manifest.status = 'passed'
    Write-Host "Verified native navigation, empty/recent logs, diagnostics expand/query/collapse, and full About version copy on $Revision."
} catch {
    if ($mainWindow) {
        Invoke-WinApp -Command @('ui', 'inspect', '-w', $mainWindow, '--depth', '7') -AllowFailure | Out-Host
    }
    throw
} finally {
    $manifest | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath (Join-Path $ArtifactDirectory 'manifest.json') -Encoding UTF8
    if ($null -ne $app) {
        try {
            $app.Refresh()
            if (-not $app.HasExited) {
                $app.Kill()
                [void]$app.WaitForExit(10000)
            }
        } finally {
            $app.Dispose()
        }
    }
}
