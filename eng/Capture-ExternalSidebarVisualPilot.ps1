[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$AppExecutable,
    [Parameter(Mandatory)][string]$WinAppExecutable,
    [Parameter(Mandatory)][string]$ArtifactDirectory,
    [Parameter(Mandatory)][ValidateSet('before', 'after')][string]$Variant,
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

function Get-LauncherElement {
    param([string]$WindowHandle)
    $json = Invoke-WinApp -Command @('ui', 'get-property', 'OpenExternalSidebarButton', '-w', $WindowHandle, '-p', 'Name', '--json')
    $element = ($json -join [Environment]::NewLine | ConvertFrom-Json).element
    if ($null -eq $element -or $element.isOffscreen -or -not $element.isEnabled -or
        $element.name -cne '打开外置侧边栏' -or $element.type -ne 'Button' -or -not $element.isInvokable) {
        throw 'The visible toolbar button must retain its original automation name and InvokePattern.'
    }
    return $element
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
    variant = $Variant
    data = 'fresh synthetic runner profile; no provider credentials, real requests, or local user data'
    automation_engine = 'Microsoft WinApp CLI v0.8.0'
    launcher = $null
    interaction = $null
    launcher_geometry = [ordered]@{}
    status = 'incomplete'
    images = @()
}
$app = $null
try {
    $app = [System.Diagnostics.Process]::Start($start)
    $main = Wait-ForAppWindow -Process $app -TitlePrefix 'LLM Gateway'
    $mainWindow = $main.ToInt64().ToString()
    $workArea = [System.Windows.Forms.Screen]::PrimaryScreen.WorkingArea
    $width = [Math]::Min(1180, $workArea.Width - 24)
    $height = [Math]::Min(780, $workArea.Height - 24)
    Write-Host "Runner desktop work area: $($workArea.Width)x$($workArea.Height); requested main window: $($width)x$($height)."
    if ($width -lt 920 -or $height -lt 600) {
        throw 'The Windows display is too small for a meaningful Home header and navigation capture.'
    }
    if (-not [SidebarPilotWindows]::MoveWindow($main, $workArea.Left + 12, $workArea.Top + 12, $width, $height, $true)) {
        throw 'The actual Home window could not be positioned.'
    }

    Invoke-WinApp -Command @('ui', 'wait-for', '复制 Base URL', '-w', $mainWindow, '--timeout', '20000') | Out-Host
    $launcher = 'OpenExternalSidebarButton'
    $manifest['launcher'] = $launcher
    Invoke-WinApp -Command @('ui', 'wait-for', $launcher, '-w', $mainWindow, '--timeout', '15000') | Out-Host
    Invoke-WinApp -Command @('ui', 'wait-for', 'NavItemInspiration', '-w', $mainWindow, '--gone', '--timeout', '5000') | Out-Host
    if (@([SidebarPilotWindows]::VisibleWindows($app.Id, '侧边栏-')).Count -ne 0) {
        throw 'The companion window should not exist before invoking the actual launcher.'
    }
    # The startup info bar auto-dismisses; capture both revisions after it settles.
    Start-Sleep -Seconds 6
    $normalLauncher = Get-LauncherElement -WindowHandle $mainWindow
    $manifest['launcher_geometry']['normal'] = @{ x = $normalLauncher.x; y = $normalLauncher.y; width = $normalLauncher.width; height = $normalLauncher.height }
    $manifest['images'] += Save-AppWindow -Handle $main -Name "$Variant-home-normal" -MinWidth 900 -MinHeight 580

    $narrowWidth = 720
    if (-not [SidebarPilotWindows]::MoveWindow($main, $workArea.Left + 12, $workArea.Top + 12, $narrowWidth, $height, $true)) {
        throw 'The actual Home window could not be resized to the narrow comparison size.'
    }
    Start-Sleep -Milliseconds 1000
    $narrowLauncher = Get-LauncherElement -WindowHandle $mainWindow
    $manifest['launcher_geometry']['narrow'] = @{ x = $narrowLauncher.x; y = $narrowLauncher.y; width = $narrowLauncher.width; height = $narrowLauncher.height }
    if ($narrowLauncher.x -lt $workArea.Left -or ($narrowLauncher.x + $narrowLauncher.width) -gt ($workArea.Left + 12 + $narrowWidth) -or
        [Math]::Abs($narrowLauncher.width - $normalLauncher.width) -gt 2 -or
        [Math]::Abs($narrowLauncher.height - $normalLauncher.height) -gt 2) {
        throw 'The toolbar button is clipped at the narrow window size.'
    }
    if ($Variant -eq 'after' -and ($narrowLauncher.y - $normalLauncher.y) -lt 20) {
        throw 'The candidate should place the toolbar on the second row only in the narrow layout.'
    }
    $manifest['images'] += Save-AppWindow -Handle $main -Name "$Variant-home-narrow" -MinWidth 680 -MinHeight 580
    $action = 'invoke'
    Invoke-WinApp -Command @('ui', 'invoke', $launcher, '-w', $mainWindow, '--action', $action) -AllowFailure | Out-Host
    if ($script:WinAppExit -ne 0) {
        Invoke-WinApp -Command @('ui', 'click', $launcher, '-w', $mainWindow) | Out-Host
        $action = 'mouse-click'
    }
    $manifest['interaction'] = $action

    $sidebar = Wait-ForAppWindow -Process $app -TitlePrefix '侧边栏-'
    if ($sidebar -eq $main) { throw 'Expected a distinct top-level external sidebar window.' }
    Invoke-WinApp -Command @('ui', 'wait-for', 'SidebarBrowserTabButton', '-w', $sidebar.ToInt64().ToString(), '--timeout', '15000') | Out-Host
    Start-Sleep -Milliseconds 800
    $manifest['images'] += Save-AppWindow -Handle $sidebar -Name "$Variant-external-sidebar" -MinWidth 270 -MinHeight 370
    $manifest['status'] = 'passed'
    Write-Host "Verified $launcher opened the actual separate sidebar window on $Variant ($Revision)."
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
