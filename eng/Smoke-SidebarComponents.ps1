# This is called only by the disposable hosted Windows Smoke-PublishedApp lane.
if ($env:GITHUB_ACTIONS -cne 'true' -or -not $env:RUNNER_TEMP -or -not $CheckSidebarComponents -or
    $env:RUNNER_ENVIRONMENT -cne 'github-hosted' -or $env:RUNNER_OS -cne 'Windows') {
    throw 'Sidebar acceptance is only for the disposable GitHub-hosted Windows startup smoke.'
}

Add-Type -AssemblyName UIAutomationClient
Add-Type -AssemblyName UIAutomationTypes

# WinUI ToggleButton exposes TogglePattern, but the tab changes pages through Click.
# Drive normal keyboard activation only when the exact owned fixture pane has focus.
Add-Type -TypeDefinition @"
using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
public static class SidebarTabFixtureKeyboard
{
    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint pid);
    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hwnd);
    [DllImport("user32.dll")]
    private static extern void keybd_event(byte key, byte scan, uint flags, UIntPtr extra);
    private static bool Owned(IntPtr pane, uint expectedPid) =>
        pane != IntPtr.Zero && GetWindowThreadProcessId(pane, out var pid) != 0 && pid == expectedPid;
    public static bool Activate(IntPtr pane, uint expectedPid)
    {
        if (!Owned(pane, expectedPid)) return false;
        if (GetForegroundWindow() == pane) return true;

        // Activation can be queued on the pane's UI thread. Request it once and
        // observe the exact pane, without forcing foreground or sending input.
        SetForegroundWindow(pane);
        var wait = Stopwatch.StartNew();
        while (wait.ElapsedMilliseconds < 3000)
        {
            if (!Owned(pane, expectedPid)) return false;
            if (GetForegroundWindow() == pane) return true;
            Thread.Sleep(50);
        }
        return false;
    }
    public static string DescribeForeground(IntPtr pane, uint expectedPid)
    {
        if (!Owned(pane, expectedPid)) return "pane-not-owned";
        var foreground = GetForegroundWindow();
        if (foreground == pane) return "exact-pane";
        if (foreground == IntPtr.Zero ||
            GetWindowThreadProcessId(foreground, out var foregroundPid) == 0)
            return "foreground-unavailable";
        return foregroundPid == expectedPid ? "different-window-in-fixture-process" : "different-process";
    }
    public static bool Space(IntPtr pane, uint expectedPid)
    {
        if (!Owned(pane, expectedPid) || GetForegroundWindow() != pane) return false;
        keybd_event(0x20, 0, 0, UIntPtr.Zero);
        keybd_event(0x20, 0, 2, UIntPtr.Zero);
        return true;
    }
}
"@

function Wait-SmokeSidebarCondition {
    param([string]$Description, [scriptblock]$Probe)
    $deadline = [DateTime]::UtcNow.AddSeconds(20)
    do {
        try {
            $value = & $Probe
            if ($value) { return $value }
        } catch [System.Windows.Automation.ElementNotAvailableException] {
            # A selection or popup may replace its UIA peer between reads.
        }
        Start-Sleep -Milliseconds 200
    } while ([DateTime]::UtcNow -lt $deadline)
    throw "Timed out waiting for $Description."
}

function Find-SmokeSidebarElement {
    param([int]$ProcessId, [string]$Value, [switch]$ByName, [switch]$IncludeOffscreen)
    $ae = [System.Windows.Automation.AutomationElement]
    $children = [System.Windows.Automation.TreeScope]::Children
    $descendants = [System.Windows.Automation.TreeScope]::Descendants
    $owner = [System.Windows.Automation.PropertyCondition]::new($ae::ProcessIdProperty, $ProcessId)
    $property = if ($ByName) { $ae::NameProperty } else { $ae::AutomationIdProperty }
    $match = [System.Windows.Automation.AndCondition]::new($owner,
        [System.Windows.Automation.PropertyCondition]::new($property, $Value))
    foreach ($window in $ae::RootElement.FindAll($children, $owner)) {
        foreach ($node in $window.FindAll($descendants, $match)) {
            if ($IncludeOffscreen -or -not $node.Current.IsOffscreen) { return $node }
        }
    }
}

