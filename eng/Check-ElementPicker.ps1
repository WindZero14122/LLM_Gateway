[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$AppExecutable,
    [string]$WinAppExecutable,
    [Parameter(Mandatory)][string]$ArtifactDirectory,
    [Parameter(Mandatory)][ValidatePattern('^[0-9a-fA-F]{40}$')][string]$Revision
)

$ErrorActionPreference = 'Stop'
if ($env:GITHUB_ACTIONS -ne 'true' -or $env:RUNNER_ENVIRONMENT -ne 'github-hosted' -or -not $env:RUNNER_TEMP -or -not $IsWindows) {
    throw 'Real input and clipboard checks are allowed only on a disposable GitHub-hosted Windows runner.'
}
$appFile = Get-Item -LiteralPath $AppExecutable
if ($appFile.PSIsContainer -or $appFile.Name -ne 'LLMGateway.exe') { throw 'Give the isolated candidate LLMGateway.exe.' }
$artifactPath = [IO.Path]::GetFullPath($ArtifactDirectory)
[IO.Directory]::CreateDirectory($artifactPath) | Out-Null
$runnerTemp = (Resolve-Path -LiteralPath $env:RUNNER_TEMP).Path
$data = Join-Path $runnerTemp ('llmgateway-native-picker-' + [Guid]::NewGuid().ToString('N'))
[IO.Directory]::CreateDirectory($data) | Out-Null
$checks = [Collections.Generic.List[string]]::new()
$report = [ordered]@{ revision = $Revision; passed = $false; checks = $checks; error = $null; hit = $null; dpi = $null }
$reportPath = Join-Path $artifactPath 'native-element-picker.json'
$process = $null

