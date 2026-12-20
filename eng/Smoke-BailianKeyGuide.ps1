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
    Select-B75Item (Wait-B75Node 'NavItemKeys')
    $keyAction = 'Bailian UI fixture key 的特殊模型权限'
    $managementTab = Wait-B75Node 'KeyManagementTab' -Scroll
    if (-not $managementTab.GetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern).Current.IsSelected) {
        throw 'Key management should be selected by default.'
    }
    [void](Wait-B75Node 'GenerateLocalApiKeyButton' -Scroll)
    [void](Wait-B75Node $keyAction -ByName -Control Button -Scroll)
    if ((Find-B75Node 'KeySpecialModelHelp') -or (Find-B75Node 'KeyApiEndpointText')) {
        throw 'The access guide is visible on the Key management tab.'
    }

    Select-B75Item (Wait-B75Node 'KeyAccessTab' -Scroll)
    [void](Wait-B75Node 'CopyApiBaseUrlButton' -Scroll)
    [void](Wait-B75Node 'ChangeGatewayPortButton' -Scroll)
    $guide = Wait-B75Node 'KeySpecialModelHelp' -Scroll
    if ((Find-B75Node 'GenerateLocalApiKeyButton') -or (Find-B75Node 'ApiKeyList') -or
        (Find-B75Node $keyAction -ByName -Control Button)) {
        throw 'A Key management control is visible on the access tab.'
    }
    if (Find-B75Node 'KeyTextExamplesCopy') { throw 'The Key guide must begin collapsed.' }
    $expand = $null
    if ($guide.TryGetCurrentPattern([System.Windows.Automation.ExpandCollapsePattern]::Pattern, [ref]$expand)) {
        $expand.Expand()
    } else {
        Invoke-B75Button (Wait-B75Node '下游接入：协议与请求示例' -ByName -Control Button -Scroll)
    }

    try {
        Assert-B75CopiedExample 'KeyTextExamplesCopy' @('POST /responses', 'POST /messages', '<MODEL_ID>')
        Assert-B75CopiedExample 'KeySpecialMediaExamplesCopy' @('POST /media/transcriptions', '<PROVIDER_ID>')
        Assert-B75CopiedExample 'KeyBailianExamplesCopy' @('POST /v1/embeddings', 'POST /compatible-mode/v1/embeddings',
            'POST /compatible-api/v1/reranks', 'X-LLMGateway-Allow-Cloud-Processing: true', '已保存的调用 ID')
    } finally {
        Set-Clipboard -Value 'b75-hosted-fixture-finished'
    }
    Select-B75Item (Wait-B75Node 'KeyManagementTab' -Scroll)
    [void](Wait-B75Node $keyAction -ByName -Control Button -Scroll)
    if (Find-B75Node 'KeySpecialModelHelp') { throw 'Switching tabs did not hide the guide.' }
    Select-B75Item (Wait-B75Node 'KeyAccessTab' -Scroll)
    [void](Wait-B75Node 'KeyTextExamplesCopy' -Scroll)
    Write-Host 'Bailian smoke: exclusive Key tabs and preserved expanded guide verified with three synthetic copy actions.'

    Select-B75Item (Wait-B75Node 'KeyManagementTab' -Scroll)
    Invoke-B75Button (Wait-B75Node $keyAction -ByName -Control Button -Scroll)
    Set-B75Expanded (Wait-B75Node 'KeySpecialGrantChoice') $true
    $grantChoice = '授权 · b75-public-vector · 文本向量 · Bailian UI fixture provider'
    Select-B75Item (Wait-B75Node $grantChoice -ByName -Control ListItem)
    Set-B75Expanded (Wait-B75Node 'KeySpecialGrantChoice') $false
    Invoke-B75Button (Wait-B75Node '确认更改' -ByName -Control Button -RequireEnabled)
    [void](Wait-B75Node '权限已保存' -ByName)
    Invoke-B75Button (Wait-B75Node '关闭' -ByName -Control Button)
    $value = Invoke-SmokeSqlite -DatabasePath $DatabasePath -Query @'
SELECT "Value" FROM app_settings WHERE "Key"='SpecialApi.AllowedModelGrants';
'@
    $grants = @(ConvertFrom-Json -InputObject $value)
    if ($grants.Count -ne 1 -or $grants[0].localKeyId -cne 'b75-ui-key' -or
        $grants[0].publicModelId -cne 'b75-public-vector' -or $grants[0].providerId -cne 'b75-ui-provider' -or
        $grants[0].providerModelId -cne 'b75-ui-model' -or $grants[0].operation -cne 'embeddings') {
        throw 'The application did not persist the exact synthetic Key/provider/model/operation tuple.'
    }
    Invoke-B75Button (Wait-B75Node $keyAction -ByName -Control Button -Scroll)
    $saved = Wait-B75Node 'KeySpecialGrantedModelIds'
    if (-not $saved.Current.Name.Contains('b75-public-vector') -or -not $saved.Current.Name.Contains('embeddings') -or
        $saved.Current.Name.Contains('b75-upstream-vector')) {
        throw 'The saved grant did not display the exact downstream alias and operation.'
    }
    Invoke-B75Button (Wait-B75Node '取消' -ByName -Control Button)
    Write-Host 'Bailian smoke: real scoped grant creation, disk persistence and re-opened downstream alias verified.'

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
    Set-B75Expanded (Wait-B75Node 'ModelProtocolSelector' -Scroll) $true
    [void](Wait-B75Node '继承供应商协议（OpenAI Embeddings · 向量嵌入模型类型）' -ByName -Control ListItem)
    Set-B75Expanded (Wait-B75Node 'ModelProtocolSelector') $false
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
