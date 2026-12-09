[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$AppExecutable,
    [Parameter(Mandatory)][string]$WinAppExecutable,
    [Parameter(Mandatory)][string]$ArtifactDirectory,
    [Parameter(Mandatory)][ValidatePattern('^[a-f0-9]{40}$')][string]$Revision
)
$ErrorActionPreference = 'Stop'
if ($env:GITHUB_ACTIONS -ne 'true' -or $env:RUNNER_ENVIRONMENT -ne 'github-hosted' -or -not $env:RUNNER_TEMP) {
    throw 'Run only on a disposable GitHub-hosted Windows runner.'
}
if (-not [Environment]::UserInteractive -or (Get-Process -Id $PID).SessionId -eq 0) {
    throw 'No interactive Windows desktop is available.'
}
Add-Type -AssemblyName UIAutomationClient
Add-Type -AssemblyName UIAutomationTypes
Add-Type -AssemblyName WindowsBase
Add-Type @'
using System;
using System.Runtime.InteropServices;
public static class SidebarAcceptanceInput
{
    [DllImport("user32.dll")] public static extern IntPtr SetThreadDpiAwarenessContext(IntPtr context);
    [DllImport("user32.dll")] public static extern uint GetDpiForWindow(IntPtr hwnd);
    [DllImport("user32.dll")] public static extern bool SetWindowPos(IntPtr hwnd, IntPtr after, int x, int y, int cx, int cy, uint flags);
    [DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr hwnd);
    [DllImport("user32.dll")] public static extern bool SetCursorPos(int x,int y);
    [StructLayout(LayoutKind.Sequential)] private struct MouseInput { public int x, y, data; public uint flags, time; public UIntPtr extra; }
    [StructLayout(LayoutKind.Sequential)] private struct Input { public uint type; public MouseInput mouse; }
    [StructLayout(LayoutKind.Sequential)] private struct Point { public int x, y; }
    [DllImport("user32.dll", SetLastError = true)] private static extern uint SendInput(uint count, Input[] input, int size);
    [DllImport("user32.dll")] private static extern int GetSystemMetrics(int i);
    [DllImport("user32.dll")] private static extern IntPtr WindowFromPoint(Point point);
    [DllImport("user32.dll")] private static extern IntPtr GetAncestor(IntPtr hwnd, uint flags);
    public static IntPtr TopWindowAt(int x, int y) { return GetAncestor(WindowFromPoint(new Point { x=x, y=y }), 2); }
    public static void Mouse(uint flags, int data, int x=0, int y=0)
    {
        var packet = new Input { type=0, mouse=new MouseInput { flags=flags, data=data, x=x, y=y } };
        if (SendInput(1, new[] { packet }, Marshal.SizeOf(typeof(Input))) != 1)
            throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
    }
    public static void MoveHeld(int x, int y)
    {
        var nx = (int)((x - GetSystemMetrics(76) + 0.5) * 65536 / GetSystemMetrics(78));
        var ny = (int)((y - GetSystemMetrics(77) + 0.5) * 65536 / GetSystemMetrics(79));
        Mouse(0xC001, 0, nx, ny);
    }
}
'@
$previousDpiContext = [SidebarAcceptanceInput]::SetThreadDpiAwarenessContext([IntPtr](-4))
if ($previousDpiContext -eq [IntPtr]::Zero) { throw 'Cannot set a physical-coordinate test context.' }
$names = @('Inspiration','Files','Cost','Browser','Terminal')
$fixture = Join-Path $env:RUNNER_TEMP ('sidebar-acceptance-' + [Guid]::NewGuid().ToString('N'))
[void][IO.Directory]::CreateDirectory($fixture)
$exeFile = (Resolve-Path -LiteralPath $AppExecutable).Path
$winApp = (Resolve-Path -LiteralPath $WinAppExecutable).Path
[void][IO.Directory]::CreateDirectory($ArtifactDirectory)
$start = [System.Diagnostics.ProcessStartInfo]::new()
$start.FileName = $exeFile
$start.WorkingDirectory = Split-Path -Parent $exeFile
$start.UseShellExecute = $false
$start.EnvironmentVariables['LLMGATEWAY_DATA_DIRECTORY'] = $fixture
foreach ($binding in @{
    USERPROFILE='profile'; HOME='profile'; APPDATA='profile/AppData/Roaming';
    LOCALAPPDATA='profile/AppData/Local'; CODEX_HOME='codex'; TEMP='temp'; TMP='temp'
}.GetEnumerator()) {
    $value = Join-Path $fixture $binding.Value
    [void][IO.Directory]::CreateDirectory($value)
    $start.EnvironmentVariables[$binding.Key] = $value
}
$report = [ordered]@{ Revision=$Revision; Passed=$false; Checks=@(); Screenshots=@() }
$proc = $null
function Until([scriptblock]$Probe, [string]$Failure) {
    $end = [DateTime]::UtcNow.AddSeconds(28)
    do {
        $result = & $Probe
        if ($result) { return $result }
        Start-Sleep -Milliseconds 150
    } until ([DateTime]::UtcNow -ge $end)
    throw $Failure
}
function Find($Root, [string]$Value, [switch]$ByName) {
    $property = if ($ByName) { [System.Windows.Automation.AutomationElement]::NameProperty }
                else { [System.Windows.Automation.AutomationElement]::AutomationIdProperty }
    $condition = [System.Windows.Automation.PropertyCondition]::new($property, $Value)
    $Root.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $condition)
}
function WindowWith([string]$ControlId) {
    $root = [System.Windows.Automation.AutomationElement]::RootElement
    $cond = [System.Windows.Automation.PropertyCondition]::new([System.Windows.Automation.AutomationElement]::ProcessIdProperty, $proc.Id)
    foreach ($w in $root.FindAll([System.Windows.Automation.TreeScope]::Children, $cond)) {
        if ($w.Current.NativeWindowHandle -and (Find $w $ControlId)) { return $w }
    }
}
function AssertForeground($Window) {
    if ($Window.Current.ProcessId -ne $proc.Id) { throw 'Input target has the wrong process ID.' }
    $handle = [IntPtr]$Window.Current.NativeWindowHandle
    [void][SidebarAcceptanceInput]::SetForegroundWindow($handle)
    [void](Until { [SidebarAcceptanceInput]::GetForegroundWindow() -eq $handle } 'Fixture window was not foreground; no input sent.')
}
function PointAt($Window, $Element, [double]$Frac = 0.5, [switch]$Held) {
    $b = $Element.Current.BoundingRectangle
    if ($b.IsEmpty -or $Element.Current.IsOffscreen) { throw "Not visible: $($Element.Current.AutomationId)" }
    $x = [int]($b.X + $b.Width * $Frac)
    $y = [int]($b.Y + $b.Height/2)
    $handle = [IntPtr]$Window.Current.NativeWindowHandle
    if ([SidebarAcceptanceInput]::GetForegroundWindow() -ne $handle -or
        [SidebarAcceptanceInput]::TopWindowAt($x,$y) -ne $handle) { throw 'Fixture control is not the top-level pointer target.' }
    if ($Held) { [SidebarAcceptanceInput]::MoveHeld($x,$y); return }
    if (-not [SidebarAcceptanceInput]::SetCursorPos($x,$y)) { throw 'Cannot position pointer.' }
}
function Mouse([uint32]$Flag, [int]$Data = 0) { [SidebarAcceptanceInput]::Mouse($Flag, $Data, 0, 0) }
function SaveScreenshot($Window, [string]$Name) {
    $file = Join-Path $ArtifactDirectory ($Name + '.png')
    $hwnd = ([IntPtr]$Window.Current.NativeWindowHandle).ToInt64().ToString()
    & $winApp ui screenshot -w $hwnd -o $file | Out-Host
    if ($LASTEXITCODE -ne 0 -or -not (Test-Path -LiteralPath $file -PathType Leaf)) {
        & $winApp ui screenshot -w $hwnd -o $file --capture-screen | Out-Host
    }
    if ($LASTEXITCODE -ne 0 -or -not (Test-Path -LiteralPath $file -PathType Leaf)) { throw "Could not capture $Name." }
    $report.Screenshots += $Name + '.png'
}
function Click($Window, $Element) {
    AssertForeground $Window
    PointAt $Window $Element
    Mouse 2
    Start-Sleep -Milliseconds 65
    Mouse 4
}
function Tab($Window, [string]$Name) {
    Find $Window ("Sidebar" + $Name + "TabButton")
}
function CurrentOrder($Window) {
    $items = foreach ($n in $names) {
        $tab = Tab $Window $n
        if ($null -eq $tab -or $tab.Current.IsOffscreen -or $tab.Current.BoundingRectangle.IsEmpty) { return '' }
        [pscustomobject]@{Name=$n; X=$tab.Current.BoundingRectangle.X}
    }
    ($items | Sort-Object X | ForEach-Object Name) -join '|'
}
function CurrentSelection($Window) {
    ($names | Where-Object {
        $element = Tab $Window $_
        $pattern = $element.GetCurrentPattern([System.Windows.Automation.TogglePattern]::Pattern)
        $pattern.Current.ToggleState -eq [System.Windows.Automation.ToggleState]::On
    }) -join '|'
}
function Resize($Window, [int]$Width) {
    $hwnd = [IntPtr]$Window.Current.NativeWindowHandle
    $dpi = [SidebarAcceptanceInput]::GetDpiForWindow($hwnd)
    if (-not $dpi) { throw 'Could not determine sidebar DPI.' }
    if (-not [SidebarAcceptanceInput]::SetWindowPos($hwnd, [IntPtr]::Zero, 20,20, [int]($Width*$dpi/96), [int](530*$dpi/96), 0x14)) { throw 'Could not resize sidebar.' }
    [void](Until { [Math]::Abs($Window.Current.BoundingRectangle.Width*96/$dpi - $Width) -le 4 } 'Sidebar did not resize.')
    return $dpi
}
function OpenFixture([string]$Phase) {
    $script:proc = [System.Diagnostics.Process]::Start($start)
    $main = Until {
        if ($proc.HasExited) { throw "$Phase fixture exited early with code $($proc.ExitCode)." }
        WindowWith 'OpenExternalSidebarButton'
    } "$Phase fixture main window unavailable."
    $launch = Until {
        $button = Find $main 'OpenExternalSidebarButton'
        if ($button -and $button.Current.IsEnabled) { $button }
    } "$Phase fixture sidebar launcher not enabled."
    $invoke = $launch.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern)
    $invoke.Invoke()
    Until {
        if ($proc.HasExited) { throw "$Phase fixture exited opening sidebar, code $($proc.ExitCode)." }
        WindowWith 'SidebarInspirationTabButton'
    } "$Phase fixture external sidebar unavailable after UIA Invoke."
}
function CloseFixture {
    if ($proc -and -not $proc.HasExited) {
        Stop-Process -InputObject $proc -Force
        if (-not $proc.WaitForExit(7000)) { throw 'Fixture process did not terminate.' }
    }
}
function DbOrder {
    if (-not (Test-Path -LiteralPath (Join-Path $fixture 'gateway.db'))) { return '' }
    $query = 'import sqlite3,sys; c=sqlite3.connect(sys.argv[1]); r=c.execute("SELECT Value FROM app_settings WHERE Key = ?", ("Inspiration.TabOrder",)).fetchone(); print(r[0] if r else "")'
    & python -c $query (Join-Path $fixture 'gateway.db')
    if ($LASTEXITCODE -ne 0) { throw 'Could not read fixture SQLite database.' }
}
try {
    $win = OpenFixture 'Initial'
    $dpi = Resize $win 500
    $expected = 'Cost|Inspiration|Files|Browser|Terminal'
    [void](Until { (CurrentOrder $win) -eq 'Inspiration|Files|Cost|Browser|Terminal' } 'Default layout-order check failed.')
    $wide = (Tab $win 'Inspiration').Current.BoundingRectangle.Width
    Click $win (Tab $win 'Files')
    [void](Until { (CurrentSelection $win) -eq 'Files' } 'Short click did not navigate to Files.')
    AssertForeground $win
    PointAt $win (Tab $win 'Cost')
    try {
        Mouse 2
        Start-Sleep -Milliseconds 550
        PointAt $win (Tab $win 'Inspiration') 0.46 -Held
        Start-Sleep -Milliseconds 160
        if ([SidebarAcceptanceInput]::GetForegroundWindow() -ne [IntPtr]$win.Current.NativeWindowHandle) { throw 'Focus changed during drag.' }
    } finally { Mouse 4 }
    [void](Until { (CurrentOrder $win) -eq $expected } 'Native long-press and drag did not reorder rendered tabs.')
    if ((CurrentSelection $win) -ne 'Files') { throw 'Drag activated a different tab.' }
    $report.Checks += 'Short click selected Files; Cost moved first using native press-hold-drag while Files stayed selected.'
    SaveScreenshot $win '01-wide-reordered'
    [void](Until { (DbOrder) -eq 'cost|inspiration|files|browser|terminal' } 'Committed tab order was not persisted.')
    $narrowDpi = Resize $win 324
    $narrow = (Tab $win 'Cost').Current.BoundingRectangle.Width
    if ([Math]::Abs($wide*96/$dpi - 62) -gt 2 -or [Math]::Abs($wide*96/$dpi - $narrow*96/$narrowDpi) -gt 2) {
        throw 'Tab width is not 62 DIP at both actual window sizes.'
    }
    $menu = Find $win '打开项目菜单' -ByName
    if ($null -eq $menu -or $menu.Current.IsOffscreen) { throw 'Hamburger clipped with the tab strip.' }
    $menuX = $menu.Current.BoundingRectangle.X
    AssertForeground $win
    $filesX = (Tab $win 'Files').Current.BoundingRectangle.X
    PointAt $win (Tab $win 'Files')
    foreach ($i in 1..3) { Mouse 0x800 -120; Start-Sleep -Milliseconds 110 }
    [void](Until {
        $b = (Tab $win 'Terminal').Current.BoundingRectangle
        -not $b.IsEmpty -and -not (Tab $win 'Terminal').Current.IsOffscreen -and ($b.Right -le $menuX + 3) -and
            ([Math]::Abs($b.Width*96/$narrowDpi - 62) -le 2) -and
            ((Tab $win 'Files').Current.BoundingRectangle.X -lt $filesX - 5)
    } 'Narrow window did not reveal Terminal through actual wheel movement.')
    if ([Math]::Abs($menu.Current.BoundingRectangle.X - $menuX) -gt 2) { throw 'Hamburger moved with tab scrolling.' }
    $report.Checks += 'Tabs remained 62 DIP; native wheel exposed Terminal; hamburger stayed pinned.'
    SaveScreenshot $win '02-narrow-scrolled'
    CloseFixture
    $win = OpenFixture 'Restart'
    [void](Resize $win 500)
    [void](Until { (CurrentOrder $win) -eq $expected } 'Reordered tabs were not restored after launching a new app process.')
    $report.Checks += 'SQLite contained the committed order and a new app process rendered it.'
    $report.Passed = $true
} catch {
    $report.Error = $_.ToString()
    throw
} finally {
    CloseFixture
    $report | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath (Join-Path $ArtifactDirectory 'sidebar-acceptance.json') -Encoding utf8
    [void][SidebarAcceptanceInput]::SetThreadDpiAwarenessContext($previousDpiContext)
}
