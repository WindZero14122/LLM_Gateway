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

function Assert-SmokeProviderEditing {
    param([IntPtr]$WindowHandle, [int]$ProcessId, [string]$DatabasePath, [string]$SmokeRoot)

    Assert-PathIsChildOf -Root $startupSmokeRoot -Candidate $SmokeRoot -Description 'Hosted provider editing root'
    Assert-PathIsChildOf -Root $SmokeRoot -Candidate $DatabasePath -Description 'Hosted provider editing database'
    if ([IO.Path]::GetFileName($SmokeRoot) -notmatch '^startup-\d+-[0-9a-f]{32}$') {
        throw 'Provider editing requires the generated isolated startup directory.'
    }
    $fixtureReadiness = Invoke-SmokeSqlite -DatabasePath $DatabasePath -Query @'
SELECT (SELECT COUNT(*) FROM providers) + (SELECT COUNT(*) FROM provider_models)
    + (SELECT COUNT(*) FROM app_settings WHERE "Key" = 'Sync.WebDav.AutoSyncEnabled' AND lower("Value") = 'true');
'@
    if ($fixtureReadiness -cne '0') { throw 'Provider editing requires an empty provider catalog and WebDAV automatic sync off.' }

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

    function Set-OwnedProviderText([string]$id, [string]$value) {
        $control = Require-OwnedProviderControl $id -Visible
        $pattern = $control.GetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern)
        $pattern.SetValue($value)
        if ($pattern.Current.Value -cne $value) { throw "The hosted UI did not accept text in $id." }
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
        Invoke-OwnedProviderControl (Require-OwnedProviderControl 'AddProviderButton' -Visible)
        Set-OwnedProviderText 'ProviderAddNameBox' $providerName
        Set-OwnedProviderText 'ProviderAddUrlBox' $endpoint
        $password = Require-OwnedProviderControl 'ProviderAddApiKeyBox' -Visible
        # Passwords are never read back through UI Automation. Only the fake
        # token is entered; the app must protect it itself.
        $passwordPattern = $null
        $passwordSet = $false
        if ($password.TryGetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern, [ref]$passwordPattern)) {
            try {
                $passwordPattern.SetValue($fixtureKey)
                $passwordSet = $true
            } catch [System.InvalidOperationException] {}
        }
        if (-not $passwordSet) { Send-OwnedProviderKey $password ('^a' + $fixtureKey) }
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
            Find-OwnedListItem $list $byName 'SmokeAlphaModel'
        } 'initial model list from the loopback fixture'
        $alpha.GetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern).AddToSelection()
        Set-OwnedProviderText 'ProviderModelImportSearchInput' 'BETA'
        $beta = Wait-ProviderEditingSmoke {
            $item = Find-OwnedListItem $list $byName 'SmokeBetaModel' -Visible
            if ($item -and -not (Find-OwnedListItem $list $byName 'SmokeAlphaModel' -Visible)) { $item }
        } 'case-insensitive live filter hid Alpha and retained Beta without Enter'
        $beta.GetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern).AddToSelection()
        Invoke-OwnedProviderControl (Require-OwnedProviderControl 'PrimaryButton' -Visible)
        [void](Wait-ProviderEditingSmoke {
            (Invoke-SmokeSqlite -DatabasePath $DatabasePath -Query @"
SELECT UpstreamModelId FROM provider_models WHERE ProviderId='$providerId' ORDER BY UpstreamModelId COLLATE BINARY;
"@) -ceq ('SmokeAlphaModel' + [char]10 + 'SmokeBetaModel')
        } 'the filtered-out selection and the visible selection imported by their original IDs')
        Write-Host 'Provider editing: live uppercase filter matched Beta without Enter, and imported both the hidden and visible chosen model IDs.'
    } finally {
        if (-not $fixture.HasExited) {
            $fixture.Kill()
            [void]$fixture.WaitForExit(10000)
        }
        $fixture.Dispose()
    }
}