function Wait-SmokeSidebarSettingsControl {
    param([int]$OwnerPid, [string]$Id)
    # Settings controls below the fold can still have a UIA peer on WinUI.
    # Only this settings path can scroll; the sidebar hidden-tab checks must
    # continue to require a visible element.
    $observed = @{ Target = 'not found'; Scroll = 'no owned vertical scroll pattern'; Moves = 0; ItemMoves = 0 }
    try {
        return (Wait-SmokeSidebarCondition "$Id enabled and visible in Settings" {
            $item = Find-SmokeSidebarElement $OwnerPid $Id -IncludeOffscreen
            if ($item) {
                $observed.Target = "enabled=$($item.Current.IsEnabled), offscreen=$($item.Current.IsOffscreen)"
                if (-not $item.Current.IsOffscreen) {
                    if ($item.Current.IsEnabled) { return $item }
                    return
                }
                $pattern = $null
                if ($observed.ItemMoves -lt 2 -and $item.TryGetCurrentPattern([System.Windows.Automation.ScrollItemPattern]::Pattern, [ref]$pattern)) {
                    $observed.Scroll = 'owned target ScrollItemPattern'
                    $observed.Moves++
                    $observed.ItemMoves++
                    $pattern.ScrollIntoView()
                    return
                }
            } else {
                $observed.Target = 'not found'
            }

            # WinUI buttons need not expose ScrollItemPattern. Follow only the
            # target's or Settings selector's same-process ancestor chain.
            $anchor = if ($item) { $item } else {
                Find-SmokeSidebarElement $OwnerPid 'SettingsSidebarTab' -IncludeOffscreen
            }
            if (-not $anchor) {
                $anchor = Find-SmokeSidebarElement $OwnerPid 'MainScrollViewer' -IncludeOffscreen
            }
            $walker = [System.Windows.Automation.TreeWalker]::RawViewWalker
            for ($depth = 0; $anchor -and $depth -lt 28; $depth++) {
                if ($anchor.Current.ProcessId -ne $OwnerPid) { break }
                $pattern = $null
                if ($anchor.TryGetCurrentPattern([System.Windows.Automation.ScrollPattern]::Pattern, [ref]$pattern) -and
                    $pattern.Current.VerticallyScrollable) {
                    $percent = $pattern.Current.VerticalScrollPercent
                    $observed.Scroll = "owned ScrollPattern at $percent percent"
                    $targetBounds = if ($item) { $item.Current.BoundingRectangle } else { $null }
                    $above = $targetBounds -and $targetBounds.Width -gt 0 -and $targetBounds.Height -gt 0 -and
                        $targetBounds.Bottom -le $anchor.Current.BoundingRectangle.Top
                    if ($above -and $percent -gt 0) {
                        $pattern.Scroll([System.Windows.Automation.ScrollAmount]::NoAmount,
                            [System.Windows.Automation.ScrollAmount]::SmallDecrement)
                        $observed.Moves++
                    } elseif (-not $above -and $percent -lt 100) {
                        $pattern.Scroll([System.Windows.Automation.ScrollAmount]::NoAmount,
                            [System.Windows.Automation.ScrollAmount]::SmallIncrement)
                        $observed.Moves++
                    }
                    return
                }
                $anchor = $walker.GetParent($anchor)
            }
        })
    } catch {
        Write-Host ("Settings UIA diagnostics for {0}: target {1}; {2}; moves {3}." -f
            $Id, $observed.Target, $observed.Scroll, $observed.Moves)
        throw
    }
}

function Select-SmokeSidebarItem {
    param([int]$OwnerPid, [string]$Id)
    $target = Wait-SmokeSidebarCondition "$Id ready for selection" {
        $item = Find-SmokeSidebarElement $OwnerPid $Id
        if ($item -and $item.Current.IsEnabled) {
            if ($Id -like 'AppearanceTheme*') {
                # A persisted value can be visible before the async save returns
                # to the dispatcher and reenables the radio group.
                $selector = Find-SmokeSidebarElement $OwnerPid 'AppearanceThemeSelector'
                if (-not ($selector -and $selector.Current.IsEnabled)) { return }
            }
            $item
        }
    }
    $pattern = $target.GetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern)
    $pattern.Select()
    [void](Wait-SmokeSidebarCondition "selection of $Id" {
        $item = Find-SmokeSidebarElement $OwnerPid $Id
        $item -and $item.GetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern).Current.IsSelected
    })
}

