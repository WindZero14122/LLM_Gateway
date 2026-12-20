# Only sourced by Smoke-PublishedApp after it initializes its isolated profile.
if ($env:GITHUB_ACTIONS -ne 'true' -or -not $env:RUNNER_TEMP -or -not $CheckProviderEditing) {
    throw 'Provider editing acceptance is only for the disposable hosted Windows startup smoke.'
}

function Wait-ProviderEditingSmoke {
    param([scriptblock]$GetResult, [string]$Description, [int]$Seconds = 20)
    $until = [DateTime]::UtcNow.AddSeconds($Seconds)
    do {
        try {
            $result = & $GetResult
            if ($result) { return $result }
        } catch [System.Windows.Automation.ElementNotAvailableException] {
            # WinUI can recreate list peers after save or filtering.
        }
        Start-Sleep -Milliseconds 200
    } until ([DateTime]::UtcNow -ge $until)
    throw "Provider editing UI did not verify: $Description."
}

function Add-SmokeProviderEditingFixture {
    param([string]$DatabasePath)
    $readiness = Invoke-SmokeSqlite -DatabasePath $DatabasePath -Query @'
SELECT (SELECT COUNT(*) FROM providers) + (SELECT COUNT(*) FROM provider_models)
    + (SELECT COUNT(*) FROM app_settings WHERE "Key" = 'Sync.WebDav.AutoSyncEnabled' AND lower("Value") = 'true');
'@
    if ($readiness -cne '0') { throw 'Provider editing requires an empty provider catalog and WebDAV automatic sync off.' }
    [void](Invoke-SmokeSqlite -DatabasePath $DatabasePath -Query @'
INSERT INTO providers
    (Id, Name, BaseUrl, ProtectedApiKey, Kind, Protocol, Enabled, TestConcurrency, TimeoutSeconds, SortOrder, CreatedAtUtc, UpdatedAtUtc)
VALUES
    ('provider-systemone-fixture','CI Legacy System One','https://ws-test.cn-beijing.maas.aliyuncs.com/compatible-mode/v1/systemone',
     '', 'OpenAiCompatibleApiKey', 'SystemOne', 0, 1, 5, -100, datetime('now'), datetime('now'));
'@)
}

function Assert-SmokeProviderEditing {
    param([IntPtr]$WindowHandle, [int]$ProcessId, [string]$DatabasePath, [string]$SmokeRoot)

    Assert-PathIsChildOf -Root $startupSmokeRoot -Candidate $SmokeRoot -Description 'Hosted provider editing root'
    Assert-PathIsChildOf -Root $SmokeRoot -Candidate $DatabasePath -Description 'Hosted provider editing database'
    if ([IO.Path]::GetFileName($SmokeRoot) -notmatch '^startup-\d+-[0-9a-f]{32}$') {
        throw 'Provider editing requires the generated isolated startup directory.'
    }
    $fixtureReadiness = Invoke-SmokeSqlite -DatabasePath $DatabasePath -Query @'
SELECT (SELECT COUNT(*) FROM providers), (SELECT COUNT(*) FROM provider_models),
       (SELECT COUNT(*) FROM providers WHERE Id='provider-systemone-fixture' AND Protocol='SystemOne' AND Enabled=0 AND ProtectedApiKey=''),
       (SELECT COUNT(*) FROM app_settings WHERE "Key" = 'Sync.WebDav.AutoSyncEnabled' AND lower("Value") = 'true');
'@
    if ($fixtureReadiness -cne '1|0|1|0') { throw 'Provider editing requires exactly its own disabled legacy row and no other provider or WebDAV sync.' }

    Add-Type -AssemblyName UIAutomationClient
    Add-Type -AssemblyName UIAutomationTypes
    Add-Type -AssemblyName System.Windows.Forms
    Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
public static class ProviderEditingSmokeNative {
    [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr handle);
    [DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr handle, out uint processId);
    [StructLayout(LayoutKind.Sequential)] public struct Point { public int X, Y; }
    [DllImport("user32.dll")] static extern IntPtr SetThreadDpiAwarenessContext(IntPtr context);
    [DllImport("user32.dll")] static extern IntPtr WindowFromPoint(Point point);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool SetCursorPos(int x, int y);
    [DllImport("user32.dll")] static extern void mouse_event(uint flags, uint x, uint y, uint data, UIntPtr extra);
    public static bool ClickOwnedPoint(int x, int y, uint owner) {
        // UIA uses physical screen coordinates. Resolve the target under the
        // same DPI context before injecting a click into the hosted desktop.
        var previous = SetThreadDpiAwarenessContext(new IntPtr(-4));
        if (previous == IntPtr.Zero) return false;
        try {
            var point = new Point { X = x, Y = y };
            var foregroundWindow = GetForegroundWindow();
            var hitWindow = WindowFromPoint(point);
            if (GetWindowThreadProcessId(foregroundWindow, out uint foreground) == 0 ||
                foreground != owner ||
                GetWindowThreadProcessId(hitWindow, out uint hit) == 0 ||
                hit != owner ||
                !SetCursorPos(x, y) ||
                GetForegroundWindow() != foregroundWindow ||
                WindowFromPoint(point) != hitWindow) return false;
            mouse_event(0x0002, 0, 0, 0, UIntPtr.Zero);
            mouse_event(0x0004, 0, 0, 0, UIntPtr.Zero);
            return true;
        } finally {
            SetThreadDpiAwarenessContext(previous);
        }
    }
}
'@

    $elementType = [System.Windows.Automation.AutomationElement]
    $root = $elementType::FromHandle($WindowHandle)
    if (-not $root -or $root.Current.ProcessId -ne $ProcessId) {
        throw 'Provider UI Automation target is not the owned startup smoke process.'
    }
    $descendants = [System.Windows.Automation.TreeScope]::Descendants
    $byId = $elementType::AutomationIdProperty
    $byName = $elementType::NameProperty
    $raw = [System.Windows.Automation.TreeWalker]::RawViewWalker

    function Find-OwnedProviderControl($owner, $property, [string]$value, [switch]$Visible) {
        $match = [System.Windows.Automation.PropertyCondition]::new($property, $value)
        foreach ($node in $owner.FindAll($descendants, $match)) {
            if ($node.Current.ProcessId -eq $ProcessId -and (-not $Visible -or -not $node.Current.IsOffscreen)) {
                return $node
            }
        }
    }

    function Require-OwnedProviderControl([string]$id, [switch]$Visible) {
        Wait-ProviderEditingSmoke { Find-OwnedProviderControl $root $byId $id -Visible:$Visible } $id
    }

    function Find-OwnedListItem($owner, $property, [string]$value, [switch]$Visible) {
        $node = Find-OwnedProviderControl $owner $property $value -Visible:$Visible
        while ($node -and $node.Current.ProcessId -eq $ProcessId) {
            if ($node.Current.ControlType -eq [System.Windows.Automation.ControlType]::ListItem) { return $node }
            if ($node.Equals($owner)) { return }
            $node = $raw.GetParent($node)
        }
    }

    function Invoke-OwnedProviderControl($control) {
        if ($control.Current.ProcessId -ne $ProcessId -or -not $control.Current.IsEnabled) {
            throw 'Refusing to invoke a disabled or foreign control.'
        }
        $control.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
    }

    function Send-OwnedProviderKey($control, [string]$keys) {
        if ($control.Current.ProcessId -ne $ProcessId -or $control.Current.IsOffscreen) {
            throw 'Keyboard input requires a visible, owned provider editing control.'
        }
        [void][ProviderEditingSmokeNative]::SetForegroundWindow($WindowHandle)
        $control.SetFocus()
        $active = Test-OwnedProviderForeground $control
        if (-not $active) { throw 'The OS did not give focus to the owned hosted app.' }
        [System.Windows.Forms.SendKeys]::SendWait($keys)
    }

    function Test-OwnedProviderForeground($target) {
        $focused = $elementType::FocusedElement
        $foregroundPid = [uint32]0
        [void][ProviderEditingSmokeNative]::GetWindowThreadProcessId(
            [ProviderEditingSmokeNative]::GetForegroundWindow(), [ref]$foregroundPid)
        if ($foregroundPid -ne $ProcessId) { return $false }
        while ($focused -and $focused.Current.ProcessId -eq $ProcessId) {
            if ($focused.Equals($target)) { return $true }
            $focused = $raw.GetParent($focused)
        }
        return $false
    }

    function Click-OwnedProviderModelRow($item) {
        if ($item.Current.ProcessId -ne $ProcessId -or $item.Current.IsOffscreen -or -not $item.Current.IsEnabled) {
            throw 'Only the exact visible owned model row can receive a pointer click.'
        }
        [void][ProviderEditingSmokeNative]::SetForegroundWindow($WindowHandle)
        $point = [System.Windows.Point]::new(0.0, 0.0)
        if (-not $item.TryGetClickablePoint([ref]$point)) {
            $bounds = $item.Current.BoundingRectangle
            if ($bounds.IsEmpty) { throw 'The synthetic model row has no clickable bounds.' }
            $point = [System.Windows.Point]::new($bounds.X + $bounds.Width / 2, $bounds.Y + $bounds.Height / 2)
        }
        $x = [int][Math]::Round($point.X)
        $y = [int][Math]::Round($point.Y)
        $hit = $elementType::FromPoint([System.Windows.Point]::new($x, $y))
        while ($hit -and $hit.Current.ProcessId -eq $ProcessId) {
            if ($hit.Equals($item)) {
                if (-not [ProviderEditingSmokeNative]::ClickOwnedPoint($x, $y, [uint32]$ProcessId)) {
                    throw 'The Windows hit test or foreground check refused the model-row click.'
                }
                return
            }
            $hit = $raw.GetParent($hit)
        }
        throw 'The candidate click did not hit the exact intended model row in the hosted process.'
    }

    function Select-OwnedProviderModelRow($item) {
        if ($item.Current.ProcessId -ne $ProcessId -or $item.Current.IsOffscreen -or -not $item.Current.IsEnabled) {
            throw 'Only the exact visible owned model row can receive a selection gesture.'
        }
        [void][ProviderEditingSmokeNative]::SetForegroundWindow($WindowHandle)
        $focusRequested = $false
        try {
            $item.SetFocus()
            $focusRequested = $true
        } catch [System.Management.Automation.MethodInvocationException] {
            Write-Host 'The hosted model peer did not accept focus; checking the guarded pointer route.'
        }
        if ($focusRequested) {
            $focusDeadline = [DateTime]::UtcNow.AddSeconds(3)
            do {
                if (Test-OwnedProviderForeground $item) {
                    # A literal space is the standard WinUI ListView keyboard
                    # toggle in Multiple selection mode. Never retry a sent key
                    # or switch to clicking if the selection assertion fails.
                    [System.Windows.Forms.SendKeys]::SendWait(' ')
                    Write-Host 'Sent Space to the exact focused synthetic model row.'
                    return
                }
                Start-Sleep -Milliseconds 100
            } until ([DateTime]::UtcNow -ge $focusDeadline)
        }
        # No keyboard input was sent when focus could not be verified. The
        # pointer route still requires exact UIA hit + same process and HWND.
        Click-OwnedProviderModelRow $item
    }

    function Confirm-ProviderModelSelectionCount([int]$count, [string]$description) {
        # The filter status announces total selections, including currently hidden rows.
        [void](Wait-ProviderEditingSmoke {
            $status = Find-OwnedProviderControl $root $byId 'ProviderModelImportFilterStatus' -Visible
            $status -and $status.Current.Name -cmatch "(?<!\d)$count\D+$"
        } $description)
    }

    function Set-OwnedProviderText([string]$id, [string]$value) {
        $control = Require-OwnedProviderControl $id -Visible
        $pattern = $control.GetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern)
        $pattern.SetValue($value)
        if ($pattern.Current.Value -cne $value) { throw "The hosted UI did not accept text in $id." }
    }

    function Set-OwnedSyntheticProviderKey([string]$value) {
        if ($value -cnotin @('ci-synthetic-fixture-only', 'ci-invalid key')) { throw 'Only the fixed synthetic key fixtures may be entered.' }
        $password = Require-OwnedProviderControl 'ProviderAddApiKeyBox' -Visible
        # Do not read a PasswordBox's value through UI Automation.
        $passwordPattern = $null
        $passwordSet = $false
        if ($password.TryGetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern, [ref]$passwordPattern)) {
            try {
                $passwordPattern.SetValue($value)
                $passwordSet = $true
            } catch [System.InvalidOperationException] {}
        }
        if (-not $passwordSet) { Send-OwnedProviderKey $password ('^a' + $value) }
    }

    function Select-OwnedProviderTemplate([string]$name) {
        if ($name -cne 'OpenCode Zen') { throw 'Only the known built-in smoke template may be selected.' }
        $combo = Require-OwnedProviderControl 'ProviderAddType' -Visible
        $drop = $combo.GetCurrentPattern([System.Windows.Automation.ExpandCollapsePattern]::Pattern)
        $drop.Expand()
        $option = Wait-ProviderEditingSmoke {
            $node = Find-OwnedProviderControl $combo $byName $name -Visible
            if (-not $node) { $node = Find-OwnedProviderControl $root $byName $name -Visible }
            while ($node -and $node.Current.ProcessId -eq $ProcessId -and -not $node.Equals($combo)) {
                $selected = $null
                if ($node.TryGetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern, [ref]$selected)) { return $node }
                $node = $raw.GetParent($node)
            }
        } "the synthetic add dialog's exact $name template"
        $option.GetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern).Select()
        if ($drop.Current.ExpandCollapseState -eq [System.Windows.Automation.ExpandCollapseState]::Expanded) { $drop.Collapse() }
        [void](Wait-ProviderEditingSmoke {
            -not (Find-OwnedProviderControl $root $byId 'ProviderAddUrlBox' -Visible)
        } 'choosing the template hid the custom upstream URL')
    }

    function Open-ProviderEditingRow([string]$providerId) {
        $list = Require-OwnedProviderControl 'ProviderList' -Visible
        $item = Wait-ProviderEditingSmoke {
            Find-OwnedListItem $list $byId $providerId -Visible
        } 'exact synthetic provider card'
        $invoke = $null
        if ($item.TryGetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern, [ref]$invoke)) {
            Invoke-OwnedProviderControl $item
        } else {
            # Native ListView keyboard activation follows the same route the user can use.
            $item.GetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern).Select()
            Send-OwnedProviderKey $item '{ENTER}'
        }
        return (Require-OwnedProviderControl 'DetailNameBox' -Visible)
    }

    $providerName = 'CI Provider Editing Fixture'
    $renamedProvider = 'CI Renamed Provider'
    $fixtureKey = 'ci-synthetic-fixture-only'
    $portFile = Join-Path $SmokeRoot 'model-fixture-port.txt'
    Assert-PathIsChildOf -Root $SmokeRoot -Candidate $portFile -Description 'Synthetic catalog port receipt'
    if (Test-Path -LiteralPath $portFile) { throw 'Synthetic catalog port receipt already exists.' }

    # The only upstream is a new loopback fixture. It knows no accounts and can
    # return only two synthetic model IDs, never a completion or a redirect.
    $python = (Get-Command python.exe -CommandType Application -ErrorAction Stop | Select-Object -First 1).Source
    $start = [System.Diagnostics.ProcessStartInfo]::new($python)
    $start.UseShellExecute = $false
    $start.CreateNoWindow = $true
    $start.WorkingDirectory = $SmokeRoot
    $start.ArgumentList.Add('-I')
    $start.ArgumentList.Add('-c')
    $start.ArgumentList.Add(@'
import http.server, json, pathlib, sys

class Fixture(http.server.BaseHTTPRequestHandler):
    def log_message(self, *_args):
        pass

    def do_GET(self):
        if self.path != "/v1/models" or self.headers.get("Authorization") != "Bearer ci-synthetic-fixture-only":
            self.send_error(404)
            return
        payload = json.dumps({"data": [{"id": "SmokeAlphaModel"}, {"id": "SmokeBetaModel"}]}).encode("ascii")
        self.send_response(200)
        self.send_header("Content-Type", "application/json")
        self.send_header("Content-Length", str(len(payload)))
        self.end_headers()
        self.wfile.write(payload)

with http.server.ThreadingHTTPServer(("127.0.0.1", 0), Fixture) as server:
    pathlib.Path(sys.argv[1]).write_text(str(server.server_port), encoding="ascii")
    server.serve_forever()
'@)
    $start.ArgumentList.Add($portFile)

    $fixture = [System.Diagnostics.Process]::Start($start)
    if (-not $fixture) { throw 'The synthetic model-list fixture did not start.' }
    try {
        $port = Wait-ProviderEditingSmoke {
            $fixture.Refresh()
            if ($fixture.HasExited) { throw 'The synthetic model-list fixture exited early.' }
            if (Test-Path -LiteralPath $portFile -PathType Leaf) {
                $parsed = 0
                if ([int]::TryParse([IO.File]::ReadAllText($portFile), [ref]$parsed) -and $parsed -ge 1 -and $parsed -le 65535) { $parsed }
            }
        } 'loopback model-list fixture startup'
        $endpoint = "http://127.0.0.1:$port/v1"

        $nav = Require-OwnedProviderControl 'NavItemProviders' -Visible
        $nav.GetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern).Select()
        [void](Open-ProviderEditingRow 'provider-systemone-fixture')
        $legacy = Require-OwnedProviderControl 'DetailSystemOneProtocol' -Visible
        $legacyValue = $legacy.GetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern).Current
        if (-not $legacyValue.IsReadOnly -or $legacyValue.Value -cne 'System One' -or
            (Find-OwnedProviderControl $root $byId 'DetailProtocolBox' -Visible)) {
            throw 'The existing legacy protocol was not shown read-only or still exposed a protocol dropdown.'
        }
        Invoke-OwnedProviderControl (Require-OwnedProviderControl 'ProviderDetailBackButton' -Visible)
        Write-Host 'Provider editing: the existing disabled System One fixture opens with a read-only protocol.'
        Invoke-OwnedProviderControl (Require-OwnedProviderControl 'AddProviderButton' -Visible)
        Set-OwnedProviderText 'ProviderAddNameBox' $providerName
        Set-OwnedProviderText 'ProviderAddUrlBox' $endpoint
        Set-OwnedSyntheticProviderKey $fixtureKey
        Invoke-OwnedProviderControl (Require-OwnedProviderControl 'PrimaryButton' -Visible)

        $providerId = Wait-ProviderEditingSmoke {
            $stored = Invoke-SmokeSqlite -DatabasePath $DatabasePath -Query @"
SELECT Id FROM providers WHERE Name='$providerName' AND BaseUrl='$endpoint'
    AND Kind='OpenAiCompatibleApiKey' AND Protocol='ChatCompletions'
    AND Enabled=1 AND length(ProtectedApiKey)>0 AND length(PrimaryCredentialId)>0;
"@
            if ($stored -cmatch '^provider-[0-9a-f]{32}$') { $stored }
        } 'one synthetic provider added through the real dialog'
        Write-Host 'Provider editing: synthetic loopback supplier added through the published application.'

        $name = Open-ProviderEditingRow $providerId
        $edit = $name.GetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern)
        if ($edit.Current.Value -cne $providerName) { throw 'The first provider detail did not load the added row.' }
        $edit.SetValue($renamedProvider)
        $toggle = Require-OwnedProviderControl 'BasaltSupplierEnabled'
        $switch = $toggle.GetCurrentPattern([System.Windows.Automation.TogglePattern]::Pattern)
        if ($switch.Current.ToggleState -ne [System.Windows.Automation.ToggleState]::On) {
            throw 'The synthetic provider was not initially enabled.'
        }
        $switch.Toggle()

        [void](Wait-ProviderEditingSmoke {
            (Invoke-SmokeSqlite -DatabasePath $DatabasePath -Query @"
SELECT COUNT(*) FROM providers WHERE Id='$providerId' AND Name='$renamedProvider'
    AND BaseUrl='$endpoint' AND Enabled=0 AND length(ProtectedApiKey)>0;
"@) -ceq '1'
        } 'the immediate rename and enable switch auto-saved without leaving the editor')

        Invoke-OwnedProviderControl (Require-OwnedProviderControl 'ProviderDetailBackButton' -Visible)
        $name = Open-ProviderEditingRow $providerId
        $read = $name.GetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern)
        $toggle = Require-OwnedProviderControl 'BasaltSupplierEnabled'
        $switch = $toggle.GetCurrentPattern([System.Windows.Automation.TogglePattern]::Pattern)
        if ($read.Current.Value -cne $renamedProvider -or $switch.Current.ToggleState -ne [System.Windows.Automation.ToggleState]::Off) {
            throw 'Reopening the provider did not show both auto-saved values.'
        }
        Write-Host 'Provider editing: first-open edits auto-saved to SQLite before leaving, then reloaded in the original detail page.'

        $switch.Toggle()
        [void](Wait-ProviderEditingSmoke {
            (Invoke-SmokeSqlite -DatabasePath $DatabasePath -Query "SELECT Enabled FROM providers WHERE Id='$providerId';") -ceq '1'
        } 'synthetic provider re-enabled for the loopback catalog')
        Invoke-OwnedProviderControl (Require-OwnedProviderControl 'AddProviderModelButton')
        $list = Require-OwnedProviderControl 'ProviderModelImportList'
        $alpha = Wait-ProviderEditingSmoke {
            Find-OwnedListItem $list $byName 'SmokeAlphaModel' -Visible
        } 'initial model list from the loopback fixture'
        # Drive WinUI's ordinary selection interaction; the automation peer
        # returned an HRESULT for AddToSelection in Multiple selection mode.
        Confirm-ProviderModelSelectionCount 0 'no models were picked before the first gesture'
        Select-OwnedProviderModelRow $alpha
        Confirm-ProviderModelSelectionCount 1 'the real input selected Alpha'
        Set-OwnedProviderText 'ProviderModelImportSearchInput' 'BETA'
        $beta = Wait-ProviderEditingSmoke {
            $item = Find-OwnedListItem $list $byName 'SmokeBetaModel' -Visible
            if ($item -and -not (Find-OwnedListItem $list $byName 'SmokeAlphaModel' -Visible)) { $item }
        } 'case-insensitive live filter hid Alpha and retained Beta without Enter'
        Confirm-ProviderModelSelectionCount 1 'the Alpha selection survived being filtered out'
        if (Find-OwnedProviderControl $root $byId 'ProviderModelImportManualInput') {
            throw 'The old second model input is still present.'
        }
        # The partial search term demonstrates filtering only. Enter stages full IDs.
        Set-OwnedProviderText 'ProviderModelImportSearchInput' 'SMOKEBETAMODEL'
        Send-OwnedProviderKey (Require-OwnedProviderControl 'ProviderModelImportSearchInput' -Visible) '{ENTER}'
        Confirm-ProviderModelSelectionCount 2 'Enter staged the exact original Beta ID and kept the hidden Alpha'
        [void](Wait-ProviderEditingSmoke {
            $known = Find-OwnedListItem $list $byName 'SmokeBetaModel' -Visible
            $known -and
                $known.GetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern).Current.IsSelected -and
                -not (Find-OwnedListItem $list $byName 'BETA' -Visible)
        } 'the canonical discovery row is selected and no partial-filter alias was added')
        Set-OwnedProviderText 'ProviderModelImportSearchInput' ' SmokeManualModel, SmokeManualModel, smokebetamodel '
        $entryField = Require-OwnedProviderControl 'ProviderModelImportSearchInput' -Visible
        Send-OwnedProviderKey $entryField '{ENTER}'
        Confirm-ProviderModelSelectionCount 3 'CSV Enter staged one new manual row and did not duplicate an existing selection'
        [void](Wait-ProviderEditingSmoke {
            $peer = Find-OwnedProviderControl $root $byId 'ProviderModelImportSearchInput' -Visible
            $peer -and (Test-OwnedProviderForeground $peer) -and
                $peer.GetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern).Current.Value -ceq ''
        } 'the single input stayed focused and cleared after Enter')
        [void](Wait-ProviderEditingSmoke {
            Find-OwnedListItem $list $byName 'SmokeManualModel' -Visible
        } 'the staged manual row is visible before saving')
        if ((Invoke-SmokeSqlite -DatabasePath $DatabasePath -Query "SELECT COUNT(*) FROM provider_models WHERE ProviderId='$providerId';") -cne '0') {
            throw 'Enter unexpectedly saved models or closed the dialog.'
        }

        Set-OwnedProviderText 'ProviderModelImportSearchInput' 'SmokeOnlyTypedModel'
        Confirm-ProviderModelSelectionCount 3 'an unmatched unsubmitted filter did not stage anything'
        Invoke-OwnedProviderControl (Require-OwnedProviderControl 'PrimaryButton' -Visible)
        [void](Wait-ProviderEditingSmoke {
            (Invoke-SmokeSqlite -DatabasePath $DatabasePath -Query @"
SELECT UpstreamModelId FROM provider_models WHERE ProviderId='$providerId' ORDER BY UpstreamModelId COLLATE BINARY;
"@) -ceq ('SmokeAlphaModel' + [char]10 + 'SmokeBetaModel' + [char]10 + 'SmokeManualModel')
        } 'primary import saved exactly the hidden selection and staged rows, not the typed filter')
        Write-Host 'Provider editing: typing only filtered; Enter staged original and manual IDs, and explicit import saved exactly three models.'

        Invoke-OwnedProviderControl (Require-OwnedProviderControl 'AddProviderModelButton')
        Set-OwnedProviderText 'ProviderModelImportSearchInput' 'SmokeCanceledModel'
        Send-OwnedProviderKey (Require-OwnedProviderControl 'ProviderModelImportSearchInput' -Visible) '{ENTER}'
        Confirm-ProviderModelSelectionCount 1 'Enter staged a new model in the separate cancel case'
        Invoke-OwnedProviderControl (Require-OwnedProviderControl 'CloseButton' -Visible)
        [void](Wait-ProviderEditingSmoke {
            -not (Find-OwnedProviderControl $root $byId 'ProviderModelImportSearchInput' -Visible)
        } 'Cancel closed the model input dialog')
        if ((Invoke-SmokeSqlite -DatabasePath $DatabasePath -Query "SELECT COUNT(*) FROM provider_models WHERE ProviderId='$providerId' AND UpstreamModelId='SmokeCanceledModel';") -cne '0') {
            throw 'Cancel unexpectedly saved the staged manual model.'
        }

        # Delete only the exact synthetic provider proven above. Require the
        # confirmation to name it and test both cancellation and confirmation.
        $detail = Require-OwnedProviderControl 'DetailNameBox' -Visible
        if ($detail.GetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern).Current.Value -cne $renamedProvider) {
            throw 'Refusing deletion outside the exact synthetic provider detail.'
        }
        $confirmationName = '删除供应商「CI Renamed Provider」？'
        Invoke-OwnedProviderControl (Require-OwnedProviderControl 'ProviderDetailDeleteButton')
        [void](Wait-ProviderEditingSmoke { Find-OwnedProviderControl $root $byName $confirmationName -Visible } 'delete confirmation for this synthetic provider')
        Invoke-OwnedProviderControl (Require-OwnedProviderControl 'CloseButton' -Visible)
        [void](Wait-ProviderEditingSmoke { -not (Find-OwnedProviderControl $root $byName $confirmationName -Visible) } 'cancellation closed the delete confirmation')
        if ((Invoke-SmokeSqlite -DatabasePath $DatabasePath -Query @"
SELECT (SELECT COUNT(*) FROM providers WHERE Id='$providerId'),
       (SELECT COUNT(*) FROM provider_models WHERE ProviderId='$providerId');
"@) -cne '1|3') { throw 'Canceling provider deletion changed the synthetic provider or its models.' }
        Invoke-OwnedProviderControl (Require-OwnedProviderControl 'ProviderDetailDeleteButton')
        [void](Wait-ProviderEditingSmoke { Find-OwnedProviderControl $root $byName $confirmationName -Visible } 'second delete confirmation for this synthetic provider')
        Invoke-OwnedProviderControl (Require-OwnedProviderControl 'PrimaryButton' -Visible)
        [void](Wait-ProviderEditingSmoke {
            (Invoke-SmokeSqlite -DatabasePath $DatabasePath -Query @"
SELECT (SELECT COUNT(*) FROM providers WHERE Id='$providerId'),
       (SELECT COUNT(*) FROM provider_models WHERE ProviderId='$providerId'),
       (SELECT COUNT(*) FROM providers WHERE Id='provider-systemone-fixture' AND Protocol='SystemOne' AND Enabled=0 AND ProtectedApiKey='');
"@) -ceq '0|0|1'
        } 'confirmed deletion removed just the synthetic provider and its models, leaving legacy intact')
        Write-Host 'Provider editing: cancel preserved all three imported models; confirm removed only the named synthetic provider and its models.'

        # OpenCode template addition is a local configuration operation. No test,
        # model sync, or provider HTTP call is triggered for this template.
        Invoke-OwnedProviderControl (Require-OwnedProviderControl 'AddProviderButton' -Visible)
        Select-OwnedProviderTemplate 'OpenCode Zen'
        Set-OwnedProviderText 'ProviderAddNameBox' 'CI OpenCode Template'
        Set-OwnedSyntheticProviderKey 'ci-invalid key'
        Invoke-OwnedProviderControl (Require-OwnedProviderControl 'PrimaryButton' -Visible)
        [void](Wait-ProviderEditingSmoke {
            $hint = Find-OwnedProviderControl $root $byId 'ProviderAddStatus' -Visible
            $hint -and $hint.Current.Name -match 'OpenCode API Key'
        } 'OpenCode template rejected the synthetic whitespace key')
        if ((Invoke-SmokeSqlite -DatabasePath $DatabasePath -Query "SELECT COUNT(*) FROM providers WHERE Kind='OpenCodeZenApiKey';") -cne '0') {
            throw 'The malformed synthetic key persisted a provider.'
        }
        Set-OwnedSyntheticProviderKey $fixtureKey
        Invoke-OwnedProviderControl (Require-OwnedProviderControl 'PrimaryButton' -Visible)
        $opened = Wait-ProviderEditingSmoke {
            $name = Find-OwnedProviderControl $root $byId 'DetailNameBox' -Visible
            if ($name -and $name.GetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern).Current.Value -ceq 'CI OpenCode Template') { $name }
        } 'the template opened the persisted detail without reopening the provider card'
        $opened.GetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern).SetValue('CI Renamed Template')
        [void](Wait-ProviderEditingSmoke {
            (Invoke-SmokeSqlite -DatabasePath $DatabasePath -Query @'
SELECT COUNT(*) FROM providers WHERE Kind='OpenCodeZenApiKey' AND Name='CI Renamed Template'
    AND BaseUrl='https://opencode.ai/zen/v1' AND length(PrimaryCredentialId)>0 AND length(ProtectedApiKey)>0;
'@) -ceq '1'
        } 'the first edit on the automatically opened template persisted')
        Write-Host 'Provider editing: the on-demand OpenCode template rejected the malformed key and immediately saved edits against the real stored row.'

    } finally {
        if (-not $fixture.HasExited) {
            $fixture.Kill()
            [void]$fixture.WaitForExit(10000)
        }
        $fixture.Dispose()
    }
}
