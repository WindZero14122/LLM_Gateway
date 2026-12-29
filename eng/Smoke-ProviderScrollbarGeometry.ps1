[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)]
    [string]$PublishDirectory,
    [switch]$CheckInterfaceLanguageOnly
)
$ErrorActionPreference = 'Stop'
$repo = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '..')).Path
$artifacts = (Resolve-Path -LiteralPath (Join-Path $repo 'artifacts')).Path
$publish = (Resolve-Path -LiteralPath $PublishDirectory).Path
$relative = [IO.Path]::GetRelativePath($artifacts, $publish)
if ($relative -eq '.' -or [IO.Path]::IsPathRooted($relative) -or
    $relative -eq '..' -or $relative.StartsWith('..\')) {
    throw 'Run only a locally built, geometry-flavored artifact from this checkout.'
}
# Reject junctions in the synthetic root or executable path. Never run an
# installed product through this driver and never use its real data.
$ancestor = Get-Item -LiteralPath $publish
while ($ancestor -and $ancestor.FullName -ne $repo) {
    if ($ancestor.Attributes -band [IO.FileAttributes]::ReparsePoint) {
        throw 'Geometry smoke path contains a junction or symbolic link.'
    }
    $ancestor = $ancestor.Parent
}
$exe = Join-Path $publish 'LLMGateway.ProviderScrollbarGeometrySmoke.exe'
$assembly = Join-Path $publish 'LLMGateway.ProviderScrollbarGeometrySmoke.dll'
foreach ($file in @($exe, $assembly)) {
    $item = Get-Item -LiteralPath $file
    if ($item.PSIsContainer -or ($item.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
        throw 'Geometry test executable and assembly must be regular files.'
    }
}

$ownedRootName = 'provider-scrollbar-geometry-run-' + [Guid]::NewGuid().ToString('N')
$fixture = Join-Path $artifacts $ownedRootName
New-Item -ItemType Directory -Path $fixture | Out-Null
$process = $null
try {
    $start = [Diagnostics.ProcessStartInfo]::new($exe)
    $start.WorkingDirectory = $publish
    $start.UseShellExecute = $false
    $start.Environment['LLMGATEWAY_GEOMETRY_SMOKE_ROOT'] = $fixture
    if ($CheckInterfaceLanguageOnly) {
        $start.Environment['LLMGATEWAY_GEOMETRY_LANGUAGE_ONLY'] = '1'
    } else {
        $start.Environment.Remove('LLMGATEWAY_GEOMETRY_LANGUAGE_ONLY') | Out-Null
    }
    $process = [Diagnostics.Process]::Start($start)
    if (-not $process -or -not $process.WaitForExit(65000)) {
        throw 'Isolated geometry window did not finish within 65 seconds.'
    }
    $result = Join-Path $fixture 'result.json'
    if (-not (Test-Path -LiteralPath $result -PathType Leaf)) {
        throw "Isolated geometry window returned no report (exit $($process.ExitCode))."
    }
    $report = Get-Content -LiteralPath $result -Raw | ConvertFrom-Json
    foreach ($measurement in $report.measurements) { Write-Host $measurement }
    if ($process.ExitCode -ne 0 -or $report.passed -ne $true) {
        throw ("Native geometry failed in '{0}': {1} {2}" -f $report.stage, $report.error, $report.detail)
    }
    if ($CheckInterfaceLanguageOnly) {
        Write-Host 'Native production MainPage language switching passed.'
    } else {
        Write-Host 'Native production MainPage geometry passed at wide and narrow widths, with the sidebar expanded and collapsed, and at the bottom.'
    }
} finally {
    if ($process) {
        if (-not $process.HasExited) {
            $process.Kill()
            if (-not $process.WaitForExit(10000)) { throw 'Geometry smoke did not stop; its scratch fixture was retained.' }
        }
        $process.Dispose()
    }
    # Do not recursively remove anything except the fresh checked worktree scratch directory.
    $owned = Get-Item -LiteralPath $fixture -Force
    if ($owned.Parent.FullName -ne $artifacts -or $owned.Name -cne $ownedRootName -or
        ($owned.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
        throw 'Geometry scratch root identity changed; it was not removed.'
    }
    if (Get-ChildItem -LiteralPath $fixture -Force -Recurse |
        Where-Object { $_.Attributes -band [IO.FileAttributes]::ReparsePoint } | Select-Object -First 1) {
        throw 'Geometry scratch tree unexpectedly contains a junction or symbolic link; it was not removed.'
    }
    Remove-Item -LiteralPath $fixture -Force -Recurse
}