function Invoke-SmokeSidebarButton {
    param([int]$OwnerPid, [string]$Id, [switch]$SettingsScroll)
    $target = if ($SettingsScroll) {
        Wait-SmokeSidebarSettingsControl $OwnerPid $Id
    } else {
        Wait-SmokeSidebarCondition $Id {
            $item = Find-SmokeSidebarElement $OwnerPid $Id
            if ($item -and $item.Current.IsEnabled) { $item }
        }
    }
    $target.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
}

function Select-SmokeSidebarTasksTab {
    param([int]$OwnerPid)
    $id = 'SidebarAgentProgressTabButton'
    $target = Find-SmokeSidebarElement $OwnerPid $id
    if (-not $target) {
        # Narrow panes may clip the final tab; scroll only the owned sidebar strip.
        $strip = Find-SmokeSidebarElement $OwnerPid 'SidebarTabStripScrollViewer'
        $scroll = $null
        if ($strip -and $strip.TryGetCurrentPattern([System.Windows.Automation.ScrollPattern]::Pattern, [ref]$scroll) -and
            $scroll.Current.HorizontallyScrollable) {
            $scroll.SetScrollPercent(100, [System.Windows.Automation.ScrollPattern]::NoScroll)
        }
        $target = Wait-SmokeSidebarCondition 'visible Tasks tab in the owned strip' {
            Find-SmokeSidebarElement $OwnerPid $id
        }
    }

    $ae = [System.Windows.Automation.AutomationElement]
    $scope = [System.Windows.Automation.TreeScope]
    $processCondition = [System.Windows.Automation.PropertyCondition]::new($ae::ProcessIdProperty, $OwnerPid)
    $match = [System.Windows.Automation.AndCondition]::new($processCondition,
        [System.Windows.Automation.PropertyCondition]::new($ae::AutomationIdProperty, $id))
    $windows = @($ae::RootElement.FindAll($scope::Children, $processCondition) | Where-Object {
        $peer = $_.FindFirst($scope::Descendants, $match)
        $peer -and [System.Windows.Automation.Automation]::Compare($peer, $target)
    })
    if ($windows.Count -ne 1 -or $windows[0].Current.NativeWindowHandle -eq 0) {
        throw 'The active Tasks tab does not belong to exactly one owned fixture window.'
    }
    $pane = [IntPtr]::new($windows[0].Current.NativeWindowHandle)
    if (-not [SidebarTabFixtureKeyboard]::Activate($pane, [uint32]$OwnerPid)) {
        $foregroundRelation = [SidebarTabFixtureKeyboard]::DescribeForeground($pane, [uint32]$OwnerPid)
        throw "The Tasks fixture pane could not acquire the foreground ($foregroundRelation)."
    }
    $target.SetFocus()
    [void](Wait-SmokeSidebarCondition 'keyboard focus on the exact Tasks tab' {
        $focused = $ae::FocusedElement
        $focused -and $focused.Current.ProcessId -eq $OwnerPid -and [System.Windows.Automation.Automation]::Compare($focused, $target)
    })
    $active = $ae::FocusedElement
    if (-not $active -or $active.Current.ProcessId -ne $OwnerPid -or -not [System.Windows.Automation.Automation]::Compare($active, $target) -or
        -not [SidebarTabFixtureKeyboard]::Space($pane, [uint32]$OwnerPid)) {
        throw 'The fixture refused keyboard activation outside the owned Tasks tab.'
    }
    [void](Wait-SmokeSidebarCondition 'selected Tasks tab and inline task page' {
        $tab = Find-SmokeSidebarElement $OwnerPid $id
        $tab -and $tab.GetCurrentPattern([System.Windows.Automation.TogglePattern]::Pattern).Current.ToggleState -eq
            [System.Windows.Automation.ToggleState]::On -and (Find-SmokeSidebarElement $OwnerPid 'SidebarAgentProgressPanel')
    })
}

function Get-SmokeSidebarToggle {
    param([int]$OwnerPid, [string]$Id)
    $target = Wait-SmokeSidebarSettingsControl $OwnerPid $Id
    return $target.GetCurrentPattern([System.Windows.Automation.TogglePattern]::Pattern)
}

