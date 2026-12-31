# Sourced only in the owned, disposable profile launched by Smoke-PublishedApp.ps1.
if ($env:GITHUB_ACTIONS -cne 'true' -or $env:RUNNER_ENVIRONMENT -cne 'github-hosted' -or
    $env:RUNNER_OS -cne 'Windows' -or -not $env:RUNNER_TEMP -or -not $CheckBailianKeyGuide) {
    throw 'Bailian Key guide smoke requires a disposable GitHub-hosted Windows runner.'
}

function Add-SmokeBailianKeyFixture {
    param([string]$DatabasePath, [string]$DataDirectory)
    Assert-PathIsChildOf -Root $startupSmokeRoot -Candidate $DataDirectory -Description 'Bailian fixture profile'
    Assert-PathIsChildOf -Root $DataDirectory -Candidate $DatabasePath -Description 'Bailian fixture database'
    Assert-DirectoryWithoutReparsePoint -Path $DataDirectory
    $db = Get-Item -LiteralPath $DatabasePath -ErrorAction Stop
    if ($db.Name -cne 'gateway.db' -or $db.PSIsContainer -or ($db.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
        throw 'Refusing to seed a nonfixture database.'
    }
    $before = Invoke-SmokeSqlite -DatabasePath $DatabasePath -Query @'
SELECT (SELECT count(*) FROM providers) +
       (SELECT count(*) FROM provider_models) +
       (SELECT count(*) FROM exposed_models) +
       (SELECT count(*) FROM local_api_keys WHERE Id='b75-ui-key') +
       (SELECT count(*) FROM app_settings WHERE "Key"='SpecialApi.AllowedModelGrants' OR
          ("Key"='Sync.WebDav.AutoSyncEnabled' AND lower("Value")='true'));
'@
    if ($before -cne '0') { throw 'Bailian fixture requires an empty model/grant store with automatic sync off.' }

    Add-Type -AssemblyName System.Security.Cryptography.ProtectedData
    $synthetic = [Text.Encoding]::UTF8.GetBytes('b75-ci-provider-fixture-only')
    $wrapped = [Security.Cryptography.ProtectedData]::Protect($synthetic, $null,
        [Security.Cryptography.DataProtectionScope]::CurrentUser)
    $envelope = 'dpapi:v1:' + [Convert]::ToBase64String($wrapped)
    $hash = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData(
        [Text.Encoding]::UTF8.GetBytes('b75-ci-local-key-fixture-only'))).ToLowerInvariant()
    if ($envelope -cnotmatch '^dpapi:v1:[a-zA-Z0-9+/=]+$' -or $hash -cnotmatch '^[0-9a-f]{64}$') {
        throw 'Invalid synthetic seed encoding.'
    }
    $sql = Get-Content -Raw -LiteralPath (Join-Path $PSScriptRoot 'Smoke-BailianKeyFixture.sql')
    [void](Invoke-SmokeSqlite -DatabasePath $DatabasePath -Query ($sql.Replace('__FIXTURE_ENVELOPE__', $envelope).Replace('__FIXTURE_HASH__', $hash)))
    Assert-SmokeBailianFixture -DatabasePath $DatabasePath
}

function Assert-SmokeBailianFixture {
    param([string]$DatabasePath)
    $proof = Invoke-SmokeSqlite -DatabasePath $DatabasePath -Query @'
SELECT
 (SELECT count(*) FROM providers
  WHERE Id='b75-ui-provider' AND BaseUrl='http://127.0.0.1:1/v1' AND Enabled=1
    AND Kind='OpenAiCompatibleApiKey' AND Protocol='ChatCompletions'
    AND CredentialStrategy=0 AND typeof(CredentialStrategy)='integer' AND ProtectedApiKey LIKE 'dpapi:v1:%'),
 (SELECT count(*) FROM provider_models WHERE Id='b75-ui-model' AND ProviderId='b75-ui-provider'
   AND UpstreamModelId='b75-upstream-vector' AND Enabled=1 AND PrimaryModelType='Embedding'
   AND ModelTypesJson='["Embedding"]' AND Protocol IS NULL),
 (SELECT count(*) FROM exposed_models WHERE Id='b75-ui-exposure' AND PublicModelId='b75-public-vector'
   AND DirectProviderModelId='b75-ui-model' AND Enabled=1),
 (SELECT count(*) FROM local_api_keys WHERE Id='b75-ui-key' AND Enabled=1 AND length(KeyHash)=64 AND ProtectedRawKey IS NULL);
'@
    if ($proof -cne '1|1|1|1') { throw 'The exact loopback-only Key guide seed or the stored editor selections changed.' }
}

