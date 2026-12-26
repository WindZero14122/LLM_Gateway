param([Parameter(Mandatory)][string]$Installer)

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
    $cancel.GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke()
    if (!$bootstrap.WaitForExit(15000) -or $bootstrap.ExitCode -ne 0 -or (Test-Path -LiteralPath $tempRoot)) {
        throw 'Fluent setup did not close and clean up normally.'
    }
    Write-Host 'Final offline EXE opened Fluent setup, toggled a shortcut, canceled without installation, and cleaned up.'
} finally {
    if ($ui -and !$ui.HasExited) { [void]$ui.CloseMainWindow() }
}
