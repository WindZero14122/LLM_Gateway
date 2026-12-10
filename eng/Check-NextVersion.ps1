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

function Ready($root,[string]$id,[switch]$ByName) {
    Until {
        $element = Find $root $id -ByName:$ByName
        if ($element -and $element.Current.IsEnabled -and -not $element.Current.IsOffscreen) { $element }
    } "Missing usable control: $id"
}
function InvokeControl($control) {
    $control.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
}
function SetValue($control, [string]$value) {
    $control.GetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern).SetValue($value)
}
function PickTab($window,[string]$name) {
    Click $window (Tab $window $name)
    [void](Until { (CurrentSelection $window) -eq $name } "Tab $name not active.")
}

function NamedPart($root,[string]$part,$type) {
    $condition = [System.Windows.Automation.PropertyCondition]::new(
        [System.Windows.Automation.AutomationElement]::ControlTypeProperty, $type)
    foreach ($c in $root.FindAll([System.Windows.Automation.TreeScope]::Descendants, $condition)) {
        if (-not $c.Current.IsOffscreen -and $c.Current.Name.Contains($part)) { return $c }
    }
}
function FixtureFile($root, [string]$label) {
    $item = NamedPart $root ($label + '，') ([System.Windows.Automation.ControlType]::ListItem)
    if ($item) { return $item }
    $text = Find $root $label -ByName
    if ($text -and -not $text.Current.IsOffscreen) { return $text }
}
function SendFixtureKeys($root,$control,[string]$keys) {
    AssertForeground $root
    $control.SetFocus()
    $focused = [System.Windows.Automation.AutomationElement]::FocusedElement
    if ($focused.Current.ProcessId -ne $proc.Id -or
        [SidebarAcceptanceInput]::GetForegroundWindow() -ne [IntPtr]$root.Current.NativeWindowHandle) {
        throw 'Unexpected keyboard focus; no input sent.'
    }
    [Windows.Forms.SendKeys]::SendWait($keys)
}
function ReadTerminal($control) {
    $pattern = $null
    if ($control.TryGetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern,[ref]$pattern)) {
        $value = $pattern.Current.Value
    } else { $value = '' }
    if ($control.TryGetCurrentPattern([System.Windows.Automation.TextPattern]::Pattern,[ref]$pattern)) {
        return $value + "`n" + $pattern.DocumentRange.GetText(-1)
    }
    return $value
}
Add-Type -AssemblyName System.Windows.Forms
$web = $null
function StartWebFixture {
    $root = Join-Path $fixture 'web'
    [void][IO.Directory]::CreateDirectory($root)
    $portFile = Join-Path $root 'port'
    @'
import http.server
from pathlib import Path
class Fixture(http.server.BaseHTTPRequestHandler):
    def do_GET(self):
        if self.path == "/health":
            self.send_response(204)
            self.end_headers()
            return
        if self.path == "/page-ready":
            Path("loaded").write_text("yes")
            self.send_response(204)
            self.end_headers()
            return
        page = b"""<!doctype html><meta charset="utf-8"><title>Native view fixture</title>
        <body style="margin:0;background:#ddefff"><button style="margin:1px"
        onclick="this.textContent='Viewport click passed';fetch('/clicked',{method:'POST'})">Viewport click target</button>
        <p>Local visual fixture. No external requests.</p>
        <script>window.addEventListener('load',()=>fetch('/page-ready'));</script></body>"""
        self.send_response(200)
        self.send_header("Content-Type","text/html; charset=utf-8")
        self.send_header("Content-Length",len(page))
        self.end_headers()
        self.wfile.write(page)
    def do_POST(self):
        if self.path != "/clicked":
            self.send_error(404)
            return
        Path("clicked").write_text("yes")
        self.send_response(204)
        self.end_headers()
server = http.server.ThreadingHTTPServer(("127.0.0.1",0),Fixture)
Path("port").write_text(str(server.server_port))
server.serve_forever()
'@ | Set-Content -LiteralPath (Join-Path $root 'fixture.py') -Encoding utf8
    $script:web = Start-Process -FilePath (Get-Command python).Source -ArgumentList 'fixture.py' -WorkingDirectory $root -WindowStyle Hidden -PassThru
    $port = Until { if (Test-Path -LiteralPath $portFile) { (Get-Content -LiteralPath $portFile -Raw).Trim() } } 'Local browser fixture did not start.'
    $uri = "http://127.0.0.1:$port/"
    $script:webFixtureRoot = $root
    [void](Invoke-WebRequest -Uri ($uri + 'health') -TimeoutSec 5)
    return $uri
}

