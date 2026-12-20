# Call from the exclusive GitHub-hosted Windows Smoke-PublishedApp lane after
# the second launch has started with its generated smoke profile. Never dot-source
# this script on the user's interactive desktop. The caller must set CHILD-ONLY
# WEBVIEW2_USER_DATA_FOLDER under SmokeRoot and WEBVIEW2_ADDITIONAL_BROWSER_ARGUMENTS
# to use no proxy and reduce background traffic. Chromium's DNS rules are NOT
# hard egress isolation: use a disposable runner, no credentials, and fixture pages
# with only fixed loopback URLs. The caller retains process/profile ownership.

function Get-BrowserToolbarUncoveredPoint {
    param([Parameter(Mandatory)]$ContentBounds, [Parameter(Mandatory)]$ToolbarBounds,
          [Parameter(Mandatory)]$TriggerBounds, $PreviousPoint)
    if ($ContentBounds.IsEmpty -or $ToolbarBounds.IsEmpty -or $TriggerBounds.IsEmpty -or
        $ContentBounds.Width -lt 48 -or $ContentBounds.Height -lt 48 -or
        $ToolbarBounds.Width -lt 2 -or $ToolbarBounds.Height -lt 2 -or
        $TriggerBounds.Width -lt 2 -or $TriggerBounds.Height -lt 2) {
        throw 'No measured live toolbar, trigger, and WebView geometry for a safe mouse-only leave.'
    }
    $toolbar = $ToolbarBounds
    $trigger = $TriggerBounds
    $toolbar.Inflate(16, 16)
    $trigger.Inflate(16, 16)
    foreach ($fy in @(0.75, 0.60, 0.87, 0.45, 0.30)) {
        foreach ($fx in @(0.50, 0.26, 0.74)) {
            $x = [int]($ContentBounds.Left + $ContentBounds.Width * $fx)
            $y = [int]($ContentBounds.Top + $ContentBounds.Height * $fy)
            if (-not $ContentBounds.Contains($x, $y) -or $toolbar.Contains($x, $y) -or $trigger.Contains($x, $y)) { continue }
            if ($PreviousPoint -and ([math]::Abs($PreviousPoint.X - $x) + [math]::Abs($PreviousPoint.Y - $y)) -lt 28) { continue }
            return @{ X = $x; Y = $y }
        }
    }
    throw 'No uncovered WebView point outside the measured live toolbar and trigger.'
}
function Initialize-BrowserToolbarFixtureTypes {
    if (-not ('BrowserToolbarSmokeInput' -as [type])) {
        Add-Type -TypeDefinition @'
using System;
using System.Collections.Concurrent;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Tasks;

public static class BrowserToolbarSmokeInput
{
    [StructLayout(LayoutKind.Sequential)] private struct Point { public int X, Y; }
    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern IntPtr WindowFromPoint(Point point);
    [DllImport("user32.dll")] private static extern IntPtr GetAncestor(IntPtr hwnd, uint flags);
    [DllImport("user32.dll")] private static extern IntPtr GetWindow(IntPtr hwnd, uint command);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint pid);
    [DllImport("user32.dll")] private static extern IntPtr SetThreadDpiAwarenessContext(IntPtr context);
    [DllImport("user32.dll")] private static extern bool SetCursorPos(int x, int y);
    [DllImport("user32.dll")] private static extern bool GetCursorPos(out Point point);
    [DllImport("user32.dll")] private static extern void mouse_event(uint flags, uint dx, uint dy, uint data, UIntPtr extra);
    [DllImport("user32.dll")] private static extern void keybd_event(byte key, byte scan, uint flags, UIntPtr extra);

    private static bool Owned(IntPtr hwnd, uint pid) =>
        hwnd != IntPtr.Zero && GetWindowThreadProcessId(hwnd, out uint actual) != 0 && actual == pid;

    public static bool Activate(IntPtr pane, uint pid) => Owned(pane, pid) &&
        (GetForegroundWindow() == pane || (SetForegroundWindow(pane) && GetForegroundWindow() == pane));

    public static bool Pointer(IntPtr pane, uint pid, int x, int y, bool click, bool content)
    {
        IntPtr previous = SetThreadDpiAwarenessContext(new IntPtr(-4));
        if (previous == IntPtr.Zero) return false;
        try
        {
            IntPtr foreground = GetForegroundWindow();
            if (foreground != pane || !Owned(foreground, pid)) return false;
            var point = new Point { X = x, Y = y };
            IntPtr hit = WindowFromPoint(point);
            if (content)
            {
                // A child WebView HWND can have a different PID. No clicks or
                // keystrokes are sent through this cross-process move-only path.
                if (click || hit == IntPtr.Zero || GetAncestor(hit, 2) != pane) return false;
            }
            else if (!Owned(hit, pid)) return false;
            if (!SetCursorPos(x, y) || GetForegroundWindow() != foreground || WindowFromPoint(point) != hit)
                return false;
            if (click)
            {
                mouse_event(0x0002, 0, 0, 0, UIntPtr.Zero);
                mouse_event(0x0004, 0, 0, 0, UIntPtr.Zero);
            }
            return true;
        }
        finally { SetThreadDpiAwarenessContext(previous); }
    }

    public static bool ReadCursorForDiagnostics(IntPtr pane, uint pid, out int x, out int y)
    {
        x = 0;
        y = 0;
        if (!Owned(pane, pid) || !GetCursorPos(out Point point)) return false;
        x = point.X;
        y = point.Y;
        return true;
    }

    public static string ForegroundRelation(IntPtr pane, uint pid) =>
        ClassifyForeground(pane, pid, GetForegroundWindow());

    private static string ClassifyForeground(IntPtr pane, uint pid, IntPtr foreground)
    {
        if (!Owned(pane, pid) || foreground == IntPtr.Zero ||
            GetWindowThreadProcessId(foreground, out uint foregroundPid) == 0) return "missing";
        if (foreground == pane) return "same-handle";
        if (foregroundPid != pid) return "other";
        var current = foreground;
        for (int depth = 0; depth < 8; depth++)
        {
            IntPtr owner = GetWindow(current, 4); // GW_OWNER, not arbitrary parent or same PID.
            if (owner == current || !Owned(owner, pid)) break;
            if (owner == pane) return "same-process-proven-owner";
            current = owner;
        }
        return "unrelated-same-process";
    }

    public static bool Key(IntPtr pane, uint pid, byte key, bool control, out string refusalRelation)
    {
        IntPtr foreground = GetForegroundWindow();
        if (foreground != pane || !Owned(pane, pid))
        {
            // Classify the exact HWND observed by the unchanged guard, not a
            // fresh foreground sample that may have changed by the time we log.
            refusalRelation = ClassifyForeground(pane, pid, foreground);
            return false;
        }
        refusalRelation = null;
        if (control) keybd_event(0x11, 0, 0, UIntPtr.Zero);
        keybd_event(key, 0, 0, UIntPtr.Zero);
        keybd_event(key, 0, 2, UIntPtr.Zero);
        if (control) keybd_event(0x11, 0, 2, UIntPtr.Zero);
        return true;
    }
}

public sealed class BrowserToolbarSmokeSite : IDisposable
{
    private readonly TcpListener listener = new TcpListener(IPAddress.Loopback, 0);
    private readonly Task acceptLoop;
    private readonly ConcurrentDictionary<string, int> seen = new ConcurrentDictionary<string, int>();
    public int Port { get; }

    public BrowserToolbarSmokeSite()
    {
        listener.Start();
        Port = ((IPEndPoint)listener.LocalEndpoint).Port;
        acceptLoop = Task.Run(AcceptLoop);
    }

    public int Seen(string page) => seen.TryGetValue(page, out int count) ? count : 0;

    private async Task AcceptLoop()
    {
        while (true)
        {
            TcpClient client;
            try { client = await listener.AcceptTcpClientAsync(); }
            catch (SocketException) { return; }
            catch (ObjectDisposedException) { return; }
            catch (InvalidOperationException) { return; } // stopped between accepts
            _ = Task.Run(() => Reply(client));
        }
    }

    private void Reply(TcpClient client)
    {
        using (client)
        try
        {
            client.ReceiveTimeout = 2500;
            client.SendTimeout = 2500;
            NetworkStream stream = client.GetStream();
            var request = new StringBuilder();
            while (request.Length < 16384)
            {
                int next = stream.ReadByte();
                if (next < 0) return;
                request.Append((char)next);
                int n = request.Length;
                if (n >= 4 && request[n - 4] == '\r' && request[n - 3] == '\n' &&
                    request[n - 2] == '\r' && request[n - 1] == '\n') break;
            }
            var parts = request.ToString().Split(' ');
            if (parts.Length < 3 || parts[0] != "GET") return;
            string path = parts[1];
            string body = "";
            int code = 404;
            if (path == "/first" || path == "/second" || path == "/third")
            {
                code = 200;
                string next = path == "/first" ? "second" : path == "/second" ? "third" : "";
                string anchor = next.Length == 0 ? "" :
                    "<p style='margin-top:140px'><a href='/" + next + "'>Toolbar fixture next to " + next + "</a></p>";
                body = "<!doctype html><meta charset=utf-8><title>Toolbar fixture " + path +
                    "</title><body>Toolbar fixture " + path + anchor +
                    "<script>addEventListener('pageshow',()=>{fetch('/seen" + path +
                    "',{cache:'no-store'}).catch(()=>{});});</script>";
            }
            else if (path == "/seen/first" || path == "/seen/second" || path == "/seen/third")
            {
                seen.AddOrUpdate(path.Substring(6), 1, (_, old) => old + 1);
                code = 204;
            }
            byte[] bytes = Encoding.UTF8.GetBytes(body);
            byte[] header = Encoding.ASCII.GetBytes(
                "HTTP/1.1 " + (code == 200 ? "200 OK" : code == 204 ? "204 No Content" : "404 Not Found") +
                "\r\nContent-Type: text/html; charset=utf-8\r\nCache-Control: no-store\r\nConnection: close\r\nContent-Length: " +
                bytes.Length + "\r\n\r\n");
            stream.Write(header, 0, header.Length);
            stream.Write(bytes, 0, bytes.Length);
        }
        catch (IOException) { }
        catch (SocketException) { }
    }

    public void Dispose()
    {
        listener.Stop();
        acceptLoop.Wait(3000);
    }
}
'@
    }
}

