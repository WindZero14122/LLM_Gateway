[CmdletBinding()]
param(
    [Parameter(Mandatory)] [ValidateSet('x64', 'arm64')] [string]$Architecture,
    [Parameter(Mandatory)] [ValidateSet('clean', 'upgrade')] [string]$Phase
)
$ErrorActionPreference = 'Stop'
if ($env:GITHUB_ACTIONS -cne 'true' -or $env:RUNNER_ENVIRONMENT -cne 'github-hosted' -or
    $env:RUNNER_OS -cne 'Windows' -or -not $env:RUNNER_TEMP) {
    throw 'Installed helper acceptance is only for the disposable GitHub-hosted Windows installer runner.'
}
$machine = [System.Runtime.InteropServices.RuntimeInformation]::OSArchitecture
if (($Architecture -eq 'x64' -and $machine -ne 'X64') -or
    ($Architecture -eq 'arm64' -and $machine -ne 'Arm64') -or
    ($Phase -eq 'upgrade' -and $Architecture -ne 'x64')) {
    throw 'Installed helper must be tested on the exact native installer matrix architecture.'
}

$root = (Resolve-Path -LiteralPath $env:RUNNER_TEMP).Path.TrimEnd('\')
$fixtureName = if ($Phase -eq 'clean') { 'LLMGateway-clean-install' } else { 'LLMGateway-previous-custom-dir' }
$expected = [IO.Path]::GetFullPath((Join-Path $root $fixtureName))
$directory = Get-Item -LiteralPath $expected -Force
if (-not $directory.PSIsContainer -or $directory.FullName -ine $expected -or
    $directory.Parent.FullName -ine $root -or ($directory.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
    throw 'The native installer did not create its expected non-reparse temporary install directory.'
}
foreach ($name in @('LLMGateway.exe', 'lg-progress.exe', 'lg-progress.dll', 'lg-progress.deps.json', 'lg-progress.runtimeconfig.json')) {
    $file = Get-Item -LiteralPath (Join-Path $expected $name) -Force
    if ($file.PSIsContainer -or $file.Directory.FullName -ine $expected -or
        $file.Length -le 0 -or ($file.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
        throw "Installed payload lacks its owned nonempty companion file: $name"
    }
}
& (Join-Path $PSScriptRoot 'Validate-Project.ps1') -PublishDirectory $expected -Architecture $Architecture -RequireAgentProgress

# This path is unique, not created, and does not point at the installed
# application's real data. The malformed envelope is rejected before SendAsync.
$isolated = Join-Path $root ('agent-progress-malformed-' + [Guid]::NewGuid().ToString('N'))
if (Test-Path -LiteralPath $isolated) { throw 'Unexpected preexisting data path for malformed-input smoke.' }
$start = [Diagnostics.ProcessStartInfo]::new((Join-Path $expected 'lg-progress.exe'))
$start.WorkingDirectory = $expected
$start.UseShellExecute = $false
$start.CreateNoWindow = $true
$start.RedirectStandardInput = $true
$start.RedirectStandardOutput = $true
$start.RedirectStandardError = $true
$start.StandardInputEncoding = [Text.UTF8Encoding]::new($false)
$start.Environment['LLMGATEWAY_DATA_DIRECTORY'] = $isolated
$start.ArgumentList.Add('submit')
$helper = [Diagnostics.Process]::Start($start)
if ($null -eq $helper) { throw 'Installed progress helper could not be launched.' }
try {
    $output = $helper.StandardOutput.ReadToEndAsync()
    $errorOutput = $helper.StandardError.ReadToEndAsync()
    try { $helper.StandardInput.Write('{"broken":') } finally { $helper.StandardInput.Close() }
    if (-not $helper.WaitForExit(10000) -or -not $output.Wait(2000) -or -not $errorOutput.Wait(2000)) {
        throw 'Installed helper malformed-input probe timed out.'
    }
    if ($helper.ExitCode -ne 2 -or $output.Result.Length -ne 0 -or $errorOutput.Result.Length -ne 0 -or
        (Test-Path -LiteralPath $isolated)) {
        throw "Installed helper failed the isolated malformed-input contract (exit $($helper.ExitCode))."
    }
    Write-Host "Installed $Architecture ($Phase) lg-progress payload: native helper and three companion files validated; malformed stdin rejected with exit 2 and no output or data creation."
} finally {
    if (-not $helper.HasExited) { $helper.Kill(); [void]$helper.WaitForExit(10000) }
    $helper.Dispose()
}
