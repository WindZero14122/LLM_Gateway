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
    [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr hwnd);
    [DllImport("user32.dll")] public static extern IntPtr SetThreadDpiAwarenessContext(IntPtr dpiContext);
    [StructLayout(LayoutKind.Sequential)] private struct MouseInput
    {
        public int x, y, data;
        public uint flags, time;
        public UIntPtr extra;
    }
    [StructLayout(LayoutKind.Sequential)] private struct Input
    {
        public uint type;
        public MouseInput mouse;
    }
    [DllImport("user32.dll", SetLastError = true)] private static extern uint SendInput(uint count, Input[] input, int size);
    [DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern IntPtr WindowFromPoint(Point point);
    [DllImport("user32.dll")] private static extern IntPtr GetAncestor(IntPtr hwnd, uint flags);
    [StructLayout(LayoutKind.Sequential)] private struct Point { public int x, y; }
    public static IntPtr TopWindowAt(int x, int y) { return GetAncestor(WindowFromPoint(new Point { x = x, y = y }), 2); }
    [DllImport("user32.dll")] private static extern int GetSystemMetrics(int index);
    public static void MoveHeldPointer(int x, int y)
    {
        // Send absolute mouse motion through the same native input queue as the held button.
        var left = GetSystemMetrics(76);
        var top = GetSystemMetrics(77);
        var width = GetSystemMetrics(78);
        var height = GetSystemMetrics(79);
        var nx = (int)((x - left + 0.5) * 65536 / width);
        var ny = (int)((y - top + 0.5) * 65536 / height);
        Mouse(0xC001, 0, nx, ny);
    }
    public static void Mouse(uint flags, int data, int x = 0, int y = 0)
    {
        var packet = new Input { type = 0, mouse = new MouseInput { flags = flags, data = data, x = x, y = y } };
        if (SendInput(1, new[] { packet }, Marshal.SizeOf(typeof(Input))) != 1)
            throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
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
$trace = Join-Path $captureRoot 'pointer-trace.txt'
$start.EnvironmentVariables['RACE_POOL_DRAG_DIAGNOSTICS'] = $trace

Add-Type -AssemblyName UIAutomationClient
Add-Type -AssemblyName UIAutomationTypes
function Get-AppElement([string]$AutomationId) {
    $root = [System.Windows.Automation.AutomationElement]::FromHandle($main)
    $condition = [System.Windows.Automation.PropertyCondition]::new(
        [System.Windows.Automation.AutomationElement]::AutomationIdProperty, $AutomationId)
    $element = $root.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $condition)
    if ($null -eq $element) { throw "Missing UI Automation element $AutomationId." }
    return $element
}
function Set-EditValue([string]$AutomationId, [string]$Text) {
    $editor = Get-AppElement $AutomationId
    $editor.GetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern).SetValue($Text)
}

function Invoke-SqliteFixture([string]$Code) {
    $database = Join-Path $data 'gateway.db'
    $encoded = [Convert]::ToBase64String([Text.Encoding]::UTF8.GetBytes($Code))
    & python -c "import base64; exec(base64.b64decode('$encoded'))" $database
    if ($LASTEXITCODE -ne 0) { throw 'Isolated SQLite fixture operation failed.' }
}

