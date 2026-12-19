# Only sourced after Smoke-PublishedApp creates and migrates an isolated profile.
if ($env:GITHUB_ACTIONS -ne 'true' -or -not $env:RUNNER_TEMP -or -not $CheckProviderScrollbarEdge) {
    throw 'Provider scrollbar acceptance is only for the disposable hosted Windows startup smoke.'
}

function Add-SmokeProviderScrollbarRows {
    param([string]$DatabasePath)
    $state = Invoke-SmokeSqlite -DatabasePath $DatabasePath -Query @"
SELECT (SELECT COUNT(*) FROM providers)
    + (SELECT COUNT(*) FROM app_settings WHERE "Key" = 'Sync.WebDav.AutoSyncEnabled' AND lower("Value") = 'true');
"@
    if ($state -ne '0') { throw 'Provider fixture requires an empty isolated provider table and WebDAV automatic sync off.' }
    [void](Invoke-SmokeSqlite -DatabasePath $DatabasePath -Query @"
WITH RECURSIVE sequence(n) AS (VALUES(1) UNION ALL SELECT n+1 FROM sequence WHERE n<40)
INSERT INTO providers
   (Id, Name, BaseUrl, ProtectedApiKey, CredentialStrategy, CredentialRevision, Kind, Protocol,
    Enabled, TestConcurrency, TimeoutSeconds, SortOrder, CreatedAtUtc, UpdatedAtUtc)
SELECT printf('scrollbar-fixture-%02d',n), printf('Scrollbar fixture %02d',n), 'http://127.0.0.1:1/v1',
   '', 'LegacySingle', 0, 'OpenAiCompatibleApiKey', 'ChatCompletions', 0, 1, 5, n-100,
   datetime('now'), datetime('now') FROM sequence;
"@)
}

function Assert-SmokeProviderScrollbarEdge {
    param([IntPtr]$WindowHandle, [int]$ProcessId)
    Add-Type -AssemblyName UIAutomationClient
    Add-Type -AssemblyName UIAutomationTypes
    Add-Type -TypeDefinition @"
using System;
using System.Runtime.InteropServices;
public static class ProviderScrollbarFixtureNative {
    [DllImport("user32.dll")] public static extern uint GetDpiForWindow(IntPtr hwnd);
}
"@

    $type = [System.Windows.Automation.AutomationElement]
    $tree = [System.Windows.Automation.TreeScope]::Descendants
    $byId = $type::AutomationIdProperty
    $root = $type::FromHandle($WindowHandle)
    if ($null -eq $root -or $root.Current.ProcessId -ne $ProcessId) {
        throw 'This UI Automation target is not the owned smoke process.'
    }
    $dpi = [ProviderScrollbarFixtureNative]::GetDpiForWindow($WindowHandle)
    if ($dpi -eq 0) { throw 'Failed to determine the owned test window DPI.' }
    $scale = $dpi / 96.0
    $deadline = [DateTime]::UtcNow.AddSeconds(20)
    do {
        $nav = $root.FindFirst($tree, [System.Windows.Automation.PropertyCondition]::new($byId, 'NavItemProviders'))
        if ($nav) { break }
        Start-Sleep -Milliseconds 200
    } while ([DateTime]::UtcNow -lt $deadline)
    if (-not $nav) { throw 'The provider navigation entry did not appear.' }
    $nav.GetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern).Select()

    $list = $null
    $bar = $null
    $titleAction = $null
    $deadline = [DateTime]::UtcNow.AddSeconds(20)
    $barType = [System.Windows.Automation.PropertyCondition]::new(
        $type::ControlTypeProperty, [System.Windows.Automation.ControlType]::ScrollBar)
    do {
        $list = $root.FindFirst($tree, [System.Windows.Automation.PropertyCondition]::new($byId, 'ProviderList'))
        if ($list) {
            $titleAction = $list.FindFirst($tree, [System.Windows.Automation.PropertyCondition]::new($byId, 'AddProviderButton'))
            $bars = $list.FindAll($tree, $barType)
            foreach ($candidate in $bars) {
                $bounds = $candidate.Current.BoundingRectangle
                if ($bounds.Height -gt 3 * $bounds.Width -and $bounds.Width -gt 0 -and -not $candidate.Current.IsOffscreen) {
                    $bar = $candidate
                    break
                }
            }
            if ($bar -and $titleAction) { break }
        }
        Start-Sleep -Milliseconds 200
    } while ([DateTime]::UtcNow -lt $deadline)
    if (-not $list -or -not $bar -or -not $titleAction) {
        throw 'The owned provider list, its native vertical scrollbar, and header must expose measurable UIA bounds.'
    }

    $windowBounds = $root.Current.BoundingRectangle
    $listBounds = $list.Current.BoundingRectangle
    $barBounds = $bar.Current.BoundingRectangle
    $headerBounds = $titleAction.Current.BoundingRectangle
    if ($listBounds.IsEmpty -or $windowBounds.IsEmpty -or $headerBounds.IsEmpty -or $titleAction.Current.IsOffscreen) {
        throw 'Provider list geometry includes hidden or empty bounds.'
    }
    $windowGap = ($windowBounds.Right - $listBounds.Right) / $scale
    $scrollbarGap = ($listBounds.Right - $barBounds.Right) / $scale
    $headerGap = ($listBounds.Right - $headerBounds.Right) / $scale
    if ([Math]::Abs($windowGap) -gt 12 -or $scrollbarGap -lt -2 -or $scrollbarGap -gt 5 -or $headerGap -lt 12) {
        throw ("Provider geometry mismatch (DIP): window→list {0:F1}, list→scrollbar {1:F1}, list→header {2:F1}." -f $windowGap, $scrollbarGap, $headerGap)
    }

    $scroll = $list.GetCurrentPattern([System.Windows.Automation.ScrollPattern]::Pattern)
    if (-not $scroll.Current.VerticallyScrollable) { throw 'The seeded provider list is not vertically scrollable.' }
    $before = $scroll.Current.VerticalScrollPercent
    $scroll.Scroll([System.Windows.Automation.ScrollAmount]::NoAmount, [System.Windows.Automation.ScrollAmount]::LargeIncrement)
    $deadline = [DateTime]::UtcNow.AddSeconds(5)
    while ($scroll.Current.VerticalScrollPercent -le $before -and [DateTime]::UtcNow -lt $deadline) {
        Start-Sleep -Milliseconds 100
    }
    if ($scroll.Current.VerticalScrollPercent -le $before) { throw 'The provider list did not move with its native scroll pattern.' }
    Write-Host ("Owned provider list geometry in DIP ({0} DPI): window→list {1:F1}, list→scrollbar {2:F1}, content inset {3:F1}; native scrolling moved." -f $dpi, $windowGap, $scrollbarGap, $headerGap)
}
