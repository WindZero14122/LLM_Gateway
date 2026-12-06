# This script intentionally creates an invalid draft and terminates its isolated
# app on cleanup. Run only in the disposable Windows EXE candidate CI job.
$ErrorActionPreference = 'Stop'
if ($env:GITHUB_ACTIONS -ne 'true' -or -not $env:RUNNER_TEMP) {
    throw 'This test is for the disposable GitHub Actions upgrade runner only.'
}

Add-Type -AssemblyName UIAutomationClient
Add-Type -AssemblyName UIAutomationTypes
Add-Type -TypeDefinition @'
using System.Runtime.InteropServices;
public static class InstallerDraftFixtureInput
{
    [DllImport("user32.dll")] public static extern bool SetCursorPos(int x, int y);
    [DllImport("user32.dll")] public static extern void mouse_event(uint flags, uint x, uint y, uint data, System.UIntPtr extra);
    [DllImport("user32.dll")] public static extern bool SetForegroundWindow(System.IntPtr handle);
}
'@

function Find-Control($root, [string]$id) {
    $condition = [System.Windows.Automation.PropertyCondition]::new(
        [System.Windows.Automation.AutomationElement]::AutomationIdProperty, $id)
    return $root.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $condition)
}

function Wait-Control($root, [string]$id, [int]$seconds = 20) {
    $deadline = [DateTime]::UtcNow.AddSeconds($seconds)
    do {
        $control = Find-Control $root $id
        if ($null -ne $control) { return $control }
        Start-Sleep -Milliseconds 250
    } until ([DateTime]::UtcNow -gt $deadline)
    throw "Expected automation control $id was not found."
}

function Click-Control($control) {
    $bounds = $control.Current.BoundingRectangle
    if ($bounds.IsEmpty -or $control.Current.IsOffscreen) { throw 'The target UI control is not visible.' }
    $x = [int]($bounds.X + $bounds.Width / 2)
    $y = [int]($bounds.Y + $bounds.Height / 2)
    if (-not [InstallerDraftFixtureInput]::SetCursorPos($x, $y)) {
        throw 'Cannot position the pointer on the disposable runner desktop.'
    }
    [InstallerDraftFixtureInput]::mouse_event(0x0002, 0, 0, 0, [System.UIntPtr]::Zero)
    [InstallerDraftFixtureInput]::mouse_event(0x0004, 0, 0, 0, [System.UIntPtr]::Zero)
}

$dir = Join-Path $env:RUNNER_TEMP 'LLMGateway-previous-custom-dir'
$db = Join-Path $dir 'data/gateway.db'
$exe = Join-Path $dir 'LLMGateway.exe'
if (-not (Test-Path -LiteralPath $db -PathType Leaf) -or
    -not (Test-Path -LiteralPath $exe -PathType Leaf) -or $env:LLMGATEWAY_DATA_DIRECTORY) {
    throw 'The prior upgrade acceptance fixture is unavailable.'
}
$version = ([xml](Get-Content ./Directory.Build.props -Raw)).Project.PropertyGroup.ProductVersion
$installer = (Get-Item "./Release/LLMGateway-Setup-$version-x64.exe").FullName

python -c "import sqlite3, sys; db=sqlite3.connect(sys.argv[1]); db.execute('INSERT INTO providers (Id,Name,BaseUrl,ProtectedApiKey,CredentialStrategy,CredentialRevision,Kind,Protocol,Enabled,TestConcurrency,TimeoutSeconds,SortOrder,CreatedAtUtc,UpdatedAtUtc) VALUES (?,?,?,?,?,?,?,?,?,?,?,?,datetime(0,?),datetime(0,?))', ('release-smoke-provider','Release Smoke Provider','http://127.0.0.1:1/v1','','LegacySingle',0,'OpenAiCompatibleApiKey','ChatCompletions',0,1,5,-100,'unixepoch','unixepoch')); db.commit(); db.close()" $db
if ($LASTEXITCODE -ne 0) { throw 'Could not seed the synthetic disabled provider.' }
$previousDllHash = (Get-FileHash -LiteralPath (Join-Path $dir 'LLMGateway.dll')).Hash
$app = Start-Process -FilePath $exe -WorkingDirectory $dir -PassThru
$setup = $null
try {
    $deadline = [DateTime]::UtcNow.AddSeconds(60)
    do {
        $app.Refresh()
        if ($app.HasExited) { throw 'Candidate exited before the draft fixture could be opened.' }
        if ($app.MainWindowHandle -ne [IntPtr]::Zero) { break }
        Start-Sleep -Milliseconds 250
    } until ([DateTime]::UtcNow -gt $deadline)
    if ($app.MainWindowHandle -eq [IntPtr]::Zero) { throw 'The app did not create a discoverable window.' }
    [void][InstallerDraftFixtureInput]::SetForegroundWindow($app.MainWindowHandle)
    $root = [System.Windows.Automation.AutomationElement]::FromHandle($app.MainWindowHandle)
    Write-Host 'The installed GUI window is available to UI Automation.'
    Click-Control (Wait-Control $root 'NavItemProviders')
    Click-Control (Wait-Control $root 'release-smoke-provider')
    $name = Wait-Control $root 'DetailNameBox'
    $pattern = $name.GetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern)
    $pattern.SetValue([string]::Empty)
    if ($pattern.Current.Value -ne [string]::Empty) { throw 'Did not create the unsaved invalid-name draft.' }

    $log = Join-Path $env:RUNNER_TEMP 'LLMGateway-blocked-draft.log'
    $arguments = '/VERYSILENT /SUPPRESSMSGBOXES /NORESTART /LOG="' + $log + '"'
    $setup = Start-Process -FilePath $installer -ArgumentList $arguments -PassThru
    [void](Wait-Control $root 'ProviderUnsavedChangesDialog')
    Write-Host 'Observed the unsaved provider draft dialog during the real Inno run.'
    if (-not $setup.WaitForExit(60000)) { throw 'Installer did not stop with the invalid draft still open.' }
    if ($setup.ExitCode -eq 0) { throw 'Installer unexpectedly reported success with a pending invalid draft.' }
    $app.Refresh()
    if ($app.HasExited) { throw 'The installer closed the app without permission to discard the draft.' }
    if ($pattern.Current.Value -ne [string]::Empty) { throw 'The invalid draft was changed without user input.' }
    $afterDllHash = (Get-FileHash -LiteralPath (Join-Path $dir 'LLMGateway.dll')).Hash
    if ($afterDllHash -ne $previousDllHash) { throw 'The installer modified the payload with the draft open.' }
    Write-Host 'The installer surfaced the invalid provider draft, refused to replace the running app and preserved the draft.'
} catch {
    if ($log -and (Test-Path -LiteralPath $log -PathType Leaf)) { Get-Content -LiteralPath $log -Tail 45 }
    throw
} finally {
    if ($null -ne $setup -and -not $setup.HasExited) { Stop-Process -Id $setup.Id -Force }
    $app.Refresh()
    if (-not $app.HasExited) { Stop-Process -Id $app.Id -Force }
}

python -c "import sqlite3, sys; db=sqlite3.connect(sys.argv[1]); assert db.execute('SELECT Name FROM providers WHERE Id=?', ('release-smoke-provider',)).fetchone() == ('Release Smoke Provider',); db.close()" $db
if ($LASTEXITCODE -ne 0) { throw 'The invalid draft overwrote the saved provider name.' }