function Get-BrowserToolbarFixtureBookmarks {
    param([ValidateRange(1,65535)][int]$Port)
    [ordered]@{ Title = 'Toolbar setup first'; Url = "http://127.0.0.1:$Port/first"; Scope = 'global' }
}

function Test-BrowserToolbarBookmarkSetupTarget {
    param([string]$ExpectedTitle, [string]$ActualTitle, [bool]$Owned, [bool]$Button,
          [bool]$Enabled, [bool]$Visible)
    $ExpectedTitle -ceq 'Toolbar setup first' -and
        $ActualTitle -ceq $ExpectedTitle -and $Owned -and $Button -and $Enabled -and $Visible
}

function New-SmokeBrowserToolbarBookmarkSite {
    param([Parameter(Mandatory)][string]$SmokeRoot, [Parameter(Mandatory)][string]$DataDirectory,
          [Parameter(Mandatory)][string]$DatabasePath)
    if ($env:GITHUB_ACTIONS -cne 'true' -or $env:RUNNER_ENVIRONMENT -cne 'github-hosted' -or
        $env:RUNNER_OS -cne 'Windows' -or -not $env:RUNNER_TEMP -or -not [Environment]::UserInteractive) {
        throw 'Browser bookmark seeding requires the disposable interactive GitHub-hosted Windows runner.'
    }
    foreach ($path in @($SmokeRoot, $DataDirectory, $DatabasePath)) {
        if (-not [IO.Path]::IsPathFullyQualified($path) -or
            -not ([IO.Path]::GetFullPath($path) -ceq $path)) {
            throw 'Browser bookmark fixture paths must be canonical and absolute.'
        }
    }
    Assert-PathIsChildOf -Root $startupSmokeRoot -Candidate $SmokeRoot -Description 'Hosted browser bookmark root'
    if ([IO.Path]::GetFileName($SmokeRoot) -notmatch '^startup-\d+-[0-9a-f]{32}$' -or
        $DataDirectory -cne (Join-Path $SmokeRoot 'gateway-data') -or
        $DatabasePath -cne (Join-Path $DataDirectory 'gateway.db')) {
        throw 'Browser bookmark seeding requires the generated temporary app database.'
    }
    Assert-DirectoryWithoutReparsePoint $startupSmokeRoot
    Assert-DirectoryWithoutReparsePoint $SmokeRoot
    Assert-DirectoryWithoutReparsePoint $DataDirectory
    $db = Get-Item -LiteralPath $DatabasePath
    if ($db.PSIsContainer -or ($db.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
        throw 'Browser bookmark seeding refused a non-fixture database.'
    }
    Assert-ProfileMutexAvailable -Name (Get-ProfileMutexName -DataDirectory $DataDirectory)
    $empty = Invoke-SmokeSqlite -DatabasePath $DatabasePath -Query @'
SELECT (SELECT COUNT(*) FROM providers)
     + (SELECT COUNT(*) FROM app_settings WHERE "Key" = 'Inspiration.BrowserSettings'
         OR ("Key" = 'Sync.WebDav.AutoSyncEnabled' AND lower("Value") = 'true'));
'@
    if ($empty -cne '0') { throw 'Browser bookmark seeding requires a clean profile without providers or sync.' }

    Initialize-BrowserToolbarFixtureTypes
    $site = [BrowserToolbarSmokeSite]::new()
    try {
        $settings = [ordered]@{
            StartupMode = 'quickStart'
            ToolbarPinnedByDefault = $false
            Bookmarks = @(Get-BrowserToolbarFixtureBookmarks $site.Port)
        }
        $jsonLiteral = ($settings | ConvertTo-Json -Compress -Depth 4).Replace("'", "''")
        try {
            $insert = 'INSERT INTO app_settings ("Key","Value","UpdatedAtUtc") VALUES (''Inspiration.BrowserSettings'',''{0}'',datetime(''now''));' -f $jsonLiteral
            $verify = 'SELECT COUNT(*) FROM app_settings WHERE "Key" = ''Inspiration.BrowserSettings'' AND "Value" = ''{0}'';' -f $jsonLiteral
            [void](Invoke-SmokeSqlite -DatabasePath $DatabasePath -Query $insert 2>$null)
            if ((Invoke-SmokeSqlite -DatabasePath $DatabasePath -Query $verify 2>$null) -cne '1') {
                throw 'New browser settings did not read back exactly.'
            }
        } catch {
            # The SQL helper may include the full query on error. Keep even the
            # fixture URLs and SQLite data out of the diagnostic log.
            throw 'Could not seed and verify the isolated browser bookmark settings.'
        }
        return $site
    } catch {
        $site.Dispose()
        throw
    }
}

function Assert-SmokeBrowserToolbarInput {
    param(
        [Parameter(Mandatory)][System.Diagnostics.Process]$Process,
        [Parameter(Mandatory)][string]$SmokeRoot,
        [Parameter(Mandatory)][string]$DataDirectory,
        [Parameter(Mandatory)][string]$ExpectedExecutable,
        [Parameter(Mandatory)][hashtable]$ChildVariables,
        [Parameter(Mandatory)]$Site,
        [switch]$BackOnly
    )
    if ($env:GITHUB_ACTIONS -cne 'true' -or $env:RUNNER_ENVIRONMENT -cne 'github-hosted' -or
        $env:RUNNER_OS -cne 'Windows' -or -not $env:RUNNER_TEMP -or -not [Environment]::UserInteractive) {
        throw 'Native browser toolbar input requires a disposable interactive GitHub-hosted Windows runner.'
    }
    foreach ($path in @($SmokeRoot, $DataDirectory, $ExpectedExecutable)) {
        if (-not [IO.Path]::IsPathFullyQualified($path) -or
            -not ([IO.Path]::GetFullPath($path) -ceq $path)) {
            throw 'Browser fixture paths must already be canonical absolute paths.'
        }
    }
    if ($DataDirectory -cne (Join-Path $SmokeRoot 'gateway-data') -or
        $ExpectedExecutable -cne (Join-Path $SmokeRoot 'publish\LLMGateway.exe') -or
        $ChildVariables['LLMGATEWAY_DATA_DIRECTORY'] -cne $DataDirectory -or
        $ChildVariables['WEBVIEW2_USER_DATA_FOLDER'] -cne (Join-Path $SmokeRoot 'webview-fixture') -or
        $ChildVariables['HTTP_PROXY'] -cne '' -or $ChildVariables['HTTPS_PROXY'] -cne '' -or
        $ChildVariables['ALL_PROXY'] -cne '' -or $ChildVariables['NO_PROXY'] -cne '127.0.0.1,localhost') {
        throw 'Browser fixture requires the copied app, generated profile, and direct loopback child configuration.'
    }
    $webViewArgs = [string]$ChildVariables['WEBVIEW2_ADDITIONAL_BROWSER_ARGUMENTS']
    foreach ($flag in @('--no-proxy-server', '--disable-background-networking', '--disable-component-update',
            '--disable-sync', '--no-first-run', '--host-resolver-rules="MAP * ~NOTFOUND, EXCLUDE 127.0.0.1"')) {
        if (-not $webViewArgs.Contains($flag, [StringComparison]::Ordinal)) {
            throw 'Browser fixture child is missing its fixed WebView test configuration.'
        }
    }
    Assert-PathIsChildOf -Root $startupSmokeRoot -Candidate $SmokeRoot -Description 'Hosted browser fixture root'
    Assert-PathIsChildOf -Root $SmokeRoot -Candidate $DataDirectory -Description 'Hosted browser fixture profile'
    Assert-PathIsChildOf -Root $SmokeRoot -Candidate $ExpectedExecutable -Description 'Hosted browser fixture EXE'
    if ([IO.Path]::GetFileName($SmokeRoot) -notmatch '^startup-\d+-[0-9a-f]{32}$') {
        throw 'The browser fixture needs the generated startup smoke directory.'
    }
    Assert-DirectoryWithoutReparsePoint $SmokeRoot
    Assert-DirectoryWithoutReparsePoint $DataDirectory
    Assert-DirectoryWithoutReparsePoint (Split-Path -Parent $ExpectedExecutable)
    $Process.Refresh()
    if ($Process.HasExited -or -not [string]::Equals($Process.MainModule.FileName, $ExpectedExecutable,
            [StringComparison]::OrdinalIgnoreCase)) {
        throw 'Refusing browser input for anything but the copied fixture executable.'
    }
    $fixturePid = [uint32]$Process.Id

    Add-Type -AssemblyName UIAutomationClient
    Add-Type -AssemblyName UIAutomationTypes
    if ($Site -isnot [BrowserToolbarSmokeSite]) { throw 'Missing the previously seeded loopback fixture.' }

    function Wait-BrowserFixture($stage, [scriptblock]$probe, [int]$seconds = 15) {
        $until = [DateTime]::UtcNow.AddSeconds($seconds)
        do {
            try { if ($value = & $probe) { return $value } }
            catch [System.Windows.Automation.ElementNotAvailableException] {}
            Start-Sleep -Milliseconds 100
        } while ([DateTime]::UtcNow -lt $until)
        throw "Browser toolbar fixture stopped at: $stage."
    }
    $ae = [System.Windows.Automation.AutomationElement]
    $owned = [System.Windows.Automation.PropertyCondition]::new($ae::ProcessIdProperty, [int]$fixturePid)

    function Find-BrowserFixture([string]$id, [switch]$ByName, $Within) {
        $property = if ($ByName) { $ae::NameProperty } else { $ae::AutomationIdProperty }
        $match = [System.Windows.Automation.AndCondition]::new($owned,
            [System.Windows.Automation.PropertyCondition]::new($property, $id))
        $windows = if ($Within) { @($Within) } else {
            $ae::RootElement.FindAll([System.Windows.Automation.TreeScope]::Children, $owned)
        }
        foreach ($window in $windows) {
            foreach ($node in $window.FindAll([System.Windows.Automation.TreeScope]::Descendants, $match)) {
                $bounds = $node.Current.BoundingRectangle
                if (-not $node.Current.IsOffscreen -and -not $bounds.IsEmpty -and $bounds.Width -gt 1 -and $bounds.Height -gt 1) {
                    return $node
                }
            }
        }
    }
    function Move-BrowserFixture($node, [switch]$Click) {
        $bounds = $node.Current.BoundingRectangle
        if ($bounds.IsEmpty -or $bounds.Width -lt 2 -or $bounds.Height -lt 2) {
            throw 'The browser fixture input target has no usable bounds.'
        }
        $x = [int]($bounds.Left + $bounds.Width / 2)
        $y = [int]($bounds.Top + $bounds.Height / 2)
        if (-not [BrowserToolbarSmokeInput]::Pointer($paneHandle, $fixturePid, $x, $y, $Click.IsPresent, $false)) {
            throw 'Browser fixture input refused: the captured pane is not foreground or the target is not owned.'
        }
    }
    function Get-BrowserFixtureLiveToolbar {
        $toolbar = Find-BrowserFixture 'SidebarBrowserToolbar'
        if (-not $toolbar) { throw 'The open toolbar does not expose verifiable live bounds.' }
        $bounds = $toolbar.Current.BoundingRectangle
        foreach ($id in @('SidebarBrowserBackButton', 'SidebarBrowserAddressBox')) {
            $child = Find-BrowserFixture $id
            if (-not $child -or -not $bounds.Contains($child.Current.BoundingRectangle)) {
                throw 'The live toolbar bounds do not contain its history and address controls.'
            }
        }
        return $toolbar
    }
    function Send-BrowserFixtureMouseOnlyLeave($point) {
        if (-not [BrowserToolbarSmokeInput]::Pointer($paneHandle, $fixturePid, $point.X, $point.Y, $false, $true)) {
            throw 'Browser fixture mouse-only leave refused: the uncovered WebView point is not in the foreground pane.'
        }
    }
    function Get-BrowserFixtureLeavePoint($PreviousPoint) {
        $content = Find-BrowserFixture '网页内容' -ByName -Within $sidebar
        if (-not $content -or $content.Current.AutomationId -cnotlike 'SidebarBrowserWebView_*') {
            throw 'No visible, app-tagged WebView for the mouse-only leave.'
        }
        $toolbar = Get-BrowserFixtureLiveToolbar
        Get-BrowserToolbarUncoveredPoint $content.Current.BoundingRectangle $toolbar.Current.BoundingRectangle $trigger.Current.BoundingRectangle $PreviousPoint
    }
    function Write-BrowserFixtureAddressDiagnostic {
        param(
            [ValidateSet('before-address-click','editor-focus-observed','before-enter','key-refused')][string]$Stage,
            [ValidateSet('setup-first','setup-second','setup-third','keyboard-ctrl-l')][string]$Phase,
            [ValidateSet('same-handle','same-process-proven-owner','unrelated-same-process','other','missing')][string]$Foreground
        )
        if (-not $Foreground) {
            $Foreground = [BrowserToolbarSmokeInput]::ForegroundRelation($paneHandle, $fixturePid)
        }
        $focused = 'no'
        try {
            # Only report whether the existing matching UIA address editor was
            # focused. Do not expose peer names, IDs, window handles or values.
            if (Get-BrowserFixtureAddress) { $focused = 'yes' }
        } catch {}
        Write-Host ("Browser fixture input: stage={0}; phase={1}; foreground={2}; focused-address={3}." -f $Stage,$Phase,$Foreground,$focused)
    }
    function Send-BrowserFixtureKey {
        param([byte]$Key,
              [ValidateSet('setup-first','setup-second','setup-third','keyboard-ctrl-l')][string]$Phase,
              [switch]$Control)
        $relation = $null
        if (-not [BrowserToolbarSmokeInput]::Key($paneHandle, $fixturePid, $Key, $Control.IsPresent, [ref]$relation)) {
            Write-BrowserFixtureAddressDiagnostic -Stage 'key-refused' -Phase $Phase -Foreground $relation
            throw 'Browser fixture refused a key outside its foreground pane.'
        }
    }
    function Get-BrowserFixtureAddress {
        $address = Find-BrowserFixture 'SidebarBrowserAddressBox'
        if ($address) {
            $children = $address.FindAll([System.Windows.Automation.TreeScope]::Descendants, $owned)
            foreach ($item in @($address) + @($children | ForEach-Object { $_ })) {
                $value = $null
                if ($item.TryGetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern, [ref]$value) -and
                    -not $value.Current.IsReadOnly -and $item.Current.HasKeyboardFocus) {
                    return $value
                }
            }
        }
    }
    function Test-BrowserFixtureToolbarOpen {
        [bool](Find-BrowserFixture 'SidebarBrowserBackButton')
    }

    $open = Wait-BrowserFixture 'open-sidebar fixture button' { Find-BrowserFixture 'OpenExternalSidebarButton' }
    $open.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
    $sidebar = Wait-BrowserFixture 'owned sidebar window' {
        foreach ($window in $ae::RootElement.FindAll([System.Windows.Automation.TreeScope]::Children, $owned)) {
            if ($window.Current.NativeWindowHandle -and (Find-BrowserFixture 'SidebarBrowserTabButton' -Within $window)) {
                return $window
            }
        }
    }
    $paneHandle = [IntPtr]$sidebar.Current.NativeWindowHandle
    if (-not [BrowserToolbarSmokeInput]::Activate($paneHandle, $fixturePid)) {
        throw 'Refusing browser activation: the sidebar HWND is not owned or could not be made foreground.'
    }
    $tab = Find-BrowserFixture 'SidebarBrowserTabButton' -Within $sidebar
    Move-BrowserFixture $tab -Click
    $trigger = Wait-BrowserFixture 'browser header trigger' { Find-BrowserFixture '显示或隐藏浏览器工具栏' -ByName -Within $sidebar }
    function Get-ExactFixtureWebView {
        $node = Find-BrowserFixture '网页内容' -ByName -Within $sidebar
        if ($node -and $node.Current.AutomationId -clike 'SidebarBrowserWebView_*') { $node }
    }
    function Open-BrowserFixtureNextLink([string]$From, [string]$To) {
        if (("$From/$To") -cnotin @('first/second','second/third')) {
            throw 'The browser fixture refused a link outside its fixed same-origin route.'
        }
        $title = "Toolbar fixture /$From"
        $label = "Toolbar fixture next to $To"
        $documentMatch = [System.Windows.Automation.AndCondition]::new(
            [System.Windows.Automation.PropertyCondition]::new($ae::NameProperty, $title),
            [System.Windows.Automation.PropertyCondition]::new($ae::ControlTypeProperty, [System.Windows.Automation.ControlType]::Document))
        $linkMatch = [System.Windows.Automation.AndCondition]::new(
            [System.Windows.Automation.PropertyCondition]::new($ae::NameProperty, $label),
            [System.Windows.Automation.PropertyCondition]::new($ae::ControlTypeProperty, [System.Windows.Automation.ControlType]::Hyperlink))
        $tree = [System.Windows.Automation.TreeScope]::Descendants
        $invoke = Wait-BrowserFixture "unique synthetic $From-to-$To hyperlink inside the same app-owned WebView" {
            $webView = Get-ExactFixtureWebView
            if (-not $webView -or -not [System.Windows.Automation.Automation]::Compare($initialWebView,$webView)) { return }
            $documents = $webView.FindAll($tree,$documentMatch)
            if ($documents.Count -ne 1 -or $documents[0].Current.IsOffscreen) { return }
            $links = $documents[0].FindAll($tree,$linkMatch)
            if ($links.Count -ne 1) { return }
            $link = $links[0]
            $bounds = $link.Current.BoundingRectangle
            $pattern = $null
            if ($link.Current.IsEnabled -and -not $link.Current.IsOffscreen -and -not $bounds.IsEmpty -and
                $webView.Current.BoundingRectangle.Contains($bounds) -and
                $link.TryGetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern, [ref]$pattern)) {
                return $pattern
            }
        } 12
        $before = $Site.Seen($To)
        $invoke.Invoke()
        [void](Wait-BrowserFixture "$To loopback document activated via its fixed setup link" { $Site.Seen($To) -gt $before } 30)
    }
    function Wait-BrowserFixtureSetupCollapsed {
        if (Test-BrowserFixtureToolbarOpen) {
            Send-BrowserFixtureMouseOnlyLeave (Get-BrowserFixtureLeavePoint)
        }
        [void](Wait-BrowserFixture 'navigation setup toolbar settles closed' { -not (Test-BrowserFixtureToolbarOpen) } 5)
    }
    function Write-BrowserFixtureNativeHoverSnapshot {
        $where = 'unknown'
        try {
            $x = 0; $y = 0
            if ([BrowserToolbarSmokeInput]::ReadCursorForDiagnostics($paneHandle,$fixturePid,[ref]$x,[ref]$y)) {
                $hit = $ae::FromPoint([Windows.Point]::new($x,$y))
                $where = 'other'
                $walker = [System.Windows.Automation.TreeWalker]::RawViewWalker
                for ($depth=0; $hit -and $depth -lt 16 -and $hit.Current.ProcessId -eq $fixturePid; $depth++) {
                    if ([System.Windows.Automation.Automation]::Compare($hit,$trigger)) { $where = 'header'; break }
                    $hit = $walker.GetParent($hit)
                }
            }
        } catch { $where = 'unknown' }
        $toolbar = $false; $backSeen = $false; $backEnabled = $false; $backInvoke = $false
        try {
            $toolbar = [bool](Find-BrowserFixture 'SidebarBrowserToolbar')
            $back = Find-BrowserFixture 'SidebarBrowserBackButton'
            if ($back) {
                $backSeen = $true
                $backEnabled = $back.Current.IsEnabled
                $pattern = $null
                $backInvoke = $back.TryGetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern,[ref]$pattern)
            }
        } catch {}
        Write-Host ("Browser fixture measured hover: hit={0}; toolbar-visible={1}; back-visible={2}; back-enabled={3}; back-invoke-pattern={4}." -f $where,$toolbar,$backSeen,$backEnabled,$backInvoke)
    }

    $firstTitle = 'Toolbar setup first'
    $firstBookmark = Wait-BrowserFixture 'app-owned synthetic first bookmark' {
        $node = Find-BrowserFixture $firstTitle -ByName -Within $sidebar
        if (-not $node) { return }
        $isOwned = $node.Current.ProcessId -eq $fixturePid
        $isButton = $node.Current.ControlType -eq [System.Windows.Automation.ControlType]::Button
        if (Test-BrowserToolbarBookmarkSetupTarget $firstTitle $node.Current.Name $isOwned $isButton $node.Current.IsEnabled (-not $node.Current.IsOffscreen)) {
            $node
        }
    } 10
    $firstBookmark.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
    [void](Wait-BrowserFixture 'first loopback document activated via the app bookmark' { $Site.Seen('first') -ge 1 } 30)
    $initialWebView = Wait-BrowserFixture 'visible app-owned tagged WebView for the fixture document' { Get-ExactFixtureWebView } 10
    Open-BrowserFixtureNextLink 'first' 'second'
    Open-BrowserFixtureNextLink 'second' 'third'
    Wait-BrowserFixtureSetupCollapsed

    # No focus assignment, UIA invoke, extra click, or Escape is allowed in
    # the repro. Three distinct entries matter: Back stays enabled on second.
    try {
        Move-BrowserFixture $trigger
        [void](Wait-BrowserFixture 'hover-open Back with three native history entries' {
            $button = Find-BrowserFixture 'SidebarBrowserBackButton'
            $button -and $button.Current.IsEnabled
        } 5)
        Start-Sleep -Milliseconds 250
        $back = Find-BrowserFixture 'SidebarBrowserBackButton'
        if (-not $back -or -not $back.Current.IsEnabled) { throw 'Back lost its real history before click.' }
    } finally { Write-BrowserFixtureNativeHoverSnapshot }
    $leavePoint = Get-BrowserFixtureLeavePoint
    $secondBefore = $Site.Seen('second')
    Move-BrowserFixture $back -Click
    Send-BrowserFixtureMouseOnlyLeave $leavePoint
    [void](Wait-BrowserFixture 'physical Back activated the middle document' { $Site.Seen('second') -gt $secondBefore } 15)
    Write-Host 'Physical Back reached the middle loopback document with only a subsequent mouse move.'
    [void](Wait-BrowserFixture 'toolbar collapses after Back and mouse-only leave' { -not (Test-BrowserFixtureToolbarOpen) } 3)
    Start-Sleep -Milliseconds 450
    if (Test-BrowserFixtureToolbarOpen) { throw 'Toolbar reopened after the Back leave without input.' }

    Move-BrowserFixture $trigger
    [void](Wait-BrowserFixture 'reopened Back still enabled on the middle history entry' {
        $button = Find-BrowserFixture 'SidebarBrowserBackButton'
        $button -and $button.Current.IsEnabled
    } 5)
    Write-Host 'Verified physical Back then mouse-only WebView leave; toolbar closed while Back remained available.'
    if ($BackOnly) { return }

    [void](Wait-BrowserFixture 'hover-open Refresh' {
        $button = Find-BrowserFixture 'SidebarBrowserReloadButton'
        $button -and $button.Current.IsEnabled -and $button.Current.Name -ceq '刷新网页'
    } 5)
    Start-Sleep -Milliseconds 250
    $refresh = Find-BrowserFixture 'SidebarBrowserReloadButton'
    if (-not $refresh -or -not $refresh.Current.IsEnabled -or $refresh.Current.Name -cne '刷新网页') {
        throw 'Idle Refresh became unavailable before click; Stop does not count.'
    }
    $leavePoint = Get-BrowserFixtureLeavePoint
    $secondBefore = $Site.Seen('second')
    Move-BrowserFixture $refresh -Click
    Send-BrowserFixtureMouseOnlyLeave $leavePoint
    [void](Wait-BrowserFixture 'physical Refresh reactivated the middle document' { $Site.Seen('second') -gt $secondBefore } 15)
    [void](Wait-BrowserFixture 'toolbar collapses after Refresh and mouse-only leave' { -not (Test-BrowserFixtureToolbarOpen) } 3)

    # A separate navigation follows the actual regression assertions. Real
    # Ctrl+L still uses its original owned-pane guard; no focus is reassigned.
    Open-BrowserFixtureNextLink 'second' 'third'
    Wait-BrowserFixtureSetupCollapsed
    Send-BrowserFixtureKey -Key 0x4C -Phase 'keyboard-ctrl-l' -Control
    [void](Wait-BrowserFixture 'Ctrl+L focused the address after animated reveal' { Get-BrowserFixtureAddress } 5)
    Send-BrowserFixtureMouseOnlyLeave (Get-BrowserFixtureLeavePoint $leavePoint)
    Start-Sleep -Milliseconds 850
    if (-not (Get-BrowserFixtureAddress) -or -not (Test-BrowserFixtureToolbarOpen)) {
        throw 'Keyboard address focus did not keep the toolbar open.'
    }
    Write-Host 'Verified physical Refresh and an independent keyboard/address retention case.'
}