function Get-ProviderScrollPercent {
    $providerList = Get-AppElement 'ProviderList'
    $pattern = $providerList.GetCurrentPattern([System.Windows.Automation.ScrollPattern]::Pattern)
    return $pattern.Current.VerticalScrollPercent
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
    if (-not $mainWindow) { throw 'Application window was not resolved.' }

    Activate-Element 'AddProviderButton'
    Wait-Element 'ProviderAddType'
    Activate-Element 'ProviderAddType' -Action 'expand'
    Wait-Element 'Basalt（网关托管）'
    Invoke-WinApp -Command @('ui', 'click', 'Basalt（网关托管）', '--type', 'ListItem', '-w', $mainWindow) | Out-Host
    Wait-Element 'ProviderAddNameBox'
    Set-EditValue 'ProviderAddNameBox' 'Basalt UI Fixture'
    Activate-Element '保存'
    Wait-Element 'ProviderAddType' -Gone
    Wait-Element 'Basalt UI Fixture'
    Invoke-WinApp -Command @('ui', 'click', 'Basalt UI Fixture', '-w', $mainWindow) | Out-Host
    Wait-Element 'ProviderDetailBackButton'
    Wait-Element 'Basalt 托管配置'
    Wait-Element 'BasaltManagedStatus'
    Wait-Element 'BasaltPickModel'
    Wait-Element 'ConfigureBasalt' -Gone
    $button = (Get-AppElement 'BasaltPickModel').Current
    if ($button.Name -ne '添加模型文件' -or -not $button.IsEnabled -or $button.IsOffscreen) {
        throw 'Basalt file button is not visible and enabled in the detail page.'
    }
    $manifest.checks += 'Basalt form loads inline and the model-file action is available without a third page'
    $manifest.images += Save-AppWindow -Handle $main -Name '01-basalt-provider-detail' -MinWidth 900 -MinHeight 580

    # Exercise the genuine native file picker and cancel without touching a real model file.
    Activate-Element 'BasaltPickModel'
    $shell = New-Object -ComObject WScript.Shell
    Start-Sleep -Milliseconds 850
    if ((Get-AppElement 'BasaltPickModel').Current.IsEnabled) { throw 'The native file picker did not enter the pending state.' }
    $shell.SendKeys('{ESC}')
    $deadline = [DateTime]::UtcNow.AddSeconds(14)
    do {
        Start-Sleep -Milliseconds 200
        $enabled = (Get-AppElement 'BasaltPickModel').Current.IsEnabled
    } until ($enabled -or [DateTime]::UtcNow -ge $deadline)
    if (-not $enabled) { throw 'Cancel did not return to the Basalt form.' }
    $manifest.checks += 'native picker can be canceled and its action re-enables'

    Activate-Element 'ProviderDetailBackButton'
    Wait-Element 'BasaltPickModel' -Gone
    Wait-Element 'AddProviderButton'
    $manifest.checks += 'going back clears the inline editor and the Basalt-only action'
    # Restart with a long list of disabled fixtures confined to the disposable data root.
    $app.Kill()
    if (-not $app.WaitForExit(10000)) { throw 'Fixture app did not exit for seeding.' }
    $app.Dispose()
    $app = $null
    Invoke-SqliteFixture @'
import sqlite3,sys
with sqlite3.connect(sys.argv[1]) as db:
    for n in range(32):
        db.execute("""
          INSERT INTO providers (Id,Name,BaseUrl,ProtectedApiKey,Kind,Enabled,TestConcurrency,SortOrder,CreatedAtUtc,UpdatedAtUtc)
          SELECT ?,?,'http://127.0.0.1:1/v1',ProtectedApiKey,'OpenAiCompatibleApiKey',0,1,?,CreatedAtUtc,UpdatedAtUtc
          FROM providers WHERE Name='Basalt UI Fixture'
        """,(f'wheel-fixture-{n:02}',f'Wheel fixture {n:02}',n-100))
    assert db.execute("select count(*) from providers where Id like 'wheel-fixture-%'").fetchone()[0] == 32
'@
    $app = [System.Diagnostics.Process]::Start($start)
    $main = Wait-ForAppWindow -Process $app -TitlePrefix 'LLM Gateway'
    $mainWindow = $main.ToInt64().ToString()
    [void][SidebarPilotWindows]::SetThreadDpiAwarenessContext([IntPtr](-4))
    [void][SidebarPilotWindows]::MoveWindow($main, $workArea.Left + 12, $workArea.Top + 12, $width, $height, $true)
    [void][SidebarPilotWindows]::SetForegroundWindow($main)
    Activate-Element 'NavItemProviders' -Action 'select'
    Wait-Element 'ProviderList'
    Wait-Element 'wheel-fixture-00'
    $card = (Get-AppElement 'wheel-fixture-00').Current.BoundingRectangle
    $list = (Get-AppElement 'ProviderList').Current.BoundingRectangle
    $x = [int]($card.Left + 36)
    $y = [int]($card.Top + ($card.Height / 2))
    $dragY = [int]($list.Top + ($list.Height / 2))
    $before = Get-ProviderScrollPercent
    if ($before -ne 0 -or $dragY -lt $list.Top + 96 -or $dragY -gt $list.Bottom - 96) {
        throw "Invalid list viewport for a wheel-only test: scroll=$before."
    }
    if ([SidebarPilotWindows]::GetForegroundWindow() -ne $main) {
        [void]$shell.AppActivate($app.Id)
        Start-Sleep -Milliseconds 200
    }
    if ([SidebarPilotWindows]::GetForegroundWindow() -ne $main -or
        [SidebarPilotWindows]::TopWindowAt($x, $y) -ne $main) {
        throw "Fixture window is not foreground or is obstructed at ($x,$y)."
    }
    Write-Host "ProviderList=$list first heading=$card; pointer ($x,$y) -> ($x,$dragY)."
    if (-not [SidebarPilotWindows]::SetCursorPos($x, $y)) { throw 'Cannot position the pointer.' }
    Start-Sleep -Milliseconds 200
    [SidebarPilotWindows]::Mouse(2, 0, 0, 0) # left button down
    try {
        Start-Sleep -Milliseconds 240
        for ($n=1; $n -le 12; $n++) {
            $nextY = [int]($y + ($dragY - $y) * $n / 12)
            [SidebarPilotWindows]::MoveHeldPointer($x, $nextY)
            Start-Sleep -Milliseconds 38
        }
        $deadline = [DateTime]::UtcNow.AddSeconds(3)
        do {
            Start-Sleep -Milliseconds 120
            $dragTrace = if (Test-Path -LiteralPath $trace) { Get-Content -LiteralPath $trace -Raw }
        } until ($dragTrace -match 'provider-sort dragging' -or [DateTime]::UtcNow -ge $deadline)
        if ($dragTrace -notmatch 'provider-sort dragging') {
            throw "The fixture did not enter provider reorder. Trace: $dragTrace"
        }
        if ((Get-ProviderScrollPercent) -ne $before) { throw 'The drag moved the viewport before wheel input.' }
        for ($i=0; $i -lt 36; $i++) {
            [SidebarPilotWindows]::Mouse(2048, -120, 0, 0) # mouse wheel only; cursor remains fixed
            Start-Sleep -Milliseconds 100
        }
        $after = Get-ProviderScrollPercent
        if ($after -le $before) { throw "Viewport did not scroll during the drag ($before -> $after)." }
        $afterDown = $after
        [SidebarPilotWindows]::Mouse(2048, 120, 0, 0)
        Start-Sleep -Milliseconds 350
        $afterUp = Get-ProviderScrollPercent
        if ($afterUp -ge $afterDown -or $afterUp -le $before) {
            throw "Reverse wheel did not scroll the same viewport ($afterDown -> $afterUp)."
        }
        $manifest.checks += "while mouse remained fixed and pressed, wheel scrolled down then up ($before -> $afterDown -> $afterUp percent)"
    } finally {
        [SidebarPilotWindows]::Mouse(4, 0, 0, 0) # always release on failure too
    }
    $deadline = [DateTime]::UtcNow.AddSeconds(12)
    do {
        Start-Sleep -Milliseconds 250
        $order = Invoke-SqliteFixture @'
import sqlite3,sys
with sqlite3.connect(sys.argv[1]) as db:
    row=db.execute("select Value from app_settings where Key='Provider.CardOrder'").fetchone()
    print(row[0] if row else '[]')
'@
        $ids = $order | ConvertFrom-Json
    } until ($ids.Count -gt 1 -or [DateTime]::UtcNow -ge $deadline)
    if ([array]::IndexOf(@($ids),'wheel-fixture-00') -le 0) {
        throw 'Dropping after scrolling did not persist the expected reordered provider.'
    }
    $manifest.checks += 'dropping after scrolling persists provider order'
    $manifest.status = 'passed'
    Write-Host "Verified native Basalt editor, picker cancel, and wheel drag/drop on $Revision."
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