function Assert-SmokeSidebarSetting {
    param([string]$DatabasePath, [string]$Key, [string]$Expected)
    if ($Key -cnotin @('Appearance.Theme', 'Inspiration.HiddenTabs', 'AgentProgress.LocalReportingEnabled')) {
        throw 'Unrecognized fixture setting.'
    }
    [void](Wait-SmokeSidebarCondition "persisted $Key = $Expected" {
        (Invoke-SmokeSqlite -DatabasePath $DatabasePath -Query ('SELECT "Value" FROM app_settings WHERE "Key" = ''{0}'';' -f $Key)) -ceq $Expected
    })
}

function Invoke-SmokeSidebarHelper {
    param([string]$HelperPath, [hashtable]$Variables, [hashtable]$Envelope, [int]$ExpectedCode, [string]$ExpectedReply,
        [Parameter(Mandatory)] [ValidateSet('InitialOff', 'Start', 'ChildStart', 'Update', 'Finish', 'Disabled', 'RestartOff')]
        [string]$Phase)
    if ([IO.Path]::GetFileName($HelperPath) -cne 'lg-progress.exe' -or
        -not (Test-Path -LiteralPath $HelperPath -PathType Leaf)) { throw 'The smoke helper is missing.' }
    $si = New-SmokeProcessStartInfo -Executable $HelperPath -WorkingDirectory (Split-Path -Parent $HelperPath) -Variables $Variables
    $si.CreateNoWindow = $true
    $si.RedirectStandardInput = $true
    $si.RedirectStandardOutput = $true
    $si.RedirectStandardError = $true
    $si.StandardInputEncoding = [Text.UTF8Encoding]::new($false)
    $si.ArgumentList.Add('submit')
    $helper = [Diagnostics.Process]::Start($si)
    if ($null -eq $helper) { throw 'The isolated helper did not start.' }
    try {
        $reply = $helper.StandardOutput.ReadToEndAsync()
        $discard = $helper.StandardError.BaseStream.CopyToAsync([IO.Stream]::Null)
        try { $helper.StandardInput.Write(($Envelope | ConvertTo-Json -Compress -Depth 4)) }
        finally { $helper.StandardInput.Close() }
        if (-not $helper.WaitForExit(10000) -or -not $reply.Wait(2000) -or -not $discard.Wait(2000)) {
            throw "Isolated marker $Phase did not finish within its deadline."
        }

        # Emit only a fixed phase, exit code, and known outcome. Do not print
        # payloads, captured output, or diagnostic streams.
        $text = $reply.Result.Trim()
        $result = if ($text -cin @('Applied','Duplicate','Disabled','Invalid','Conflict','Capacity','Unavailable')) { $text }
            elseif ($text.Length -eq 0) { 'EmptyOutput' }
            else { 'UnexpectedOutput' }
        $exitCode = $helper.ExitCode
        Write-Host ("Isolated marker {0}: exit={1}, result={2}." -f $Phase,$exitCode,$result)
        if ($exitCode -ne $ExpectedCode -or $result -cne $ExpectedReply) {
            throw "Isolated marker $Phase expected $ExpectedReply (exit $ExpectedCode)."
        }
    } finally {
        if (-not $helper.HasExited) { $helper.Kill(); [void]$helper.WaitForExit(10000) }
        $helper.Dispose()
    }
}

function Assert-SmokeSidebarFixtureReady {
    param([string]$DatabasePath)
    $count = Invoke-SmokeSqlite -DatabasePath $DatabasePath -Query @'
SELECT (SELECT COUNT(*) FROM providers)
     + (SELECT COUNT(*) FROM app_settings WHERE ("Key" = 'Sync.WebDav.AutoSyncEnabled'
         OR "Key" = 'AgentProgress.LocalReportingEnabled') AND lower("Value") = 'true');
'@
    if ($count -cne '0') { throw 'Sidebar acceptance requires a fresh profile with no provider, sync or active reporting.' }
}

