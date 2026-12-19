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
    $seed = Get-Content -LiteralPath (Join-Path $PSScriptRoot 'Smoke-ProviderScrollbarFixture.sql') -Raw
    [void](Invoke-SmokeSqlite -DatabasePath $DatabasePath -Query $seed)
    Assert-SmokeProviderScrollbarFixtureRows -DatabasePath $DatabasePath -Phase 'before app launch'
}

function Assert-SmokeProviderScrollbarFixtureRows {
    param([string]$DatabasePath, [ValidateSet('before app launch', 'app ready')][string]$Phase)
    # Read back the exact disposable DB as used for second launch, including stored
    # types. Text "LegacySingle" is not the canonical INTEGER enum representation.
    $proof = Invoke-SmokeSqlite -DatabasePath $DatabasePath -Query @"
SELECT COUNT(*), COUNT(DISTINCT Id), MIN(Id), MAX(Id),
       SUM(CASE WHEN typeof(CredentialStrategy)='integer' AND CredentialStrategy=0
                  AND typeof(CredentialRevision)='integer' AND CredentialRevision=0
                  AND Kind='OpenAiCompatibleApiKey' AND Protocol='ChatCompletions'
                  AND Enabled=0 AND ProtectedApiKey='' AND BaseUrl='http://127.0.0.1:1/v1'
                THEN 1 ELSE 0 END)
FROM providers;
"@
    if ($proof -cne '40|40|scrollbar-fixture-01|scrollbar-fixture-40|40') {
        throw 'The exact disposable provider fixture is missing rows or has noncanonical storage.'
    }
    Write-Host "Verified 40 distinct disabled provider fixtures through the same isolated database ($Phase)."
}

