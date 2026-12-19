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

function Assert-SmokeProviderViewportScroll {
    param([IntPtr]$WindowHandle, [int]$ProcessId)
    Add-Type -AssemblyName UIAutomationClient
    Add-Type -AssemblyName UIAutomationTypes
    Add-Type -TypeDefinition @"
using System;
using System.Runtime.InteropServices;
public static class ProviderViewportFixtureNative {
    [StructLayout(LayoutKind.Sequential)] public struct Rect { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)] public struct Point { public int X, Y; }
    [DllImport("user32.dll")] public static extern uint GetDpiForWindow(IntPtr hwnd);
    [DllImport("user32.dll")] static extern IntPtr SetThreadDpiAwarenessContext(IntPtr context);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool GetClientRect(IntPtr hwnd, out Rect rectangle);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool ClientToScreen(IntPtr hwnd, ref Point point);
    public static bool TryGetClientEdge(IntPtr hwnd, out Point edge) {
        // UIA rectangles are in physical screen pixels, independently of the
        // script process's own DPI awareness. Restore the calling thread context.
        edge = new Point();
        var previous = SetThreadDpiAwarenessContext(new IntPtr(-4)); // Per-monitor aware v2
        if (previous == IntPtr.Zero) return false;
        try {
            if (!GetClientRect(hwnd, out Rect client)) return false;
            edge.X = client.Right;
            edge.Y = client.Bottom;
            return ClientToScreen(hwnd, ref edge);
        } finally {
            SetThreadDpiAwarenessContext(previous);
        }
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
    function Find-OwnedDescendantById($owner, [string]$id) {
        $node = $owner.FindFirst($tree, [System.Windows.Automation.PropertyCondition]::new($byId, $id))
        if ($node -and $node.Current.ProcessId -eq $ProcessId) { return $node }
    }

    $dpi = [ProviderViewportFixtureNative]::GetDpiForWindow($WindowHandle)
    if ($dpi -eq 0) { throw 'Failed to determine the owned test window DPI.' }
    $scale = $dpi / 96.0
    $nav = $null
    $deadline = [DateTime]::UtcNow.AddSeconds(20)
    do {
        $nav = Find-OwnedDescendantById $root 'NavItemProviders'
        if ($nav) { break }
        Start-Sleep -Milliseconds 200
    } while ([DateTime]::UtcNow -lt $deadline)
    if (-not $nav) { throw 'The provider navigation entry did not appear.' }
    $nav.GetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern).Select()

    # The stock published application exposes the ListView's real ScrollPattern,
    # but its auto-hiding scrollbar template is not guaranteed to expose a UIA
    # peer. The workflow separately requires the isolated native geometry app.
    $walker = [System.Windows.Automation.TreeWalker]::RawViewWalker
    function Find-OwnedRawDescendant($owner, [string]$id, [string]$fallbackName) {
        $pending = [Collections.Generic.Queue[System.Windows.Automation.AutomationElement]]::new()
        $pending.Enqueue($owner)
        $seen = 0
        while ($pending.Count -gt 0 -and $seen -lt 600) {
            $node = $pending.Dequeue()
            $seen++
            try {
                if ($node.Current.ProcessId -ne $ProcessId) { continue }
                if ($node.Current.AutomationId -ceq $id -or
                    ($fallbackName -and $node.Current.Name -ceq $fallbackName)) { return $node }
                $child = $walker.GetFirstChild($node)
                while ($child -and ($seen + $pending.Count) -lt 600) {
                    $pending.Enqueue($child)
                    $child = $walker.GetNextSibling($child)
                }
            } catch [System.Windows.Automation.ElementNotAvailableException] {}
        }
    }

    $list = $null
    $titleAction = $null
    $sampleItem = $null
    $scroll = $null
    $deadline = [DateTime]::UtcNow.AddSeconds(20)
    do {
        $list = Find-OwnedDescendantById $root 'ProviderList'
        if (-not $list) { $list = Find-OwnedRawDescendant $root 'ProviderList' }
        if ($list) {
            $titleAction = Find-OwnedDescendantById $root 'AddProviderButton'
            if (-not $titleAction) { $titleAction = Find-OwnedRawDescendant $list 'AddProviderButton' }
            $sampleItem = Find-OwnedRawDescendant $list 'scrollbar-fixture-01' 'Scrollbar fixture 01'
            $pattern = $null
            if ($titleAction -and -not $titleAction.Current.IsOffscreen -and
                $sampleItem -and -not $sampleItem.Current.IsOffscreen -and
                $list.TryGetCurrentPattern([System.Windows.Automation.ScrollPattern]::Pattern, [ref]$pattern) -and
                $pattern.Current.VerticallyScrollable) {
                $scroll = $pattern
                break
            }
        }
        Start-Sleep -Milliseconds 200
    } while ([DateTime]::UtcNow -lt $deadline)
    if (-not $scroll) { throw 'The published app did not expose the owned, seeded provider viewport and native ScrollPattern.' }

    $listBounds = $list.Current.BoundingRectangle
    $headerBounds = $titleAction.Current.BoundingRectangle
    $itemBounds = $sampleItem.Current.BoundingRectangle
    if ($listBounds.IsEmpty -or $headerBounds.IsEmpty -or $titleAction.Current.IsOffscreen -or
        $itemBounds.IsEmpty -or $sampleItem.Current.IsOffscreen -or -not $listBounds.IntersectsWith($itemBounds)) {
        throw 'The exact first synthetic provider row and its header are not visible in the published app.'
    }

    $edge = [ProviderViewportFixtureNative+Point]::new()
    if (-not [ProviderViewportFixtureNative]::TryGetClientEdge($WindowHandle, [ref]$edge)) {
        throw 'Failed to resolve the owned published application client edge.'
    }
    $windowGap = ($edge.X - $listBounds.Right) / $scale
    $bottomGap = ($edge.Y - $listBounds.Bottom) / $scale
    $headerGap = ($listBounds.Right - $headerBounds.Right) / $scale
    if ([Math]::Abs($windowGap) -gt 3 -or [Math]::Abs($bottomGap) -gt 3 -or $headerGap -lt 12) {
        throw ("Published provider viewport geometry mismatch in DIP: client right gap={0:F1}, client bottom gap={1:F1}, header inset={2:F1}." -f $windowGap, $bottomGap, $headerGap)
    }

    $before = $scroll.Current.VerticalScrollPercent
    $scroll.Scroll([System.Windows.Automation.ScrollAmount]::NoAmount, [System.Windows.Automation.ScrollAmount]::LargeIncrement)
    $deadline = [DateTime]::UtcNow.AddSeconds(5)
    while ($scroll.Current.VerticalScrollPercent -le $before -and [DateTime]::UtcNow -lt $deadline) {
        Start-Sleep -Milliseconds 100
    }
    if ($scroll.Current.VerticalScrollPercent -le $before) { throw 'The published list did not move via native ScrollPattern.' }

    $scroll.SetScrollPercent([System.Windows.Automation.ScrollPattern]::NoScroll, 100)
    $deadline = [DateTime]::UtcNow.AddSeconds(5)
    while ($scroll.Current.VerticalScrollPercent -lt 99.5 -and [DateTime]::UtcNow -lt $deadline) {
        Start-Sleep -Milliseconds 100
    }
    if ($scroll.Current.VerticalScrollPercent -lt 99.5) { throw 'The published list could not scroll to the bottom.' }
    Write-Host ("Published app: exact fixture visible; right={0:F1} DIP and bottom={1:F1} DIP client gaps, header inset={2:F1} DIP; native scroll moved and reached the bottom." -f $windowGap, $bottomGap, $headerGap)
}
