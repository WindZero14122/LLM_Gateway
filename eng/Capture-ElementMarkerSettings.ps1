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
Add-Type -AssemblyName UIAutomationClient
Add-Type -AssemblyName UIAutomationTypes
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
    [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr hwnd);
    [DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern void mouse_event(uint flags, int dx, int dy, int data, IntPtr extra);
    public static void SendWheel(int delta) { mouse_event(0x0800, 0, 0, delta, IntPtr.Zero); }
    public static void Click() {
        mouse_event(0x0002, 0, 0, 0, IntPtr.Zero);
        mouse_event(0x0004, 0, 0, 0, IntPtr.Zero);
    }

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

function Activate-Element {
    param([string]$Id, [string]$Action = 'invoke')
    Invoke-WinApp -Command @('ui', 'invoke', $Id, '-w', $mainWindow, '--action', $Action) -AllowFailure | Out-Host
    if ($script:WinAppExit -ne 0) {
        Invoke-WinApp -Command @('ui', 'click', $Id, '-w', $mainWindow) | Out-Host
    }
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
    foreach ($capture in @('window', 'screen')) {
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
$captureRoot = Join-Path $env:RUNNER_TEMP ("marker-settings-fixture-" + [Guid]::NewGuid().ToString('N'))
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

function Wait-MarkerToggle {
    param([string]$Expected, [string]$Id = 'ElementMarkerEnabledSwitch')
    $deadline = [DateTime]::UtcNow.AddSeconds(20)
    do {
        $mainNode = [System.Windows.Automation.AutomationElement]::FromHandle($main)
        $condition = [System.Windows.Automation.PropertyCondition]::new(
            [System.Windows.Automation.AutomationElement]::AutomationIdProperty, $Id)
        $node = $mainNode.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $condition)
        if ($null -ne $node -and $node.Current.IsEnabled) {
            $toggle = $node.GetCurrentPattern([System.Windows.Automation.TogglePattern]::Pattern)
            if ([string]$toggle.Current.ToggleState -eq $Expected) { return $node }
        }
        Start-Sleep -Milliseconds 250
    } until ([DateTime]::UtcNow -ge $deadline)
    throw "The actual Settings switch $Id did not show usable state $Expected."
}

function Bring-MarkerIntoView {
    param([System.Windows.Automation.AutomationElement]$Node)
    if (-not $Node.Current.IsOffscreen) { return }
    $walker = [System.Windows.Automation.TreeWalker]::RawViewWalker
    $ancestor = $walker.GetParent($Node)
    while ($null -ne $ancestor) {
        $scroll = $null
        if ($ancestor.TryGetCurrentPattern([System.Windows.Automation.ScrollPattern]::Pattern, [ref]$scroll) -and
            $scroll.Current.VerticallyScrollable) {
            for ($i = 0; $i -lt 25 -and $Node.Current.IsOffscreen; $i++) {
                $scroll.Scroll([System.Windows.Automation.ScrollAmount]::NoAmount,
                    [System.Windows.Automation.ScrollAmount]::SmallIncrement)
                Start-Sleep -Milliseconds 160
            }
            if (-not $Node.Current.IsOffscreen) { return }
        }
        $ancestor = $walker.GetParent($ancestor)
    }
    # WinUI may not expose a ScrollPattern for a ScrollViewer around plain panels.
    # Send real wheel input to the Settings viewport on this disposable desktop.
    [void][SidebarPilotWindows]::SetForegroundWindow($main)
    if ([SidebarPilotWindows]::GetForegroundWindow() -ne $main) {
        [void][SidebarPilotWindows]::SetCursorPos($workArea.Left + [int]($wideWidth / 2), $workArea.Top + 28)
        [SidebarPilotWindows]::Click()
    }
    if ([SidebarPilotWindows]::GetForegroundWindow() -ne $main) {
        throw 'Could not focus the isolated application for Settings wheel scrolling.'
    }
    [void][SidebarPilotWindows]::SetCursorPos($workArea.Left + $wideWidth - 125, $workArea.Top + [int]($height / 2))
    for ($i = 0; $i -lt 26 -and $Node.Current.IsOffscreen; $i++) {
        [SidebarPilotWindows]::SendWheel(-120)
        Start-Sleep -Milliseconds 150
    }
    if (-not $Node.Current.IsOffscreen) { return }
    try {
        $Node.SetFocus()
        Start-Sleep -Milliseconds 250
        if (-not $Node.Current.IsOffscreen) { return }
    } catch {
        Write-Warning "The off-screen WinUI toggle could not receive keyboard focus."
    }
    throw 'The native Settings switch could not be scrolled into the visible window.'
}

function Start-SettingsWindow {
    $script:app = [System.Diagnostics.Process]::Start($start)
    $script:main = Wait-ForAppWindow -Process $app -TitlePrefix 'LLM Gateway'
    $script:mainWindow = $main.ToInt64().ToString()
    if (-not [SidebarPilotWindows]::MoveWindow($main, $workArea.Left + 12, $workArea.Top + 12, $wideWidth, $height, $true)) {
        throw 'Could not position the native Settings test window.'
    }
    Activate-Element 'NavItemSettings' -Action 'select'
}

function Stop-SettingsWindow {
    if ($null -eq $script:app) { return }
    try {
        $app.Refresh()
        if (-not $app.HasExited) {
            $app.Kill()
            if (-not $app.WaitForExit(10000)) { throw 'Isolated app process did not stop.' }
        }
    } finally {
        $app.Dispose()
        $script:app = $null
    }
}

function Test-LocalPreference {
    param([ValidateSet('false','true')][string]$Expected)
    $query = @'
import sqlite3, sys
from pathlib import Path
db = Path(sys.argv[1]).resolve()
assert db.name == "gateway.db" and db.parent.name == "gateway-data"
with sqlite3.connect(db.as_uri() + "?mode=ro", uri=True, timeout=5) as connection:
    row = connection.execute("SELECT Value FROM app_settings WHERE Key = ?", ("ElementMarker.Enabled",)).fetchone()
assert row == (sys.argv[2],), row
'@
    $encoded = [Convert]::ToBase64String([Text.Encoding]::UTF8.GetBytes($query))
    & python -c "import base64; exec(base64.b64decode('$encoded'))" (Join-Path $data 'gateway.db') $Expected
    if ($LASTEXITCODE -ne 0) { throw 'The isolated SQLite setting was not persisted.' }
}

$manifest = [ordered]@{
    revision = $Revision
    data = 'disposable fresh profile and independent SQLite database'
    automation_engine = 'Microsoft WinApp CLI v0.8.0 and native Windows UI Automation'
    checks = @()
    status = 'incomplete'
    images = @()
}
$app = $null
$mainWindow = $null
try {
    $workArea = [System.Windows.Forms.Screen]::PrimaryScreen.WorkingArea
    $wideWidth = [Math]::Min(1180, $workArea.Width - 24)
    $height = [Math]::Min(780, $workArea.Height - 24)
    if ($wideWidth -lt 920 -or $height -lt 620) { throw 'The runner display is too small for the native smoke.' }

    Start-SettingsWindow
    $node = Wait-MarkerToggle -Expected On
    Bring-MarkerIntoView $node
    $manifest.images += Save-AppWindow -Handle $main -Name 'settings-marker-enabled' -MinWidth 900 -MinHeight 580
    $manifest.checks += 'The production Settings switch is visible and enabled by default.'
    $node.GetCurrentPattern([System.Windows.Automation.TogglePattern]::Pattern).Toggle()
    $node = Wait-MarkerToggle -Expected Off
    Test-LocalPreference -Expected false
    $manifest.images += Save-AppWindow -Handle $main -Name 'settings-marker-disabled' -MinWidth 900 -MinHeight 580
    $manifest.checks += 'The production Settings switch disables and persists the preference.'

    $google = 'SidebarGoogleQuotaVisibilitySwitch'
    $openAi = 'SidebarOpenAiQuotaVisibilitySwitch'
    $quotaNode = Wait-MarkerToggle -Expected On -Id $google
    $null = Wait-MarkerToggle -Expected On -Id $openAi
    Bring-MarkerIntoView $quotaNode
    $quotaNode.GetCurrentPattern([System.Windows.Automation.TogglePattern]::Pattern).Toggle()
    $null = Wait-MarkerToggle -Expected Off -Id $google
    $null = Wait-MarkerToggle -Expected On -Id $openAi
    $quotaDb = Join-Path $data 'gateway.db'
    $quotaCheck = Join-Path $tempDir 'read-google-quota.py'
    @'
import sqlite3
import sys
from pathlib import Path

database = Path(sys.argv[1]).resolve()
assert database.name == "gateway.db" and database.parent.name == "gateway-data"
with sqlite3.connect(database.as_uri() + "?mode=ro", uri=True, timeout=2) as connection:
    row = connection.execute(
        "SELECT Value FROM app_settings WHERE Key = ?", ("Inspiration.ShowGoogleOAuthQuota",)
    ).fetchone()
sys.exit(0 if row == ("false",) else 1)
'@ | Set-Content -LiteralPath $quotaCheck -Encoding ASCII
    $until = [DateTime]::UtcNow.AddSeconds(15)
    do {
        & python $quotaCheck $quotaDb
        $saved = $LASTEXITCODE -eq 0
        if (-not $saved) { Start-Sleep -Milliseconds 250 }
    } until ($saved -or [DateTime]::UtcNow -ge $until)
    if (-not $saved) { throw 'The Google OAuth quota preference did not persist.' }
    $manifest.images += Save-AppWindow -Handle $main -Name 'settings-quota-google-off' -MinWidth 900 -MinHeight 580
    $manifest.checks += 'Both quota switches are enabled; turning Google off leaves OpenAI on.'

    Stop-SettingsWindow
    Start-SettingsWindow
    $quotaNode = Wait-MarkerToggle -Expected Off -Id $google
    $null = Wait-MarkerToggle -Expected On -Id $openAi
    $quotaNode.GetCurrentPattern([System.Windows.Automation.TogglePattern]::Pattern).Toggle()
    $null = Wait-MarkerToggle -Expected On -Id $google
    $manifest.checks += 'The Google quota choice survives application restart and can be enabled again.'
    $node = Wait-MarkerToggle -Expected Off
    Bring-MarkerIntoView $node
    $manifest.checks += 'A fresh application process reads the disabled preference.'
    $node.GetCurrentPattern([System.Windows.Automation.TogglePattern]::Pattern).Toggle()
    $null = Wait-MarkerToggle -Expected On
    Test-LocalPreference -Expected true
    $manifest.checks += 'The same production switch re-enables the preference without restarting.'
    $manifest.status = 'passed'
    Write-Host "Verified production WinUI Settings switch and restart persistence at $Revision."
} catch {
    if ($mainWindow) {
        Invoke-WinApp -Command @('ui', 'inspect', '-w', $mainWindow, '--depth', '8') -AllowFailure | Out-Host
    }
    throw
} finally {
    $manifest | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath (Join-Path $ArtifactDirectory 'manifest.json') -Encoding UTF8
    Stop-SettingsWindow
}