try {
    if ($WinAppExecutable) {
        if (-not (Test-Path -LiteralPath $WinAppExecutable -PathType Leaf)) { throw 'The supplied WinApp executable was not found.' }
    }
    Add-Type -AssemblyName UIAutomationClient,UIAutomationTypes
    Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
public static class GatewayNativePickerInput {
    [StructLayout(LayoutKind.Sequential)] public struct Point { public int X; public int Y; public Point(int x,int y) { X=x;Y=y; } }
    [StructLayout(LayoutKind.Sequential)] struct Mouse { public int X,Y; public uint Data,Flags,Time; public UIntPtr Extra; }
    [StructLayout(LayoutKind.Sequential)] struct Key { public ushort Code,Scan; public uint Flags,Time; public UIntPtr Extra; }
    [StructLayout(LayoutKind.Explicit)] struct InputData {
        [FieldOffset(0)] public Mouse Mouse;
        [FieldOffset(0)] public Key Key;
    }
    [StructLayout(LayoutKind.Sequential)] struct Input { public uint Kind; public InputData Data; }
    [DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr window);
    [DllImport("user32.dll")] public static extern bool SetCursorPos(int x,int y);
    [DllImport("user32.dll")] public static extern IntPtr WindowFromPoint(Point point);
    [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint processId);
    [DllImport("user32.dll")] public static extern uint GetDpiForWindow(IntPtr hwnd);
    [DllImport("user32.dll")] public static extern bool ClientToScreen(IntPtr hwnd, ref Point point);
    [DllImport("user32.dll",SetLastError=true)] static extern uint SendInput(uint n,Input[] inputs,int size);
    static Input K(ushort code,bool up) => new Input { Kind=1, Data=new InputData { Key=new Key { Code=code, Flags=up?2u:0u } } };
    static Input M(uint flags) => new Input { Kind=0, Data=new InputData { Mouse=new Mouse { Flags=flags } } };
    static void Send(params Input[] inputs) {
        if (SendInput((uint)inputs.Length,inputs,Marshal.SizeOf<Input>())!=inputs.Length)
            throw new InvalidOperationException("SendInput did not deliver all events on the Windows runner. Win32 error: "+Marshal.GetLastWin32Error());
    }
    public static uint Owner(IntPtr hwnd) { GetWindowThreadProcessId(hwnd,out uint owner); return owner; }
    public static Point ClientOrigin(IntPtr hwnd) {
        var p = new Point(0,0); if(!ClientToScreen(hwnd,ref p)) throw new InvalidOperationException("ClientToScreen failed."); return p;
    }
    public static void Chord(ushort key) => Send(K(0x11,false),K(0x10,false),K(key,false),K(key,true),K(0x10,true),K(0x11,true));
    public static void Escape() => Send(K(0x1B,false),K(0x1B,true));
    public static void Click() => Send(M(0x0002),M(0x0004));
}
'@

    function Wait-Value([scriptblock]$Probe, [string]$Name, [int]$Seconds = 15) {
        $deadline = [DateTime]::UtcNow.AddSeconds($Seconds)
        do {
            $process.Refresh()
            if ($process.HasExited) { throw "Candidate app exited while waiting for $Name (exit $($process.ExitCode))." }
            try { $value = & $Probe } catch [System.Windows.Automation.ElementNotAvailableException] { $value = $null }
            if ($value) { return $value }
            Start-Sleep -Milliseconds 125
        } until ([DateTime]::UtcNow -gt $deadline)
        throw "Timed out waiting for $Name."
    }

    function Find-Control($Root, [string]$Id) {
        $c = [System.Windows.Automation.PropertyCondition]::new([System.Windows.Automation.AutomationElement]::AutomationIdProperty,$Id)
        $Root.FindFirst([System.Windows.Automation.TreeScope]::Descendants,$c)
    }

    function Find-WindowWithControl([string]$Id) {
        $pidCondition = [System.Windows.Automation.PropertyCondition]::new([System.Windows.Automation.AutomationElement]::ProcessIdProperty,$process.Id)
        foreach ($item in [System.Windows.Automation.AutomationElement]::RootElement.FindAll([System.Windows.Automation.TreeScope]::Children,$pidCondition)) {
            if ($item.Current.NativeWindowHandle -and -not $item.Current.IsOffscreen -and (Find-Control $item $Id)) { return $item }
        }
    }

    function Assert-Foreground([IntPtr]$Hwnd) {
        if ([GatewayNativePickerInput]::GetForegroundWindow() -ne $Hwnd -or [GatewayNativePickerInput]::Owner($Hwnd) -ne $process.Id) {
            throw 'Refusing to inject input: the isolated candidate is not the verified foreground window.'
        }
    }

    function Focus-Window([IntPtr]$Hwnd) {
        if ([GatewayNativePickerInput]::Owner($Hwnd) -ne $process.Id) { throw 'Automation window is not owned by the candidate process.' }
        [void][GatewayNativePickerInput]::SetForegroundWindow($Hwnd)
        [void](Wait-Value { [GatewayNativePickerInput]::GetForegroundWindow() -eq $Hwnd } 'candidate foreground window' 5)
    }

    function Click-Real($Control, [IntPtr]$Hwnd) {
        Assert-Foreground $Hwnd
        $r = $Control.Current.BoundingRectangle
        if ($r.IsEmpty -or $Control.Current.IsOffscreen -or $r.Width -le 0 -or $r.Height -le 0) { throw 'Target control is not visibly clickable.' }
        $x = [int]($r.X + $r.Width / 2)
        $y = [int]($r.Y + $r.Height / 2)
        $point = [GatewayNativePickerInput+Point]::new($x,$y)
        if ([GatewayNativePickerInput]::Owner([GatewayNativePickerInput]::WindowFromPoint($point)) -ne $process.Id) {
            throw 'Refusing to inject mouse input over a different process.'
        }
        if (-not [GatewayNativePickerInput]::SetCursorPos($x,$y)) { throw 'SetCursorPos failed on the candidate runner.' }
        Start-Sleep -Milliseconds 120
        Assert-Foreground $Hwnd
        if ([GatewayNativePickerInput]::Owner([GatewayNativePickerInput]::WindowFromPoint($point)) -ne $process.Id) {
            throw 'Refusing mouse input after the Windows target changed.'
        }
        [GatewayNativePickerInput]::Click()
    }

    function Is-On($Control) {
        $toggle = $Control.GetCurrentPattern([System.Windows.Automation.TogglePattern]::Pattern)
        $toggle.Current.ToggleState -eq [System.Windows.Automation.ToggleState]::On
    }

    function Read-Text { Get-Clipboard -Raw -ErrorAction Stop }
    function Assert-Clipboard([string]$Expected, [string]$Context) {
        if ((Read-Text) -cne $Expected) { throw "Clipboard changed unexpectedly during $Context." }
    }

    $psi = [Diagnostics.ProcessStartInfo]::new($appFile.FullName)
    $psi.WorkingDirectory = $appFile.DirectoryName
    $psi.UseShellExecute = $false
    $psi.Environment['LLMGATEWAY_DATA_DIRECTORY'] = $data
    $process = [Diagnostics.Process]::Start($psi)
    if (-not $process) { throw 'Could not start the candidate executable.' }
    $main = Wait-Value { Find-WindowWithControl 'OpenExternalSidebarButton' } 'main window with sidebar launcher' 60
    $mainHandle = [IntPtr]$main.Current.NativeWindowHandle
    [void](Wait-Value { Test-Path -LiteralPath (Join-Path $data 'gateway.db') -PathType Leaf } 'candidate database inside isolated runner fixture' 20)
    Focus-Window $mainHandle
    Click-Real (Find-Control $main 'OpenExternalSidebarButton') $mainHandle
    $sidebar = Wait-Value { Find-WindowWithControl 'SidebarFilesTabButton' } 'external sidebar window' 25
    $sidebarHandle = [IntPtr]$sidebar.Current.NativeWindowHandle
    if ($sidebarHandle -eq $mainHandle) { throw 'Expected a separate native sidebar window.' }
    Focus-Window $sidebarHandle
    $fileTab = Find-Control $sidebar 'SidebarFilesTabButton'
    $inspirationTab = Find-Control $sidebar 'SidebarInspirationTabButton'
    if (-not $fileTab -or -not $inspirationTab) { throw 'Required native sidebar toggle controls are missing.' }

    $sentinel = 'native-picker-readback-' + [Guid]::NewGuid().ToString('N')
    Set-Clipboard -Value $sentinel -ErrorAction Stop
    Assert-Clipboard $sentinel 'fixture seed'

    Click-Real $inspirationTab $sidebarHandle
    [void](Wait-Value { Is-On $inspirationTab } 'selected Inspiration tab')
    Assert-Foreground $sidebarHandle
    [GatewayNativePickerInput]::Chord(0x4D)
    Start-Sleep -Milliseconds 300
    Click-Real $fileTab $sidebarHandle
    [void](Wait-Value { Is-On $fileTab } 'ordinary navigation after retired Ctrl+Shift+M')
    Assert-Clipboard $sentinel 'old shortcut and click'
    $checks.Add('Old Ctrl+Shift+M does not arm picker; click actually navigates.')

    Click-Real $inspirationTab $sidebarHandle
    [void](Wait-Value { Is-On $inspirationTab } 'Inspiration before Escape')
    Assert-Foreground $sidebarHandle
    [GatewayNativePickerInput]::Chord(0x5A)
    Start-Sleep -Milliseconds 250
    Assert-Foreground $sidebarHandle
    [GatewayNativePickerInput]::Escape()
    Start-Sleep -Milliseconds 250
    Click-Real $fileTab $sidebarHandle
    [void](Wait-Value { Is-On $fileTab } 'ordinary navigation after Escape')
    Assert-Clipboard $sentinel 'Escape cancellation'
    $checks.Add('Escape leaves clipboard untouched and restores regular navigation.')

    Click-Real $inspirationTab $sidebarHandle
    [void](Wait-Value { Is-On $inspirationTab } 'Inspiration before pickup')
    $before = $fileTab.Current.BoundingRectangle
    $dpi = [GatewayNativePickerInput]::GetDpiForWindow($sidebarHandle)
    if ($dpi -lt 96) { throw "GetDpiForWindow failed or returned an unexpected DPI: $dpi." }
    $origin = [GatewayNativePickerInput]::ClientOrigin($sidebarHandle)
    $report.dpi = $dpi
    Assert-Foreground $sidebarHandle
    [GatewayNativePickerInput]::Chord(0x5A)
    Start-Sleep -Milliseconds 350
    Assert-Clipboard $sentinel 'single launch shortcut'
    Click-Real $fileTab $sidebarHandle
    $copied = Wait-Value {
        $value = Read-Text
        if ($value -and $value -cne $sentinel) { $value }
    } 'real clipboard coordinates after one Ctrl+Shift+Z then one click' 8
    $hit = $copied | ConvertFrom-Json -ErrorAction Stop
    if ($hit.app -cne 'LLM Gateway' -or $hit.elementType -cne 'ToggleButton') {
        throw "Wrong picker JSON app/type. App=$($hit.app); Type=$($hit.elementType)."
    }
    if (-not (Is-On $inspirationTab) -or (Is-On $fileTab)) { throw 'Element marking click activated the Files tab underneath.' }
    $scale = $dpi / 96.0
    if ([Math]::Abs([double]$hit.scale - $scale) -gt 0.01) { throw "Reported DIP scale does not match native window DPI." }
    $d = $hit.windowDip
    $p = $hit.screenPx
    $tolerance = 3.0
    foreach ($bounds in @(
        @{ Actual=$p.left; Expected=$before.Left; Label='screen left' },
        @{ Actual=$p.top; Expected=$before.Top; Label='screen top' },
        @{ Actual=$p.right; Expected=$before.Right; Label='screen right' },
        @{ Actual=$p.bottom; Expected=$before.Bottom; Label='screen bottom' },
        @{ Actual=$d.width; Expected=62; Label='DIP width' },
        @{ Actual=$d.height; Expected=32; Label='DIP height' },
        @{ Actual=$p.left; Expected=$origin.X + $d.x*$scale; Label='DIP x projected into screen' },
        @{ Actual=$p.top; Expected=$origin.Y + $d.y*$scale; Label='DIP y projected into screen' }
    )) {
        if ($null -eq $bounds.Actual -or [Math]::Abs([double]$bounds.Actual - [double]$bounds.Expected) -gt $tolerance) {
            throw "$($bounds.Label) disagrees: clipboard=$($bounds.Actual); expected=$($bounds.Expected); tolerance=$tolerance."
        }
    }
    $report.hit = $hit
    $checks.Add('Physical Ctrl+Shift+Z then one physical click copies the Files tab exact coordinates without activating it.')
    Click-Real $fileTab $sidebarHandle
    [void](Wait-Value { Is-On $fileTab } 'ordinary click after marker closes')
    Assert-Clipboard $copied 'ordinary click after picker exit'
    $checks.Add('Picker exits after copy; next ordinary click navigates.')
    $report.passed = $true
    Write-Host "Native element picker passed $($checks.Count) checks at $dpi DPI for $Revision."
}
catch {
    $report.error = $_.Exception.Message
    throw
}
finally {
    if ($process) {
        try {
            $process.Refresh()
            if (-not $process.HasExited) {
                $null = $process.CloseMainWindow()
                if (-not $process.WaitForExit(4000)) { $process.Kill(); $process.WaitForExit() }
            }
        } catch {
            Write-Warning ('Could not close the isolated picker fixture: ' + $_.Exception.Message)
        }
        $process.Dispose()
    }
    $report | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath $reportPath -Encoding utf8
}