function Assert-SmokeSidebarComponents {
    param([int]$ProcessId, [string]$DatabasePath, [string]$HelperPath, [hashtable]$Variables, [switch]$AfterRestart)
    if (-not $AfterRestart) {
        Select-SmokeSidebarItem $ProcessId 'NavItemHome'
        Invoke-SmokeSidebarButton $ProcessId 'OpenExternalSidebarButton'
    } else {
        # The app normally restores the previously open sidebar. If not, exercise
        # the protocol-free home button again only after confirming it is absent.
        if (-not (Find-SmokeSidebarElement $ProcessId 'SidebarAgentProgressTabButton' -IncludeOffscreen)) {
            Select-SmokeSidebarItem $ProcessId 'NavItemHome'
            if (-not (Find-SmokeSidebarElement $ProcessId 'SidebarAgentProgressTabButton' -IncludeOffscreen)) {
                Invoke-SmokeSidebarButton $ProcessId 'OpenExternalSidebarButton'
            }
        }
    }
    [void](Wait-SmokeSidebarCondition 'the owned sidebar task button' {
        Find-SmokeSidebarElement $ProcessId 'SidebarAgentProgressTabButton' -IncludeOffscreen
    })
    Select-SmokeSidebarItem $ProcessId 'NavItemSettings'
    Select-SmokeSidebarItem $ProcessId 'SettingsAppearanceTab'
    if ($AfterRestart) {
        [void](Wait-SmokeSidebarCondition 'Dark selection restored from the fixture' {
            $item = Find-SmokeSidebarElement $ProcessId 'AppearanceThemeDark'
            $item -and $item.GetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern).Current.IsSelected
        })
    } else {
        # Set all three native options without changing the runner's Windows theme.
        foreach ($choice in @(@{ Id='AppearanceThemeLight'; Value='light' }, @{ Id='AppearanceThemeSystem'; Value='system' }, @{ Id='AppearanceThemeDark'; Value='dark' })) {
            Select-SmokeSidebarItem $ProcessId $choice.Id
            Assert-SmokeSidebarSetting $DatabasePath 'Appearance.Theme' $choice.Value
            Write-Host "Verified theme selection and isolated persistence: $($choice.Value)."
        }
    }
    Select-SmokeSidebarItem $ProcessId 'SettingsSidebarTab'
    $inspirationId = 'SidebarTabEnabled_inspiration'
    $inspiration = Get-SmokeSidebarToggle $ProcessId $inspirationId
    if (-not $AfterRestart) {
        if ($inspiration.Current.ToggleState -ne [System.Windows.Automation.ToggleState]::On) {
            throw 'A clean sidebar profile did not start with Inspiration visible.'
        }
        $inspiration.Toggle()
        Invoke-SmokeSidebarButton $ProcessId 'SaveSidebarTabSettingsButton' -SettingsScroll
        Assert-SmokeSidebarSetting $DatabasePath 'Inspiration.HiddenTabs' 'inspiration'
    }
    [void](Wait-SmokeSidebarCondition 'Inspiration hidden and Files selected as fallback' {
        $files = Find-SmokeSidebarElement $ProcessId 'SidebarFilesTabButton'
        $files -and -not (Find-SmokeSidebarElement $ProcessId 'SidebarInspirationTabButton') -and
        $files.GetCurrentPattern([System.Windows.Automation.TogglePattern]::Pattern).Current.ToggleState -eq [System.Windows.Automation.ToggleState]::On
    })
    if ($AfterRestart -and $inspiration.Current.ToggleState -ne [System.Windows.Automation.ToggleState]::Off) {
        throw 'The disabled Inspiration tab did not survive restart.'
    }
    Write-Host 'Verified hidden Inspiration tab and the Files fallback in the owned sidebar.'
    $tasksToggleId = 'SidebarTabEnabled_tasks'
    if ((Get-SmokeSidebarToggle $ProcessId $tasksToggleId).Current.ToggleState -ne [System.Windows.Automation.ToggleState]::On) {
        throw 'The Tasks tab should be visible by default, independently of reporting opt-in.'
    }
    if (-not $AfterRestart) {
        Select-SmokeSidebarTasksTab $ProcessId
        (Get-SmokeSidebarToggle $ProcessId $tasksToggleId).Toggle()
        Invoke-SmokeSidebarButton $ProcessId 'SaveSidebarTabSettingsButton' -SettingsScroll
        Assert-SmokeSidebarSetting $DatabasePath 'Inspiration.HiddenTabs' 'inspiration,tasks'
        [void](Wait-SmokeSidebarCondition 'selected Tasks hidden and Files selected again' {
            $files = Find-SmokeSidebarElement $ProcessId 'SidebarFilesTabButton'
            $files -and -not (Find-SmokeSidebarElement $ProcessId 'SidebarAgentProgressTabButton') -and
                -not (Find-SmokeSidebarElement $ProcessId 'SidebarAgentProgressPanel') -and
                $files.GetCurrentPattern([System.Windows.Automation.TogglePattern]::Pattern).Current.ToggleState -eq
                    [System.Windows.Automation.ToggleState]::On
        })
        (Get-SmokeSidebarToggle $ProcessId $tasksToggleId).Toggle()
        Invoke-SmokeSidebarButton $ProcessId 'SaveSidebarTabSettingsButton' -SettingsScroll
        Assert-SmokeSidebarSetting $DatabasePath 'Inspiration.HiddenTabs' 'inspiration'
    }
    $reportingId = 'SettingsAgentProgressSwitch'
    $reporting = Get-SmokeSidebarToggle $ProcessId $reportingId
    if ($reporting.Current.ToggleState -ne [System.Windows.Automation.ToggleState]::Off) {
        throw 'Local reporting was not initially off.'
    }
    $reporter = [Guid]::NewGuid()
    $id = [Guid]::NewGuid()
    $label = 'Sidebar CI marker'
    $start = @{ Reporter=$reporter; Command=@{ Action='Start'; Id=$id; Sequence=1; Category='Gateway'; Role='Test'; Stage='Working'; Label=$label } }
    $offPhase = if ($AfterRestart) { 'RestartOff' } else { 'InitialOff' }
    Invoke-SmokeSidebarHelper $HelperPath $Variables $start 3 'Unavailable' -Phase $offPhase
    if ($AfterRestart) {
        Write-Host 'Published sidebar: theme selection, hidden tab and disabled reporting persisted across restart.'
        return
    }
    $reporting.Toggle()
    Assert-SmokeSidebarSetting $DatabasePath 'AgentProgress.LocalReportingEnabled' 'true'
    if ((Get-SmokeSidebarToggle $ProcessId $reportingId).Current.ToggleState -ne [System.Windows.Automation.ToggleState]::On) {
        throw 'The reporting switch did not settle to On after isolated opt-in.'
    }
    Invoke-SmokeSidebarHelper $HelperPath $Variables $start 0 'Applied' -Phase Start
    [void](Wait-SmokeSidebarCondition 'one active marker on the unselected Tasks tab' {
        $button = Find-SmokeSidebarElement $ProcessId 'SidebarAgentProgressTabButton' -IncludeOffscreen
        $button -and $button.Current.Name -ceq '任务，未结束 1 项' -and
            $button.GetCurrentPattern([System.Windows.Automation.TogglePattern]::Pattern).Current.ToggleState -eq
                [System.Windows.Automation.ToggleState]::Off -and
            -not (Find-SmokeSidebarElement $ProcessId 'SidebarAgentProgressPanel')
    })
    Select-SmokeSidebarTasksTab $ProcessId
    [void](Wait-SmokeSidebarCondition 'the synthetic marker title in the inline Tasks page' {
        Find-SmokeSidebarElement $ProcessId $label -ByName
    })
    $childLabel = 'Sidebar CI child 6.2'
    Invoke-SmokeSidebarHelper $HelperPath $Variables @{
        Reporter=$reporter; Command=@{ Action='Start'; Id=[Guid]::NewGuid(); ParentId=$id; Sequence=1
            Category='Gateway'; Role='Frontend'; Stage='Working'; Label=$childLabel
            RequestedModelId='gpt-6.2-astra'; RequestedEffort='High' }
    } 0 'Applied' -Phase ChildStart
    # Switch only the fixture's app theme, preserving the runner's system choice.
    foreach ($choice in @(@{ Id='AppearanceThemeLight'; Value='light' }, @{ Id='AppearanceThemeDark'; Value='dark' })) {
        # The preceding opt-in may have scrolled the independent main Settings
        # window. Return its selector to view without re-toggling the Tasks tab.
        $appearanceTab = Find-SmokeSidebarElement $ProcessId 'SettingsAppearanceTab' -IncludeOffscreen
        if ($appearanceTab -and $appearanceTab.Current.IsOffscreen) {
            $anchor = $appearanceTab
            $walker = [System.Windows.Automation.TreeWalker]::RawViewWalker
            for ($depth = 0; $anchor -and $depth -lt 24; $depth++) {
                if ($anchor.Current.ProcessId -ne $ProcessId) { break }
                $pattern = $null
                if ($anchor.TryGetCurrentPattern([System.Windows.Automation.ScrollPattern]::Pattern, [ref]$pattern) -and
                    $pattern.Current.VerticallyScrollable) {
                    $pattern.SetScrollPercent([System.Windows.Automation.ScrollPattern]::NoScroll, 0.0)
                    break
                }
                $anchor = $walker.GetParent($anchor)
            }
        }
        [void](Wait-SmokeSidebarSettingsControl $ProcessId 'SettingsAppearanceTab')
        Select-SmokeSidebarItem $ProcessId 'SettingsAppearanceTab'
        Select-SmokeSidebarItem $ProcessId $choice.Id
        Assert-SmokeSidebarSetting $DatabasePath 'Appearance.Theme' $choice.Value
        [void](Wait-SmokeSidebarCondition "separate visible parent and child task rows in $($choice.Value)" {
            $parentRow = Find-SmokeSidebarElement $ProcessId $label -ByName
            $childRow = Find-SmokeSidebarElement $ProcessId $childLabel -ByName
            # This profile has no OAuth provider. An exact dispatch ID is visible
            # only with its unverified qualifier, never as an observed model.
            $dispatch = Find-SmokeSidebarElement $ProcessId 'gpt-6.2-astra（派单 ID，未核对目录） · High（派单）' -ByName
            if (-not $parentRow -or -not $childRow -or -not $dispatch) { return $false }
            $parentBounds = $parentRow.Current.BoundingRectangle
            $childBounds = $childRow.Current.BoundingRectangle
            return ($parentBounds.Height -gt 0 -and $childBounds.Height -gt 0 -and
                $parentBounds.Bottom -lt $childBounds.Top -and $parentBounds.Left -lt $childBounds.Left)
        })
    }
    [void](Wait-SmokeSidebarSettingsControl $ProcessId 'SettingsSidebarTab')
    Select-SmokeSidebarItem $ProcessId 'SettingsSidebarTab'
    Invoke-SmokeSidebarHelper $HelperPath $Variables @{ Reporter=$reporter; Command=@{ Action='Update'; Id=$id; Sequence=2; Stage='Checking' } } 0 'Applied' -Phase Update
    [void](Wait-SmokeSidebarCondition 'updated synthetic marker stage in Tasks' {
        # Local clock display varies; match only the fixed text preceding it.
        $ae = [System.Windows.Automation.AutomationElement]
        $processCondition = [System.Windows.Automation.PropertyCondition]::new($ae::ProcessIdProperty, $ProcessId)
        $scope = [System.Windows.Automation.TreeScope]
        foreach ($window in $ae::RootElement.FindAll($scope::Children, $processCondition)) {
            foreach ($node in $window.FindAll($scope::Descendants, $processCondition)) {
                if (-not $node.Current.IsOffscreen -and $node.Current.Name -like '网关 · 测试 · 验证中 · *') { return $true }
            }
        }
        return $false
    })
    Invoke-SmokeSidebarHelper $HelperPath $Variables @{ Reporter=$reporter; Command=@{ Action='Finish'; Id=$id; Sequence=3 } } 0 'Applied' -Phase Finish
    [void](Wait-SmokeSidebarCondition 'finished marker absent from page and badge' {
        $button = Find-SmokeSidebarElement $ProcessId 'SidebarAgentProgressTabButton' -IncludeOffscreen
        $button -and $button.Current.Name -ceq '任务' -and
        -not (Find-SmokeSidebarElement $ProcessId $label -ByName) -and
        -not (Find-SmokeSidebarElement $ProcessId $childLabel -ByName)
    })
    (Get-SmokeSidebarToggle $ProcessId $reportingId).Toggle()
    Assert-SmokeSidebarSetting $DatabasePath 'AgentProgress.LocalReportingEnabled' 'false'
    if ((Get-SmokeSidebarToggle $ProcessId $reportingId).Current.ToggleState -ne [System.Windows.Automation.ToggleState]::Off) {
        throw 'The reporting switch did not settle to Off after isolated opt-out.'
    }
    Invoke-SmokeSidebarHelper $HelperPath $Variables (@{ Reporter=$reporter; Command=@{ Action='Start'; Id=[Guid]::NewGuid(); Sequence=1; Category='Gateway'; Role='Test'; Stage='Working' } }) 3 'Unavailable' -Phase Disabled
    Write-Host 'Published sidebar: tested three setting selections, active-task tab hide/fallback, off-tab badge, and default-off synthetic marker start/update/finish.'
}
