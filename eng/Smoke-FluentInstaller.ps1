param([Parameter(Mandatory)][string]$Installer, [switch]$TestExitEvent)

$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes
$path = (Resolve-Path -LiteralPath $Installer).Path
$bootstrap = Start-Process -FilePath $path -PassThru
$ui = $null
try {
    $deadline = [DateTime]::UtcNow.AddSeconds(60)
    do {
        if ($bootstrap.HasExited) { throw "Fluent bootstrap exited before the UI opened: $($bootstrap.ExitCode)." }
        $entry = Get-CimInstance Win32_Process -Filter "ParentProcessId = $($bootstrap.Id) AND Name = 'FluentSetup.exe'"
        if ($entry) {
            $ui = Get-Process -Id $entry.ProcessId
            $byProcess = [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::ProcessIdProperty, [int]$ui.Id)
            $root = [Windows.Automation.AutomationElement]::RootElement.FindFirst([Windows.Automation.TreeScope]::Children, $byProcess)
            if ($root) { break }
        }
        Start-Sleep -Milliseconds 250
    } while ([DateTime]::UtcNow -lt $deadline)
    if (!$ui -or !$root) { throw 'Fluent setup window did not open.' }
    $tempRoot = Split-Path -Parent (Split-Path -Parent $ui.Path)
    function Find-Control([string]$id) {
        $condition = [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::AutomationIdProperty, $id)
        return $root.FindFirst([Windows.Automation.TreeScope]::Descendants, $condition)
    }
    $deadline = [DateTime]::UtcNow.AddSeconds(10)
    do {
        $cancel = Find-Control 'Cancel'
        $location = Find-Control 'Location'
        $desktop = Find-Control 'Desktop'
        if ($cancel -and $location -and $desktop) { break }
        Start-Sleep -Milliseconds 250
    } while ([DateTime]::UtcNow -lt $deadline)
    if (!$cancel -or !$location -or !$desktop) { throw 'Fluent setup controls did not load.' }
    $toggle = $desktop.GetCurrentPattern([Windows.Automation.TogglePattern]::Pattern)
    $original = $toggle.Current.ToggleState
    $toggle.Toggle()
    Start-Sleep -Milliseconds 250
    if ($original -eq $toggle.Current.ToggleState) { throw 'Shortcut toggle did not change.' }

    $install = Find-Control 'Install'
    if (!$install -or !$install.Current.IsEnabled) { throw 'Install confirmation is unavailable.' }
    $exitEventName = 'Local\LLMGateway.SingleInstance.InstallerExit'
    $existing = $null
    $gatewayRunning = [Threading.EventWaitHandle]::TryOpenExisting($exitEventName, [ref]$existing)
    if ($existing) { $existing.Dispose() }
    if ($TestExitEvent -and $gatewayRunning) { throw 'The exit event fixture requires a disposable session without a running Gateway.' }
    $fixturePath = Join-Path ([IO.Path]::GetTempPath().TrimEnd('\')) ('Gateway-confirm-' + [guid]::NewGuid().ToString('N'))
    $location.GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).SetValue($fixturePath)
    function Assert-InstallConfirmation([bool]$ExpectWarning) {
        $install.GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke()
        $back = $null
        try {
            $byName = [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::NameProperty, '返回')
            $byButton = [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::ControlTypeProperty, [Windows.Automation.ControlType]::Button)
            $backSelector = [Windows.Automation.AndCondition]::new($byName, $byButton)
            $deadline = [DateTime]::UtcNow.AddSeconds(10)
            do {
                $back = $root.FindFirst([Windows.Automation.TreeScope]::Descendants, $backSelector)
                if ($back) { break }
                Start-Sleep -Milliseconds 100
            } while ([DateTime]::UtcNow -lt $deadline)
            if (!$back) { throw 'Install confirmation did not open.' }
            $byText = [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::ControlTypeProperty, [Windows.Automation.ControlType]::Text)
            $text = $root.FindAll([Windows.Automation.TreeScope]::Descendants, $byText) | ForEach-Object { $_.Current.Name }
            if (!(($text -join "`n").Contains($fixturePath))) { throw 'Confirmation did not show the selected path.' }
            if (($text -join "`n").Contains('当前连接可能中断') -ne $ExpectWarning) {
                throw "Unexpected connection warning (expected: $ExpectWarning)."
            }
        } finally {
            if ($back) { $back.GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke() }
        }
        $deadline = [DateTime]::UtcNow.AddSeconds(5)
        while (!$install.Current.IsEnabled -and [DateTime]::UtcNow -lt $deadline) { Start-Sleep -Milliseconds 100 }
        if (!$install.Current.IsEnabled -or (Test-Path -LiteralPath $fixturePath)) {
            throw 'Returning from confirmation did not leave setup idle.'
        }
        Write-Host "Install confirmation warning expected=${ExpectWarning}: passed without installing."
    }
    if ($gatewayRunning) {
        Assert-InstallConfirmation $true
    } else {
        # Disable only the disposable bootstrap extraction; bootstrap cleans it on exit.
        if ((Split-Path -Leaf $tempRoot) -cnotmatch '^Gateway-Setup-[a-f0-9]{32}$' -or
            ![string]::Equals((Split-Path -Parent $tempRoot), [IO.Path]::GetTempPath().TrimEnd('\'), [StringComparison]::OrdinalIgnoreCase)) {
            throw 'Unexpected bootstrap extraction path.'
        }
        Rename-Item -LiteralPath (Join-Path $tempRoot 'Engine\Setup.sha256') -NewName 'Setup.sha256.smoke-disabled'
        $install.GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke()
        $byError = [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::NameProperty, '无法访问安装目录或安装包，请检查路径并确认已完整解压。')
        $deadline = [DateTime]::UtcNow.AddSeconds(10)
        do {
            $verificationReached = $root.FindFirst([Windows.Automation.TreeScope]::Descendants, $byError)
            if ($verificationReached -and $install.Current.IsEnabled) { break }
            Start-Sleep -Milliseconds 100
        } while ([DateTime]::UtcNow -lt $deadline)
        if (!$verificationReached -or !$install.Current.IsEnabled -or (Test-Path -LiteralPath $fixturePath)) {
            throw 'The first click did not reach package validation without installing.'
        }
        Write-Host 'With no Gateway running, one click reached package validation without installing.'
    }
    if ($TestExitEvent) {
        # Only use this fixture in a disposable Windows session; it shares the product event name.
        $createdNew = $false
        $exitEvent = [Threading.EventWaitHandle]::new($false, [Threading.EventResetMode]::AutoReset, $exitEventName, [ref]$createdNew)
        try {
            if (!$createdNew) { throw 'The exit event fixture must not share a live Gateway event.' }
            Assert-InstallConfirmation $true
            if ($exitEvent.WaitOne(0)) { throw 'Confirmation must not signal the exit event.' }
        } finally { $exitEvent.Dispose() }
    }
    $cancel.GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke()
    if (!$bootstrap.WaitForExit(15000) -or $bootstrap.ExitCode -ne 0 -or (Test-Path -LiteralPath $tempRoot)) {
        throw 'Fluent setup did not close and clean up normally.'
    }
    Write-Host 'Final offline EXE opened Fluent setup, toggled a shortcut, canceled without installation, and cleaned up.'
} finally {
    if ($ui -and !$ui.HasExited) { [void]$ui.CloseMainWindow() }
}