try {
    $win = OpenFixture 'Next version'
    $dpi = Resize $win 490
    $main = WindowWith 'NavItemProjectMemory'
    if (-not $main) { throw 'Projects navigation missing.' }
    Click $main (Ready $main 'NavItemProjectMemory')
    $new = Ready $main 'MemoryCreateProjectButton'
    foreach ($name in @('fixture-a','fixture-b')) {
        $path = Join-Path $fixture $name
        [void][IO.Directory]::CreateDirectory($path)
        [IO.File]::WriteAllText((Join-Path $path "$name.txt"), "fixture")
    }
    InvokeControl $new
    SetValue (Ready $main 'NewProjectNameInput') 'Native UI fixture'
    foreach ($name in @('fixture-a','fixture-b')) {
        SetValue (Ready $main 'NewProjectPathInput') (Join-Path $fixture $name)
        InvokeControl (Ready $main 'ProjectAddFolderButton')
    }
    $primary = "将 $(Join-Path $fixture 'fixture-b') 设为主目录"
    InvokeControl (Ready $main $primary -ByName)
    AssertForeground $main
    SaveScreenshot $main '01-project-create-with-two-folders'
    InvokeControl (Ready $main '创建' -ByName)
    [void](Ready $main 'ProjectEditButton')
    InvokeControl (Ready $main 'ProjectEditButton')
    $edit = Ready $main 'NewProjectNameInput'
    SetValue $edit 'Native UI fixture renamed'
    AssertForeground $main
    SaveScreenshot $main '02-project-edit'
    InvokeControl (Ready $main '保存' -ByName)
    [void](Until { -not (Find $main 'NewProjectNameInput') } 'Edit dialog did not close.')
    $report.Checks += 'Opened real project navigation, created two bound folders, chose a primary and renamed the project.'
    AssertForeground $win

    $browserFailure = $null
    try {
        PickTab $win 'Browser'
        # The browser's top hit target begins immediately below the fixed tab strip.
        $tabRect = (Tab $win 'Browser').Current.BoundingRectangle
        $winRect = $win.Current.BoundingRectangle
        $x = [int]($winRect.X + ($winRect.Width * 0.48))
        $y = [int]($tabRect.Bottom + (10*$dpi/96))
        if ([SidebarAcceptanceInput]::TopWindowAt($x,$y) -ne [IntPtr]$win.Current.NativeWindowHandle) {
            throw 'Wrong browser hit target; no input sent.'
        }
        [void][SidebarAcceptanceInput]::SetCursorPos($x,$y)
        $address = Ready $win 'SidebarBrowserAddressBox'
        $back = Ready $win 'SidebarBrowserTabsButton'
        if ($address.Current.BoundingRectangle.Top -lt $back.Current.BoundingRectangle.Bottom - 2) {
            throw 'Address is not below first-row browser controls.'
        }
        PointAt $win $address
        Start-Sleep -Milliseconds 450
        [void](Ready $win 'SidebarBrowserAddressBox')
        SaveScreenshot $win '03-browser-two-rows'
        $report.Checks += 'Checked native hover activation, movement to the toolbar and second-row address geometry.'

        $localPage = StartWebFixture
        $textType = [System.Windows.Automation.ControlType]::Edit
        $condition = [System.Windows.Automation.PropertyCondition]::new([System.Windows.Automation.AutomationElement]::ControlTypeProperty, $textType)
        $editor = $address.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $condition)
        if (-not $editor) { $editor = $address }
        SetValue $editor $localPage
        SendFixtureKeys $win $editor '{ENTER}'
        [void](Until { Test-Path -LiteralPath (Join-Path $webFixtureRoot 'loaded') } 'WebView did not render the local fixture.')
        $hostPane = Ready $win 'SidebarBrowserHost'
        # Move into the webpage first so no old pointer-over-toolbar state is carried through navigation.
        AssertForeground $win
        PointAt $win $hostPane
        Start-Sleep -Milliseconds 1100
        [void](Until {
            $bar = Find $win 'SidebarBrowserAddressBox'
            -not $bar -or $bar.Current.IsOffscreen
        } 'Browser toolbar did not collapse after pointer left.')
        AssertForeground $win
        # Coordinates relative to the actual WinUI web host, not the tab strip.
        $view = $hostPane.Current.BoundingRectangle
        $cx = [int]($view.Left + (80*$dpi/96))
        $cy = [int]($view.Top + (10*$dpi/96))
        $handle = [IntPtr]$win.Current.NativeWindowHandle
        if ([SidebarAcceptanceInput]::GetForegroundWindow() -ne $handle -or
            [SidebarAcceptanceInput]::TopWindowAt($cx,$cy) -ne $handle) { throw 'Web fixture is not the pointer target.' }
        $report.ClickGeometry = "Web host $view ; click $cx,$cy / DPI $dpi"
        if (-not [SidebarAcceptanceInput]::SetCursorPos($cx,$cy)) { throw 'Cannot position pointer over web fixture.' }
        Start-Sleep -Milliseconds 300
        $top = Find $win 'SidebarBrowserAddressBox'
        if ($top -and -not $top.Current.IsOffscreen) { throw 'Pointer over the visible top of the webpage unexpectedly reopened the toolbar.' }
        Mouse 2
        Start-Sleep -Milliseconds 65
        Mouse 4
        [void](Until { Test-Path -LiteralPath (Join-Path $webFixtureRoot 'clicked') } 'The real click did not reach the top-of-page fixture button.')
        SaveScreenshot $win '06-browser-rendered-page'
        $report.Checks += 'Navigated actual WebView2 to a local fixture and used a clickable control at the top of the page.'
    } catch {
        $browserFailure = $_
        $report.BrowserFailure = [string]$_
        try { SaveScreenshot $win 'failure-browser-state' } catch { Write-Warning "Browser screenshot unavailable: $_" }
        try { SendFixtureKeys $win (Tab $win 'Browser') '{ESC}' } catch { Write-Warning "Could not dismiss browser popup: $_" }
    }


    PickTab $win 'Inspiration'
    $menu = Ready $win '打开项目菜单' -ByName
    # Use the keyboard-accessible invoke path without also firing header hover.
    PointAt $win (Tab $win 'Inspiration')
    Start-Sleep -Milliseconds 800
    InvokeControl $menu
    [void](Ready $win '未绑定事项' -ByName)
    SaveScreenshot $win '07-project-menu-open'
    $project = Until {
        $p = NamedPart $win 'Native UI fixture renamed' ([System.Windows.Automation.ControlType]::Button)
        if ($p) { return $p }
        $label = Find $win 'Native UI fixture renamed' -ByName
        if ($label -and -not $label.Current.IsOffscreen) {
            $walker = [System.Windows.Automation.TreeWalker]::RawViewWalker
            $node = $label
            for ($i=0; $node -and $i -lt 10; $i++) {
                if ($node.Current.ControlType -eq [System.Windows.Automation.ControlType]::Button) { return $node }
                $node = $walker.GetParent($node)
            }
        }
    } 'Renamed project missing from the open sidebar selector.'
    InvokeControl $project
    PickTab $win 'Files'
    $combo = Ready $win 'SidebarFilesRootCombo'
    [void](Until { FixtureFile $win 'fixture-b.txt' } 'Primary root content did not load.')
    $combo.GetCurrentPattern([System.Windows.Automation.ExpandCollapsePattern]::Pattern).Expand()
    $optionPattern = Until {
        $automationRoot = [System.Windows.Automation.AutomationElement]::RootElement
        $scope = [System.Windows.Automation.TreeScope]::Children
        $processProperty = [System.Windows.Automation.AutomationElement]::ProcessIdProperty
        $filter = [System.Windows.Automation.PropertyCondition]::new($processProperty, $proc.Id)
        foreach ($root in $automationRoot.FindAll($scope, $filter)) {
            foreach ($type in @([System.Windows.Automation.ControlType]::ListItem, [System.Windows.Automation.ControlType]::DataItem)) {
                if (-not $type) { continue }
                $option = NamedPart $root 'fixture-a' $type
                $pattern = $null
                if ($option -and $option.TryGetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern, [ref]$pattern)) { return $pattern }
            }
        }
    } 'Secondary root option not visible.'
    $optionPattern.Select()
    [void](Until { FixtureFile $win 'fixture-a.txt' } 'Secondary root content did not load.')
    if (FixtureFile $win 'fixture-b.txt') { throw 'Previous root files remained in the new root.' }
    SaveScreenshot $win '05-sidebar-secondary-root'
    $report.Checks += 'Selected renamed project in the open sidebar, then switched from primary to secondary and confirmed file listing changed.'
    PickTab $win 'Terminal'

    $terminal = Ready $win 'SidebarTerminalOutputBox'
    [void](Until { (ReadTerminal $terminal).Contains("$(Join-Path $fixture 'fixture-b')>") } 'Lazy terminal did not start in the primary folder.')
    SendFixtureKeys $win $terminal 'Write-Output 123456789{ENTER}'
    [void](Until {
        $value = ReadTerminal $terminal
        if ($value.Length -lt 3000) { $report.FixtureTerminalTranscript = $value }
        @($value -split '[\r\n\u2028\u2029]+' | Where-Object { $_.Trim() -eq '123456789' }).Count -ge 1
    } 'Terminal command produced no standalone output.')
    $report.Checks += 'Verified terminal launched in the primary folder, not the chosen Files root, and the shell executed a real harmless command.'

    $null = Resize $win 352
    SaveScreenshot $win '04-terminal-narrow'
    $report.Checks += 'Checked that real Terminal opens with output visible at 352 DIP.'
    AssertForeground $main
    InvokeControl (Ready $main 'ProjectArchiveButton')
    InvokeControl (Ready $main '归档项目' -ByName)
    [void](Until { -not (Find $main 'ProjectArchiveButton') -or (Find $main 'ProjectArchiveButton').Current.IsOffscreen } 'Archived project still selected.')
    foreach ($name in @('fixture-a','fixture-b')) {
        if (-not (Test-Path -LiteralPath (Join-Path $fixture "$name/$name.txt") -PathType Leaf)) {
            throw 'Archiving changed an actual fixture folder.'
        }
    }
    $report.Checks += 'Archived through the real dialog; both disk folders and sentinel files remain.'
    if ($browserFailure) { throw $browserFailure }
    $report.Passed = $true
} catch {
    $failure = $_
    if ($win) {
        try {
            SaveScreenshot $win 'failure-sidebar-state'
            $report.VisibleSidebarControls = @(
                foreach ($node in $win.FindAll([System.Windows.Automation.TreeScope]::Descendants,
                    [System.Windows.Automation.Condition]::TrueCondition)) {
                    if (-not $node.Current.IsOffscreen -and $node.Current.Name) {
                        "$($node.Current.ControlType.ProgrammaticName) $($node.Current.AutomationId) $($node.Current.Name)"
                    }
                }
            ) | Select-Object -First 100
        } catch { Write-Warning "Sidebar diagnostic unavailable: $_" }
    }
    throw $failure
} finally {
    $report | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath (Join-Path $ArtifactDirectory 'next-version-native.json') -Encoding utf8
    CloseFixture
    if ($web -and -not $web.HasExited) { Stop-Process -InputObject $web -Force }
    [void][SidebarAcceptanceInput]::SetThreadDpiAwarenessContext($previousDpiContext)
}