function Assert-SmokeBailianKeyGuide {
    param([IntPtr]$WindowHandle, [int]$ProcessId, [string]$DatabasePath, [int]$Port)

    Add-Type -AssemblyName UIAutomationClient
    Add-Type -AssemblyName UIAutomationTypes
    Add-Type -AssemblyName System.Windows.Forms
    Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
public static class BailianSmokeInputOwner
{
    [DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow();
}
'@

    $ae = [System.Windows.Automation.AutomationElement]
    $root = $ae::FromHandle($WindowHandle)
    if (-not $root -or $root.Current.ProcessId -ne $ProcessId) {
        throw 'The Key guide cannot access a window outside the owned smoke process.'
    }
    $owner = [System.Windows.Automation.PropertyCondition]::new($ae::ProcessIdProperty, $ProcessId)
    $children = [System.Windows.Automation.TreeScope]::Children
    $descendants = [System.Windows.Automation.TreeScope]::Descendants
    $walker = [System.Windows.Automation.TreeWalker]::RawViewWalker

    function Find-B75Node {
        param([string]$Value, [switch]$ByName, [string]$Control = '', [switch]$IncludeOffscreen)
        $property = if ($ByName) { $ae::NameProperty } else { $ae::AutomationIdProperty }
        $valueCondition = [System.Windows.Automation.PropertyCondition]::new($property, $Value)
        $match = [System.Windows.Automation.AndCondition]::new($owner, $valueCondition)
        # WinUI popup peers may be siblings of the main HWND.
        foreach ($window in $ae::RootElement.FindAll($children, $owner)) {
            foreach ($node in $window.FindAll($descendants, $match)) {
                if (($IncludeOffscreen -or -not $node.Current.IsOffscreen) -and
                    (!$Control -or $node.Current.ControlType.ProgrammaticName -ceq "ControlType.$Control")) { return $node }
            }
        }
    }

    function Wait-B75Probe {
        param([string]$Description, [scriptblock]$Probe)
        $deadline = [DateTime]::UtcNow.AddSeconds(20)
        do {
            try {
                $found = & $Probe
                if ($found) { return $found }
            } catch [System.Windows.Automation.ElementNotAvailableException] {}
            Start-Sleep -Milliseconds 155
        } while ([DateTime]::UtcNow -lt $deadline)
        throw "Timed out waiting for $Description."
    }

    function Wait-B75Node {
        param([string]$Value, [switch]$ByName, [string]$Control = '', [switch]$Scroll, [switch]$RequireEnabled)
        return (Wait-B75Probe $Value {
            $node = Find-B75Node $Value -ByName:$ByName -Control $Control
            if ($node) { if (-not $RequireEnabled -or $node.Current.IsEnabled) { return $node }; return }
            if (-not $Scroll) { return }
            $offscreen = Find-B75Node $Value -ByName:$ByName -Control $Control -IncludeOffscreen
            if (-not $offscreen) { return }
            $pattern = $null
            if ($offscreen.TryGetCurrentPattern([System.Windows.Automation.ScrollItemPattern]::Pattern, [ref]$pattern)) {
                $pattern.ScrollIntoView()
                return
            }
            $anchor = $walker.GetParent($offscreen)
            for ($level = 0; $anchor -and $level -lt 24; $level++) {
                if ($anchor.Current.ProcessId -ne $ProcessId) { break }
                $pattern = $null
                if ($anchor.TryGetCurrentPattern([System.Windows.Automation.ScrollPattern]::Pattern, [ref]$pattern) -and
                    $pattern.Current.VerticallyScrollable) {
                    $bounds = $offscreen.Current.BoundingRectangle
                    $viewport = $anchor.Current.BoundingRectangle
                    $amount = if ($bounds.Height -gt 0 -and $bounds.Bottom -le $viewport.Top) {
                        [System.Windows.Automation.ScrollAmount]::SmallDecrement
                    } else { [System.Windows.Automation.ScrollAmount]::SmallIncrement }
                    $pattern.Scroll([System.Windows.Automation.ScrollAmount]::NoAmount, $amount)
                    return
                }
                $anchor = $walker.GetParent($anchor)
            }
        })
    }

    function Reset-B75OwnedVerticalScroll($node) {
        if (-not $node -or $node.Current.ProcessId -ne $ProcessId) {
            throw 'Refusing to scroll from an unowned Key guide peer.'
        }
        $anchor = $walker.GetParent($node)
        for ($level = 0; $anchor -and $level -lt 24; $level++) {
            if ($anchor.Current.ProcessId -ne $ProcessId) { break }
            $pattern = $null
            if ($anchor.TryGetCurrentPattern([System.Windows.Automation.ScrollPattern]::Pattern, [ref]$pattern) -and
                $pattern.Current.VerticallyScrollable) {
                $pattern.SetScrollPercent([System.Windows.Automation.ScrollPattern]::NoScroll, 0.0)
                return
            }
            $anchor = $walker.GetParent($anchor)
        }
        throw 'The expanded Key reference has no owned vertically scrollable ancestor.'
    }

    function Invoke-B75Button($node) {
        if ($node.Current.ProcessId -ne $ProcessId -or $node.Current.IsOffscreen -or -not $node.Current.IsEnabled) {
            throw 'Refusing to invoke an unavailable or unowned UI action.'
        }
        $node.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
    }

    function Select-B75Item($node) {
        $node.GetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern).Select()
    }

    function Set-B75Expanded($node, [bool]$Open) {
        $pattern = $node.GetCurrentPattern([System.Windows.Automation.ExpandCollapsePattern]::Pattern)
        if ($Open) { $pattern.Expand() } else { $pattern.Collapse() }
    }

    function Send-B75Enter($node) {
        # Only keyboard routes lack a UIA Invoke pattern. Confirm the owned
        # foreground HWND and exact focused peer before entering a single key.
        $node.SetFocus()
        [void](Wait-B75Probe 'owned native keyboard focus' {
            if ([BailianSmokeInputOwner]::GetForegroundWindow() -ne $WindowHandle) { return }
            $focused = $ae::FocusedElement
            if ($focused -and $focused.Current.ProcessId -eq $ProcessId -and
                (($focused.GetRuntimeId() -join ',') -ceq ($node.GetRuntimeId() -join ','))) { return $true }
        })
        if ([BailianSmokeInputOwner]::GetForegroundWindow() -ne $WindowHandle) { throw 'Fixture lost foreground focus.' }
        [System.Windows.Forms.SendKeys]::SendWait('{ENTER}')
    }

    function Assert-B75CopiedExample([string]$Id, [string[]]$Required) {
        Set-Clipboard -Value 'b75-hosted-fixture-placeholder'
        Invoke-B75Button (Wait-B75Node $Id -Scroll)
        [void](Wait-B75Probe "copied synthetic example $Id" {
            $copy = [string](Get-Clipboard -Raw)
            if ($copy -eq 'b75-hosted-fixture-placeholder' -or [string]::IsNullOrEmpty($copy)) { return }
            $bearers = @($copy -split '\r?\n' | Where-Object { $_.StartsWith('Authorization: Bearer ', [StringComparison]::Ordinal) })
            if ($bearers.Count -ne 1 -or $bearers[0] -cne 'Authorization: Bearer <LOCAL_API_KEY>') {
                throw 'A Key example unexpectedly lacks the exact bearer placeholder.'
            }
            if (!$copy.Contains("http://127.0.0.1:$Port") -or !$copy.Contains('<LOCAL_API_KEY>')) {
                throw 'A Key example did not use the isolated local address and placeholder.'
            }
            foreach ($token in $Required) {
                if (!$copy.Contains($token)) { throw "A Key example lacked the expected $Id protocol marker." }
            }
            return $true
        })
    }

    Assert-SmokeBailianFixture -DatabasePath $DatabasePath
    $grantStoreCount = 'SELECT COUNT(*) FROM app_settings WHERE "Key"=''SpecialApi.AllowedModelGrants'';'
    $initialGrantCount = Invoke-SmokeSqlite -DatabasePath $DatabasePath -Query $grantStoreCount
    if ($initialGrantCount -cne '0') { throw 'The Key guide fixture should not require pre-existing Key grants.' }

    Select-B75Item (Wait-B75Node 'NavItemKeys')
    $managementTab = Wait-B75Node 'KeyManagementTab' -Scroll
    if (-not $managementTab.GetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern).Current.IsSelected) {
        throw 'Key management should be selected by default.'
    }
    $accessTab = Wait-B75Node 'KeyAccessTab' -Scroll
    $generate = Wait-B75Node 'GenerateLocalApiKeyButton' -Scroll
    [void](Wait-B75Node 'ApiKeyList' -Scroll)
    $tabBounds = $accessTab.Current.BoundingRectangle
    $generateBounds = $generate.Current.BoundingRectangle
    if ($tabBounds.IsEmpty -or $generateBounds.IsEmpty -or $generateBounds.Left -lt $tabBounds.Right - 1 -or
        [Math]::Min($tabBounds.Bottom, $generateBounds.Bottom) -le [Math]::Max($tabBounds.Top, $generateBounds.Top)) {
        throw 'Generate Key should appear to the right on the same row as the tab controls.'
    }
    if ((Find-B75Node 'KeySpecialModelAccess' -IncludeOffscreen) -or (Find-B75Node 'KeySpecialModelHelp') -or (Find-B75Node 'KeyApiEndpointText')) {
        throw 'The deprecated Key grant editor or the access guide is on Key management.'
    }

    Select-B75Item $accessTab
    [void](Wait-B75Node 'CopyApiBaseUrlButton' -Scroll)
    [void](Wait-B75Node 'ChangeGatewayPortButton' -Scroll)
    $guide = Wait-B75Node 'KeySpecialModelHelp' -Control Text -Scroll
    if ((Find-B75Node 'GenerateLocalApiKeyButton') -or (Find-B75Node 'ApiKeyList') -or
        (Find-B75Node 'KeySpecialModelAccess' -IncludeOffscreen)) {
        throw 'A Key management or deprecated grant control is visible on the access tab.'
    }
    $expand = $null
    if ($guide.TryGetCurrentPattern([System.Windows.Automation.ExpandCollapsePattern]::Pattern, [ref]$expand)) {
        throw 'The always-visible guide heading must not expose a disclosure control.'
    }

    function Assert-B75VisibleDocument([string]$Id, [string[]]$Markers) {
        $document = Wait-B75Node $Id -Control Text -Scroll
        $rendered = $document.Current.Name
        # Selectable TextBlocks may expose full text via TextPattern rather than Name.
        $pattern = $null
        if ($document.TryGetCurrentPattern([System.Windows.Automation.TextPattern]::Pattern, [ref]$pattern)) {
            $rendered = $pattern.DocumentRange.GetText(-1)
        }
        foreach ($marker in $Markers) {
            if (-not $rendered.Contains($marker, [StringComparison]::Ordinal)) {
                throw "The visible reference $Id did not contain $marker."
            }
        }
        return $document
    }

    # No copy or disclosure interaction before checking rendered requests.
    [void](Assert-B75VisibleDocument 'KeyTextExampleDocument' @('GET /models', 'GET /models/codex', 'POST /chat/completions',
        'POST /responses', 'POST /messages/count_tokens', 'POST /systemone', 'Authorization: Bearer <LOCAL_API_KEY>', '{"model":"<MODEL_ID>"'))
    [void](Assert-B75VisibleDocument 'KeySearchExampleDocument' @('GET /search?q=', 'POST /search/messages', 'GET /usage/summary',
        'GET /usage/groups?groupBy=day', '{"query":"WinUI layout"'))
    [void](Assert-B75VisibleDocument 'KeyMediaExampleDocument' @('POST /media/transcriptions', 'POST /media/videos/status',
        '{"provider_id":"<PROVIDER_ID>"', '"allow_cloud_processing":true', '"job_id":"<JOB_ID_FROM_SUBMIT>"'))
    $bottomDocument = Assert-B75VisibleDocument 'KeyBailianExampleDocument' @('POST /v1/embeddings', 'POST /compatible-mode/v1/embeddings',
        'POST /compatible-api/v1/reranks', 'GET /api/v1/tasks/<TASK_ID_FROM_SUBMIT>',
        'X-LLMGateway-Allow-Cloud-Processing: true', 'X-DashScope-Async: enable', '"input":')
    Reset-B75OwnedVerticalScroll $bottomDocument

    try {
        Assert-B75CopiedExample 'KeyTextExamplesCopy' @('POST /responses', 'POST /messages', '<MODEL_ID>', '任意已启用的 Local API Key')
        Assert-B75CopiedExample 'KeySpecialMediaExamplesCopy' @('POST /media/transcriptions', '<PROVIDER_ID>', 'allow_cloud_processing')
        Assert-B75CopiedExample 'KeyBailianExamplesCopy' @('POST /v1/embeddings', 'POST /compatible-mode/v1/embeddings',
            'POST /compatible-api/v1/reranks', 'X-LLMGateway-Allow-Cloud-Processing: true', '网关显式暴露的模型 ID', '百炼原生模型 ID')
    } finally {
        Set-Clipboard -Value 'b75-hosted-fixture-finished'
    }
    Reset-B75OwnedVerticalScroll (Wait-B75Node 'KeyBailianExamplesCopy' -Scroll)
    Select-B75Item (Wait-B75Node 'KeyManagementTab' -Scroll)
    [void](Wait-B75Node 'GenerateLocalApiKeyButton' -Scroll)
    if (Find-B75Node 'KeySpecialModelHelp') { throw 'Switching tabs did not hide the guide.' }
    Select-B75Item (Wait-B75Node 'KeyAccessTab' -Scroll)
    [void](Wait-B75Node 'KeyTextExamplesCopy' -Scroll)
    $finalGrantCount = Invoke-SmokeSqlite -DatabasePath $DatabasePath -Query $grantStoreCount
    if ($finalGrantCount -cne $initialGrantCount) { throw 'Opening the guide unexpectedly changed the legacy Key grant setting.' }
    Assert-SmokeBailianFixture -DatabasePath $DatabasePath
    Write-Host 'Bailian smoke: exclusive Key tabs, inline Generate, all four rendered reference blocks, three synthetic copy actions and no grant writes verified.'

    Select-B75Item (Wait-B75Node 'NavItemProviders')
    $providerItem = Wait-B75Node 'b75-ui-provider'
    while ($providerItem -and $providerItem.Current.ProcessId -eq $ProcessId -and
        $providerItem.Current.ControlType.ProgrammaticName -cne 'ControlType.ListItem') {
        $providerItem = $walker.GetParent($providerItem)
    }
    if (-not $providerItem -or $providerItem.Current.ProcessId -ne $ProcessId) { throw 'Synthetic provider row is unavailable.' }
    Select-B75Item $providerItem
    Send-B75Enter $providerItem
    $modelCard = Wait-B75Node 'ProviderModelCard' -Scroll
    if (-not $modelCard.Current.Name.Contains('Bailian UI fixture model')) { throw 'Unexpected model card.' }
    Send-B75Enter $modelCard

    $type = Wait-B75Node 'ModelTypeSelector' -Scroll
    if (-not $type.Current.Name.Contains('向量嵌入（OpenAI Embeddings 协议）')) { throw 'Embedding model type lacks its protocol.' }
    Set-B75Expanded (Wait-B75Node 'ModelSpecialTextProtocolSelector' -Scroll) $true
    [void](Wait-B75Node 'OpenAI Embeddings' -ByName -Control ListItem)
    Set-B75Expanded (Wait-B75Node 'ModelSpecialTextProtocolSelector') $false
    Set-B75Expanded (Wait-B75Node 'ModelTypeSelector' -Scroll) $true
    Select-B75Item (Wait-B75Node 'ModelTypeOptionTextGeneration' -Control ListItem)
    Set-B75Expanded (Wait-B75Node 'ModelTypeSelector') $false
    [void](Wait-B75Probe 'updated reciprocal model label' {
        $choice = Find-B75Node 'ModelTypeSelector'
        if ($choice -and $choice.Current.Name.Contains('文本生成（Chat Completions 协议）')) { return $true }
    })
    Set-B75Expanded (Wait-B75Node 'ModelProtocolSelector' -Scroll) $true
    [void](Wait-B75Node '继承供应商协议（Chat Completions · 文本生成模型类型）' -ByName -Control ListItem)
    Set-B75Expanded (Wait-B75Node 'ModelProtocolSelector') $false
    Invoke-B75Button (Wait-B75Node '取消' -ByName -Control Button)
    Assert-SmokeBailianFixture -DatabasePath $DatabasePath
    Write-Host 'Bailian smoke: real model editor updated both dropdown labels; cancel preserved the stored protocol and model type.'
}