function Assert-SmokeProviderScrollbarEdge {
    param([IntPtr]$WindowHandle, [int]$ProcessId)
    Add-Type -AssemblyName UIAutomationClient
    Add-Type -AssemblyName UIAutomationTypes
    Add-Type -TypeDefinition @"
using System;
using System.Runtime.InteropServices;
public static class ProviderScrollbarFixtureNative {
    [StructLayout(LayoutKind.Sequential)] public struct Point { public int X; public int Y; }
    [DllImport("user32.dll")] public static extern uint GetDpiForWindow(IntPtr hwnd);
    [DllImport("user32.dll")] static extern IntPtr WindowFromPoint(Point point);
    [DllImport("user32.dll")] static extern IntPtr GetAncestor(IntPtr hwnd, uint flags);
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint processId);
    [DllImport("user32.dll")] public static extern bool GetCursorPos(out Point point);
    [DllImport("user32.dll")] public static extern bool SetCursorPos(int x, int y);
    public static bool OwnsPoint(IntPtr root, uint pid, int x, int y) {
        var candidate = WindowFromPoint(new Point { X = x, Y = y });
        if (candidate == IntPtr.Zero || GetAncestor(candidate, 2) != root) return false;
        return GetWindowThreadProcessId(candidate, out uint owner) != 0 && owner == pid;
    }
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

    # Raw view retains WinUI template peers that may not be in the default
    # control view. Traverse only the window/list owned by this fixture PID.
    $walker = [System.Windows.Automation.TreeWalker]::RawViewWalker
    function Get-OwnedRawNodes($owner, [int]$maxNodes = 1000) {
        $pending = [Collections.Generic.Queue[System.Windows.Automation.AutomationElement]]::new()
        $child = $walker.GetFirstChild($owner)
        while ($child -and $pending.Count -lt $maxNodes) { $pending.Enqueue($child); $child = $walker.GetNextSibling($child) }
        $seen = 0
        while ($pending.Count -gt 0 -and $seen -lt $maxNodes) {
            $node = $pending.Dequeue()
            $seen++
            try {
                if ($node.Current.ProcessId -ne $ProcessId) { continue }
                $node
                $child = $walker.GetFirstChild($node)
                while ($child -and ($seen + $pending.Count) -lt $maxNodes) {
                    $pending.Enqueue($child)
                    $child = $walker.GetNextSibling($child)
                }
            } catch [System.Windows.Automation.ElementNotAvailableException] {}
        }
    }

    function Format-OwnedNode($node) {
        if ($null -eq $node) { return 'absent' }
        try {
            $b = $node.Current.BoundingRectangle
            return ('offscreen={0} x={1:F1} y={2:F1} w={3:F1} h={4:F1}' -f
                $node.Current.IsOffscreen,$b.X,$b.Y,$b.Width,$b.Height)
        } catch [System.Windows.Automation.ElementNotAvailableException] { return 'stale' }
    }

    $list = $null
    $bar = $null
    $titleAction = $null
    $sampleItem = $null
    $rawBarSummaries = @()
    $ownedListItemCount = 0
    $scrollState = 'unavailable'
    $hoverPoint = $null
    $cursorWasSaved = $false
    $previousCursor = [ProviderScrollbarFixtureNative+Point]::new()
    $deadline = [DateTime]::UtcNow.AddSeconds(20)
    try {
        do {
            $list = $root.FindFirst($tree, [System.Windows.Automation.PropertyCondition]::new($byId, 'ProviderList'))
            if (-not $list) { $list = Get-OwnedRawNodes $root | Where-Object { $_.Current.AutomationId -ceq 'ProviderList' } | Select-Object -First 1 }
            if ($list -and $list.Current.ProcessId -eq $ProcessId) {
                $children = @(Get-OwnedRawNodes $list 600)
                $scrollPattern = $null
                if ($list.TryGetCurrentPattern([System.Windows.Automation.ScrollPattern]::Pattern, [ref]$scrollPattern)) {
                    $scrollState = 'verticallyScrollable={0} verticalViewSize={1:F1} percent={2:F1}' -f
                        $scrollPattern.Current.VerticallyScrollable, $scrollPattern.Current.VerticalViewSize,
                        $scrollPattern.Current.VerticalScrollPercent
                }
                $titleAction = $children | Where-Object { $_.Current.AutomationId -ceq 'AddProviderButton' } | Select-Object -First 1
                if (-not $titleAction) {
                    $titleAction = $root.FindFirst($tree, [System.Windows.Automation.PropertyCondition]::new($byId, 'AddProviderButton'))
                    if ($titleAction -and $titleAction.Current.ProcessId -ne $ProcessId) { $titleAction = $null }
                }
                $sampleItem = $children | Where-Object {
                    $_.Current.AutomationId -ceq 'scrollbar-fixture-01' -or $_.Current.Name -ceq 'Scrollbar fixture 01'
                } | Select-Object -First 1
                $ownedListItemCount = @($children | Where-Object { $_.Current.ControlType -eq [System.Windows.Automation.ControlType]::ListItem }).Count
                $bars = @($children | Where-Object {
                    $_.Current.ControlType -eq [System.Windows.Automation.ControlType]::ScrollBar -or
                    $_.Current.AutomationId -ceq 'VerticalScrollBar'
                })
                $rawBarSummaries = @($bars | Select-Object -First 6 | ForEach-Object { Format-OwnedNode $_ })
                $bar = $null
                foreach ($candidate in $bars) {
                    $bounds = $candidate.Current.BoundingRectangle
                    if ($bounds.Height -gt 3 * $bounds.Width -and $bounds.Width -gt 0 -and -not $candidate.Current.IsOffscreen) {
                        $bar = $candidate
                        break
                    }
                }
                if ($bar -and $titleAction -and $sampleItem) { break }

                if ($sampleItem -and -not $hoverPoint) {
                    $viewport = $list.Current.BoundingRectangle
                    if (-not $viewport.IsEmpty -and $viewport.Width -ge 16 -and $viewport.Height -ge 30) {
                        # Hover reveals the transient WinUI scrollbar. The pointer is
                        # moved only if hit-testing proves this coordinate belongs to
                        # the exact native test HWND and PID, not another window.
                        $x = [int][Math]::Floor($viewport.Right - 4 * $scale)
                        $y = [int][Math]::Floor($viewport.Top + $viewport.Height / 2)
                        if ([ProviderScrollbarFixtureNative]::OwnsPoint($WindowHandle, [uint32]$ProcessId, $x, $y)) {
                            $cursorWasSaved = [ProviderScrollbarFixtureNative]::GetCursorPos([ref]$previousCursor)
                            if ($cursorWasSaved -and [ProviderScrollbarFixtureNative]::SetCursorPos($x, $y)) {
                                $hoverPoint = @{ X = $x; Y = $y }
                            }
                        }
                    }
                }
            }
            Start-Sleep -Milliseconds 200
        } while ([DateTime]::UtcNow -lt $deadline)
        Write-Host ("Owned provider raw UIA: list [{0}]; header [{1}]; fixture item [{2}]; vertical bar [{3}]; raw bars seen={4}; hover={5}; raw bounds: {6}; raw ListItem count={7}; native scroll [{8}]" -f
            (Format-OwnedNode $list),(Format-OwnedNode $titleAction),(Format-OwnedNode $sampleItem),(Format-OwnedNode $bar),
            $rawBarSummaries.Count,($null -ne $hoverPoint),($rawBarSummaries -join ' | '),$ownedListItemCount,$scrollState)
        if (-not $list -or -not $bar -or -not $titleAction -or -not $sampleItem) {
            throw 'The owned provider list, its native vertical scrollbar, header, and seeded item must expose UIA peers.'
        }

        $windowBounds = $root.Current.BoundingRectangle
        $listBounds = $list.Current.BoundingRectangle
        $barBounds = $bar.Current.BoundingRectangle
        $headerBounds = $titleAction.Current.BoundingRectangle
        $itemBounds = $sampleItem.Current.BoundingRectangle
        if ($itemBounds.IsEmpty -or $sampleItem.Current.IsOffscreen -or -not $listBounds.IntersectsWith($itemBounds)) {
            throw 'The exact first synthetic provider row is not visible inside its native list.'
        }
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
    } finally {
        if ($hoverPoint -and $cursorWasSaved) {
            $currentCursor = [ProviderScrollbarFixtureNative+Point]::new()
            if ([ProviderScrollbarFixtureNative]::GetCursorPos([ref]$currentCursor) -and
                $currentCursor.X -eq $hoverPoint.X -and $currentCursor.Y -eq $hoverPoint.Y) {
                [void][ProviderScrollbarFixtureNative]::SetCursorPos($previousCursor.X, $previousCursor.Y)
            }
        }
    }
}
