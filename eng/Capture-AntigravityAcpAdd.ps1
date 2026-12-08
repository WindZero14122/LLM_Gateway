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
    param([IntPtr]$Handle, [string]$Name, [int]$MinWidth, [int]$MinHeight, [switch]$ScreenFirst)
    # Prevent hovering native tooltips from expanding the same-process capture.
    [void][SidebarPilotWindows]::SetCursorPos($workArea.Left + 2, $workArea.Top + 2)
    Start-Sleep -Milliseconds 350
    $pending = Join-Path $captureRoot "$Name.png"
    $destination = Join-Path $ArtifactDirectory "$Name.png"
    $target = $Handle.ToInt64().ToString()
    $modes = if ($ScreenFirst) { @('screen', 'window') } else { @('window', 'screen') }
    foreach ($capture in $modes) {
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

function Read-ProviderIds {
    $database = Join-Path $data 'gateway.db'
    $deadline = [DateTime]::UtcNow.AddSeconds(20)
    do {
        if (Test-Path -LiteralPath $database -PathType Leaf) {
            $statement = @'
import sqlite3,sys
with sqlite3.connect(sys.argv[1]) as db:
    print('\n'.join(row[0] for row in db.execute('SELECT Id FROM providers ORDER BY Id')))
'@
            $encoded = [Convert]::ToBase64String([Text.Encoding]::UTF8.GetBytes($statement))
            $ids = & python -c "import base64; exec(base64.b64decode('$encoded'))" $database
            if ($LASTEXITCODE -eq 0) { return ($ids -join [Environment]::NewLine) }
        }
        Start-Sleep -Milliseconds 300
    } until ([DateTime]::UtcNow -ge $deadline)
    throw 'Could not read the isolated configuration database.'
}

$manifest = [ordered]@{
    revision = $Revision
    data = 'isolated fresh runner profile; no upstream login, CLI auth, or credentials used'
    automation_engine = 'Microsoft WinApp CLI v0.8.0'
    checks = @()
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
    if ($width -lt 920 -or $height -lt 620) { throw 'The runner display is too small for the native smoke.' }
    if (-not [SidebarPilotWindows]::MoveWindow($main, $workArea.Left + 12, $workArea.Top + 12, $width, $height, $true)) {
        throw 'Could not position the native main window.'
    }
    Activate-Element 'NavItemProviders' -Action 'select'
    Wait-Element 'AddProviderButton'
    Wait-Element 'AddAcpProvider' -Gone
    $before = Read-ProviderIds
    $manifest.checks += 'provider page has no standalone ACP action'
    $manifest.images += Save-AppWindow -Handle $main -Name '01-provider-list' -MinWidth 900 -MinHeight 580

    Activate-Element 'AddProviderButton'
    Wait-Element 'ProviderAddType'
    Wait-Element 'ProviderAddUrlBox'
    Wait-Element 'ProviderAddApiKeyBox'
    Activate-Element 'ProviderAddType' -Action 'expand'
    Wait-Element 'Antigravity ACP'
    Wait-Element 'OpenAI 兼容 API'
    Wait-Element '阿里云百炼'
    Wait-Element 'Basalt（网关托管）'
    $manifest.checks += 'actual provider dropdown contains all four choices'
    $manifest.images += Save-AppWindow -Handle $main -Name '02-provider-dropdown' -MinWidth 900 -MinHeight 580 -ScreenFirst
    Invoke-WinApp -Command @('ui', 'click', 'Antigravity ACP', '--type', 'ListItem', '-w', $mainWindow) | Out-Host
    Wait-Element '继续'
    Wait-Element 'ProviderAddNameBox' -Gone
    Wait-Element 'ProviderAddUrlBox' -Gone
    Wait-Element 'ProviderAddApiKeyBox' -Gone
    Wait-Element 'ProviderAddBailianMode' -Gone
    $manifest.images += Save-AppWindow -Handle $main -Name '03-acp-continue' -MinWidth 900 -MinHeight 580
    Activate-Element '取消'
    Wait-Element 'ProviderAddType' -Gone
    Wait-Element 'AcpConfiguration1' -Gone
    if ((Read-ProviderIds) -cne $before) { throw 'Cancel in Add Provider changed the saved provider IDs.' }
    $manifest.checks += 'cancel from first modal neither opened ACP setup nor wrote a provider'

    Activate-Element 'AddProviderButton'
    Wait-Element 'ProviderAddType'
    Activate-Element 'ProviderAddType' -Action 'expand'
    Wait-Element 'Antigravity ACP'
    Invoke-WinApp -Command @('ui', 'click', 'Antigravity ACP', '--type', 'ListItem', '-w', $mainWindow) | Out-Host
    Wait-Element '继续'
    Activate-Element '继续'
    Wait-Element 'ProviderAddType' -Gone
    Wait-Element 'AcpConfiguration1'
    Wait-Element '测试握手'
    if ((Read-ProviderIds) -cne $before) { throw 'Opening ACP setup wrote a provider before save.' }
    $manifest.checks += 'continue closed the first modal before opening original ACP setup; no placeholder persisted'
    $manifest.images += Save-AppWindow -Handle $main -Name '04-original-acp-setup' -MinWidth 900 -MinHeight 580
    Activate-Element '取消'
    Wait-Element 'AcpConfiguration1' -Gone
    Wait-Element 'AddProviderButton'
    if ((Read-ProviderIds) -cne $before) { throw 'Cancel in ACP setup changed the saved provider IDs.' }
    $manifest.checks += 'cancel from original ACP setup did not write a provider'
    $manifest.status = 'passed'
    Write-Host "Verified native provider dropdown, ACP handoff and both cancel paths on $Revision."
} catch {
    if ($mainWindow) {
        Invoke-WinApp -Command @('ui', 'inspect', '-w', $mainWindow, '--depth', '8') -AllowFailure | Out-Host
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
