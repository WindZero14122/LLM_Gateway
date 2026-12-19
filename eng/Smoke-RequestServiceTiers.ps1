# Only sourced by Smoke-PublishedApp.ps1 after creating/migrating its unique profile.
if ($env:GITHUB_ACTIONS -ne 'true' -or -not $env:RUNNER_TEMP -or -not $CheckRequestServiceTiers) {
    throw 'Request-log UI acceptance must be explicitly enabled in the disposable hosted startup smoke.'
}

function Add-SmokeRequestServiceTierRows {
    param([string]$DatabasePath)

    $readiness = Invoke-SmokeSqlite -DatabasePath $DatabasePath -Query @"
SELECT (SELECT COUNT(*) FROM providers) + (SELECT COUNT(*) FROM logical_requests)
    + (SELECT COUNT(*) FROM upstream_attempts)
    + (SELECT COUNT(*) FROM app_settings WHERE "Key" = 'Sync.WebDav.AutoSyncEnabled' AND lower("Value") = 'true');
"@
    if ($readiness -ne '0') { throw 'Request log fixture requires a provider-free, empty isolated ledger and WebDAV automatic sync off.' }

    [void](Invoke-SmokeSqlite -DatabasePath $DatabasePath -Query @"
PRAGMA foreign_keys=ON;
BEGIN;
INSERT INTO logical_requests
    (Id, StartedAtUtc, PublicModelId, IsStreaming, FinalStatus, FinalStatusCode, DurationMilliseconds, CreatedAtUtc)
VALUES
    ('tier-smoke-a', datetime('now'), 'tier-smoke-row-a', 0, 'Succeeded', 200, 10, datetime('now')),
    ('tier-smoke-b', datetime('now', '-1 second'), 'tier-smoke-row-b', 0, 'Succeeded', 200, 10, datetime('now'));
INSERT INTO upstream_attempts
    (Id, LogicalRequestId, ProviderId, ProviderModelId, UpstreamModelId, Status, AttemptNumber, StatusCode,
     IsWinner, WasCancelled, DurationMilliseconds, RequestedServiceTier, ReportedServiceTier)
VALUES
    ('tier-smoke-attempt-a','tier-smoke-a','missing-smoke-provider','missing-smoke-model','tier-smoke-upstream-a',
     'Succeeded',1,200,1,0,10,'default','priority'),
    ('tier-smoke-attempt-b','tier-smoke-b','missing-smoke-provider','missing-smoke-model','tier-smoke-upstream-b',
     'Succeeded',1,200,1,0,10,'fast',NULL);
COMMIT;
"@)
}

function Find-TierSmokeElement {
    param($Root, $Property, [string]$Value)
    $condition = [System.Windows.Automation.PropertyCondition]::new($Property, $Value)
    $Root.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $condition)
}

function Wait-TierSmokeValue {
    param([scriptblock]$GetValue, [string]$Description)
    $deadline = [DateTime]::UtcNow.AddSeconds(15)
    do {
        try {
            $result = & $GetValue
            if ($result) { return $result }
        } catch [System.Windows.Automation.ElementNotAvailableException] {
            # Virtualized elements may change identity across a tab switch.
        }
        Start-Sleep -Milliseconds 200
    } while ([DateTime]::UtcNow -lt $deadline)
    throw "Could not verify request-log UI: $Description"
}

function Assert-SmokeRequestServiceTiers {
    param([IntPtr]$WindowHandle, [int]$ProcessId)
    Add-Type -AssemblyName UIAutomationClient
    Add-Type -AssemblyName UIAutomationTypes

    $elementType = [System.Windows.Automation.AutomationElement]
    $root = $elementType::FromHandle($WindowHandle)
    if ($null -eq $root -or $root.Current.ProcessId -ne $ProcessId) {
        throw 'The UI Automation target is not the owned startup smoke process.'
    }
    $automationId = $elementType::AutomationIdProperty
    $name = $elementType::NameProperty
    foreach ($id in @('NavItemUsage', 'UsageRequestLogsTab')) {
        $control = Wait-TierSmokeValue { Find-TierSmokeElement $root $automationId $id } $id
        $control.GetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern).Select()
    }
    $list = Wait-TierSmokeValue {
        Find-TierSmokeElement $root $automationId 'StatisticsRequestLogList'
    } 'Statistics request log list'

    $patterns = @()
    $rows = @()
    foreach ($model in @('tier-smoke-row-a', 'tier-smoke-row-b')) {
        $row = Wait-TierSmokeValue {
            $modelText = Find-TierSmokeElement $list $name $model
            if ($null -eq $modelText) { return }
            $walker = [System.Windows.Automation.TreeWalker]::ControlViewWalker
            $node = $walker.GetParent($modelText)
            while ($null -ne $node -and $node.Current.ProcessId -eq $ProcessId) {
                if ($node.Current.ControlType -eq [System.Windows.Automation.ControlType]::ListItem) { return $node }
                if ($node.Current.AutomationId -eq 'StatisticsRequestLogList') { return }
                $node = $walker.GetParent($node)
            }
        } "row for $model"
        $expander = Find-TierSmokeElement $row $name '服务档位'
        if ($null -eq $expander) { throw "No service-tier expander under $model." }
        $rows += $row
        $patterns += $expander.GetCurrentPattern([System.Windows.Automation.ExpandCollapsePattern]::Pattern)
    }

    $collapsed = [System.Windows.Automation.ExpandCollapseState]::Collapsed
    if ($patterns[0].Current.ExpandCollapseState -ne $collapsed -or $patterns[1].Current.ExpandCollapseState -ne $collapsed) {
        throw 'Both synthetic request rows must start collapsed.'
    }
    $patterns[0].Expand()
    [void](Wait-TierSmokeValue {
        Find-TierSmokeElement $rows[0] $name ("尝试 1 · 未知供应商/tier-smoke-upstream-a" +
            [Environment]::NewLine + "请求档位：Standard" + [Environment]::NewLine + "上游报告：Fast")
    } 'Standard request with Fast upstream report')
    if ($patterns[1].Current.ExpandCollapseState -ne $collapsed) {
        throw 'Opening one log row unexpectedly expanded another.'
    }
    $patterns[1].Expand()
    [void](Wait-TierSmokeValue {
        Find-TierSmokeElement $rows[1] $name ("尝试 1 · 未知供应商/tier-smoke-upstream-b" +
            [Environment]::NewLine + "请求档位：Fast" + [Environment]::NewLine + "上游报告：未知")
    } 'Fast request with unknown upstream report')
    Write-Host 'Owned startup smoke: both synthetic rows started collapsed, expansion was independent, and requested/reported text matched.'
}