[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)]
    [string]$PublishDirectory,
    [ValidateRange(20, 300)]
    [int]$TimeoutSeconds = 90,
    [ValidateRange(0, 65535)]
    [int]$GatewayPort = 0,
    [string]$SqliteCli,
    [switch]$KeepSmokeFiles,
    [switch]$CheckRequestServiceTiers,
    [switch]$CheckProviderScrollbarEdge,
    [switch]$CheckBailianKeyGuide,
    [switch]$CheckSidebarComponents,
    [switch]$CheckProviderEditing,
    [switch]$CheckBrowserToolbarInput,
    [switch]$ExpectBrowserToolbarBackRegression
)

$ErrorActionPreference = 'Stop'
if ($CheckBailianKeyGuide -and ($env:RUNNER_ENVIRONMENT -cne 'github-hosted' -or $env:RUNNER_OS -cne 'Windows' -or
    $CheckRequestServiceTiers -or $CheckProviderScrollbarEdge -or $CheckSidebarComponents -or $CheckProviderEditing -or $CheckBrowserToolbarInput)) {
    throw 'The Bailian guide requires an exclusive GitHub-hosted Windows UI session.'
}
if (($CheckRequestServiceTiers -or $CheckProviderScrollbarEdge -or $CheckBailianKeyGuide -or $CheckSidebarComponents -or $CheckProviderEditing -or $CheckBrowserToolbarInput) -and ($env:GITHUB_ACTIONS -ne 'true' -or -not $env:RUNNER_TEMP)) {
    throw 'UI acceptance is only for the disposable GitHub Actions Windows runner.'
}
if ($CheckProviderEditing -and ($env:RUNNER_ENVIRONMENT -cne 'github-hosted' -or $env:RUNNER_OS -cne 'Windows' -or
    $CheckRequestServiceTiers -or $CheckProviderScrollbarEdge -or $CheckBailianKeyGuide -or $CheckSidebarComponents -or $CheckBrowserToolbarInput)) {
    throw 'Provider editing needs its own empty isolated profile; do not combine hosted fixture checks.'
}

if ($ExpectBrowserToolbarBackRegression -and -not $CheckBrowserToolbarInput) {
    throw 'Expected Back regression is valid only for the exclusive browser input lane.'
}
if ($CheckBrowserToolbarInput -and ($env:RUNNER_ENVIRONMENT -cne 'github-hosted' -or $env:RUNNER_OS -cne 'Windows' -or
    $CheckRequestServiceTiers -or $CheckProviderScrollbarEdge -or $CheckBailianKeyGuide -or $CheckSidebarComponents -or
    $CheckProviderEditing -or $KeepSmokeFiles)) {
    throw 'Browser input requires the exclusive disposable hosted Windows profile without retained smoke files.'
}

$repo = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path.TrimEnd('\')
$artifactsRoot = [System.IO.Path]::GetFullPath((Join-Path $repo 'artifacts')).TrimEnd('\')
$startupSmokeRoot = [System.IO.Path]::GetFullPath((Join-Path $artifactsRoot 'startup-smoke')).TrimEnd('\')

function Assert-PathIsChildOf {
    param([string]$Root, [string]$Candidate, [string]$Description)
    $relativePath = [System.IO.Path]::GetRelativePath($Root, $Candidate)
    if ([System.IO.Path]::IsPathRooted($relativePath) -or
        $relativePath -eq '..' -or
        $relativePath.StartsWith('..' + [System.IO.Path]::DirectorySeparatorChar, [System.StringComparison]::Ordinal) -or
        $relativePath.StartsWith('..' + [System.IO.Path]::AltDirectorySeparatorChar, [System.StringComparison]::Ordinal)) {
        throw "$Description must be below $Root; resolved path was $Candidate."
    }
}

function Assert-DirectoryWithoutReparsePoint {
    param([string]$Path)
    if (-not (Test-Path -LiteralPath $Path)) { return }
    $item = Get-Item -LiteralPath $Path -Force
    if (-not $item.PSIsContainer) { throw "Expected a directory at $Path." }
    if (($item.Attributes -band [System.IO.FileAttributes]::ReparsePoint) -ne 0) {
        throw "Refusing to use a reparse point in the startup smoke path: $Path"
    }
}

function Test-LoopbackPortAvailable {
    param([int]$Port)
    $listener = [System.Net.Sockets.TcpListener]::new([System.Net.IPAddress]::Loopback, $Port)
    try {
        $listener.Start()
        return $true
    } catch [System.Net.Sockets.SocketException] {
        return $false
    } finally {
        $listener.Stop()
    }
}

function Get-FreeLoopbackPort {
    $listener = [System.Net.Sockets.TcpListener]::new([System.Net.IPAddress]::Loopback, 0)
    try {
        $listener.Start()
        return ([System.Net.IPEndPoint]$listener.LocalEndpoint).Port
    } finally {
        $listener.Stop()
    }
}

function Test-LoopbackPortReady {
    param([int]$Port)
    $client = [System.Net.Sockets.TcpClient]::new()
    try {
        $pending = $client.BeginConnect([System.Net.IPAddress]::Loopback, $Port, $null, $null)
        if (-not $pending.AsyncWaitHandle.WaitOne(300)) { return $false }
        $client.EndConnect($pending)
        return $true
    } catch {
        return $false
    } finally {
        $client.Dispose()
    }
}

function Select-HostedStartupLogEvents {
    param([string[]]$Lines, [datetimeoffset]$AcceptanceStartedUtc)
    $events = @('backend_startup_failure', 'backend_shutdown_failure', 'unhandled_exception', 'application_failure')
    $types = @('AddressInUseException', 'SocketException', 'IOException', 'UnauthorizedAccessException',
        'InvalidOperationException', 'ArgumentException', 'SqliteException', 'DbUpdateException',
        'InvalidDataException', 'CryptographicException', 'Win32Exception', 'COMException',
        'OperationCanceledException', 'TaskCanceledException', 'TimeoutException', 'NullReferenceException',
        'TypeInitializationException', 'FileNotFoundException', 'NotSupportedException')
    $components = @('MainWindowBackgroundSettings', 'ElementMarkerSettings', 'SilentStartupSettings', 'ProgressCheckController')
    $accepted = 0; foreach ($line in $Lines) {
        try {
            $entry = $line | ConvertFrom-Json -ErrorAction Stop
            $utc = [datetimeoffset]::MinValue
            if ($entry.timestampUtc -is [datetimeoffset] -or $entry.timestampUtc -is [datetime]) {
                $utc = [datetimeoffset]$entry.timestampUtc
            } elseif (-not [datetimeoffset]::TryParse([string]$entry.timestampUtc, [ref]$utc)) { continue }
            if ([string]$entry.event -cnotin $events -or $utc -lt $AcceptanceStartedUtc) { continue }
            [ordered]@{
                event = [string]$entry.event
                exceptionType = if ([string]$entry.exceptionType -cin $types) { [string]$entry.exceptionType } else { 'Unclassified' }
                component = if ([string]$entry.component -cin $components) { [string]$entry.component } else { $null }
            }
            if (++$accepted -ge 12) { break }
        } catch {}
    }
}

function Write-HostedStartupFailureSummary {
    param(
        [System.Diagnostics.Process]$Process,
        [string]$ExpectedExecutable,
        [string]$SmokeRoot,
        [string]$DataDirectory,
        [int]$ExpectedPort,
        [datetimeoffset]$AcceptanceStartedUtc
    )

    # Never inspect an installed Gateway, another process, or a profile outside the
    # disposable UI runner's existing copy. Only project safe values, not raw logs.
    if ($env:GITHUB_ACTIONS -ne 'true' -or -not $env:RUNNER_TEMP -or
        -not ($CheckRequestServiceTiers -or $CheckProviderScrollbarEdge -or $CheckBailianKeyGuide -or $CheckSidebarComponents -or $CheckProviderEditing -or $CheckBrowserToolbarInput)) { return }
    Assert-PathIsChildOf -Root $startupSmokeRoot -Candidate $SmokeRoot -Description 'Hosted diagnostic root'
    Assert-PathIsChildOf -Root $SmokeRoot -Candidate $DataDirectory -Description 'Hosted diagnostic profile'
    Assert-PathIsChildOf -Root $SmokeRoot -Candidate $ExpectedExecutable -Description 'Hosted diagnostic EXE'
    if ([IO.Path]::GetFileName($SmokeRoot) -notmatch '^startup-\d+-[0-9a-f]{32}$') { return }
    Assert-DirectoryWithoutReparsePoint -Path $SmokeRoot
    Assert-DirectoryWithoutReparsePoint -Path $DataDirectory
    Assert-DirectoryWithoutReparsePoint -Path (Split-Path -Parent $ExpectedExecutable)
    $Process.Refresh()
    if ($Process.HasExited -or -not [string]::Equals($Process.MainModule.FileName, $ExpectedExecutable, [StringComparison]::OrdinalIgnoreCase)) { return }

    $summary = [ordered]@{
        acceptancePid = $Process.Id
        expectedPort = $ExpectedPort
        storedPort = $null
        pendingDefaultKey = $false
        migrationLockRows = $null
        listenerInspection = 'unavailable'
        ownedListenPorts = @()
        knownEvents = @()
    }
    $summary.pendingDefaultKey = Test-Path -LiteralPath (Join-Path $DataDirectory 'default-local-key.pending') -PathType Leaf
    $db = Get-Item -LiteralPath (Join-Path $DataDirectory 'gateway.db') -ErrorAction SilentlyContinue
    if ($db -and -not $db.PSIsContainer -and -not ($db.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
        try {
            # This fixed query is the existing synthetic seed value only; never emit arbitrary data.
            $value = Invoke-SmokeSqlite -DatabasePath $db.FullName -Query 'SELECT "Value" FROM app_settings WHERE "Key" = ''Gateway.Port'';' 2>$null
            $parsed = 0
            if ([int]::TryParse([string]$value, [ref]$parsed) -and $parsed -ge 1 -and $parsed -le 65535) {
                $summary.storedPort = $parsed
            }
        } catch {}
        try {
            $lockRows = Invoke-SmokeSqlite -DatabasePath $db.FullName -Query 'SELECT COUNT(*) FROM "__EFMigrationsLock";' 2>$null
            $parsed = 0
            if ([int]::TryParse([string]$lockRows, [ref]$parsed)) { $summary.migrationLockRows = $parsed }
        } catch {}
    }
    # Query only the copied-app PID. The cmdlet can throw if that PID has no
    # listeners; do not widen the query or claim more than that result proves.
    try {
        $summary.ownedListenPorts = @(Get-NetTCPConnection -State Listen -OwningProcess $Process.Id -ErrorAction Stop |
            Select-Object -ExpandProperty LocalPort -Unique | Sort-Object)
        $summary.listenerInspection = 'owned-pid-filtered'
    } catch { $summary.listenerInspection = 'no-results-or-unavailable' }

    $log = Get-Item -LiteralPath (Join-Path $DataDirectory 'LLMGateway-app.log') -ErrorAction SilentlyContinue
    if ($log -and -not $log.PSIsContainer -and -not ($log.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
        $summary.knownEvents = @(Select-HostedStartupLogEvents `
            -Lines @(Get-Content -LiteralPath $log.FullName -Tail 80) -AcceptanceStartedUtc $AcceptanceStartedUtc)
    }
    Write-Host ('Hosted startup diagnostics (synthetic profile only): ' + ($summary | ConvertTo-Json -Compress -Depth 4))
}

function Get-ProfileMutexName {
    param([string]$DataDirectory)
    if (-not [System.IO.Path]::IsPathFullyQualified($DataDirectory)) {
        throw 'The smoke data directory must be absolute before checking its single-instance mutex.'
    }
    $fullPath = [System.IO.Path]::GetFullPath($DataDirectory)
    $pathRoot = [System.IO.Path]::GetPathRoot($fullPath)
    if ($fullPath.Length -gt $pathRoot.Length) {
        $fullPath = $fullPath.TrimEnd([System.IO.Path]::DirectorySeparatorChar, [System.IO.Path]::AltDirectorySeparatorChar)
    }
    $identity = $fullPath.ToUpperInvariant()
    $sha256 = [System.Security.Cryptography.SHA256]::HashData([System.Text.Encoding]::UTF8.GetBytes($identity))
    $suffix = [System.Convert]::ToHexString($sha256).Substring(0, 16)
    return "Local\LLMGateway.SingleInstance.Mutex.$suffix"
}

function Assert-ProfileMutexAvailable {
    param([string]$Name)
    $mutex = $null
    try {
        $mutex = [System.Threading.Mutex]::OpenExisting($Name)
        throw "An LLM Gateway process already owns this startup smoke profile mutex ($Name)."
    } catch [System.Threading.WaitHandleCannotBeOpenedException] {
        # A fresh, unique profile has no existing instance.
    } finally {
        if ($null -ne $mutex) { $mutex.Dispose() }
    }
}

function New-SmokeProcessStartInfo {
    param(
        [string]$Executable,
        [string]$WorkingDirectory,
        [hashtable]$Variables
    )
    $startInfo = [System.Diagnostics.ProcessStartInfo]::new()
    $startInfo.FileName = $Executable
    $startInfo.WorkingDirectory = $WorkingDirectory
    $startInfo.UseShellExecute = $false
    $startInfo.CreateNoWindow = $false
    $childEnvironment = if ($startInfo.PSObject.Properties['Environment']) {
        $startInfo.Environment
    } else {
        $startInfo.EnvironmentVariables
    }
    foreach ($name in $Variables.Keys) {
        $childEnvironment[$name] = $Variables[$name]
    }
    return $startInfo
}

function Wait-ForMainWindowAndDatabase {
    param(
        [System.Diagnostics.Process]$Process,
        [string]$DatabasePath,
        [int]$Timeout
    )
    $deadline = [DateTime]::UtcNow.AddSeconds($Timeout)
    $windowHandle = [IntPtr]::Zero
    while ([DateTime]::UtcNow -lt $deadline) {
        $Process.Refresh()
        if ($Process.HasExited) {
            throw "The startup smoke process exited early with code $($Process.ExitCode). Its files are isolated under $smokeDirectory."
        }
        $windowHandle = $Process.MainWindowHandle
        if ($windowHandle -ne [IntPtr]::Zero -and (Test-Path -LiteralPath $DatabasePath -PathType Leaf)) {
            return $windowHandle
        }
        Start-Sleep -Milliseconds 250
    }
    throw "No main window and temporary database appeared within $Timeout seconds. Smoke root: $smokeDirectory"
}

function Stop-SmokeProcess {
    param([System.Diagnostics.Process]$Process)
    if ($null -eq $Process) { return }
    $Process.Refresh()
    if (-not $Process.HasExited) {
        $smokePid = $Process.Id
        $Process.Kill()
        if (-not $Process.WaitForExit(10000)) {
            throw "Could not stop smoke process PID $smokePid."
        }
        Write-Host "Stopped only the startup smoke process PID $smokePid."
    }
    $Process.Dispose()
}

function Stop-HostedSmokeProcessCleanly {
    param(
        [System.Diagnostics.Process]$Process,
        [string]$ExpectedExecutable,
        [string]$SmokeRoot,
        [hashtable]$Variables
    )
    # Only this workflow's fresh copied app can be signaled. The production
    # installer exit command uses the same unique, child-only data-root mutex.
    if ($env:GITHUB_ACTIONS -ne 'true' -or -not $env:RUNNER_TEMP -or -not ($CheckRequestServiceTiers -or $CheckProviderScrollbarEdge -or $CheckBailianKeyGuide -or $CheckSidebarComponents -or $CheckProviderEditing -or $CheckBrowserToolbarInput)) {
        throw 'Graceful smoke shutdown is only for the hosted synthetic profile.'
    }
    Assert-PathIsChildOf -Root $startupSmokeRoot -Candidate $SmokeRoot -Description 'Hosted smoke root'
    Assert-PathIsChildOf -Root $SmokeRoot -Candidate $ExpectedExecutable -Description 'Hosted smoke EXE'
    Assert-PathIsChildOf -Root $SmokeRoot -Candidate $Variables['LLMGATEWAY_DATA_DIRECTORY'] -Description 'Hosted smoke data root'
    $Process.Refresh()
    if ($Process.HasExited -or -not [string]::Equals($Process.MainModule.FileName, $ExpectedExecutable, [StringComparison]::OrdinalIgnoreCase)) {
        throw 'The owned smoke process is not running the expected isolated executable.'
    }

    $start = New-SmokeProcessStartInfo -Executable $ExpectedExecutable -WorkingDirectory (Split-Path -Parent $ExpectedExecutable) -Variables $Variables
    $start.ArgumentList.Add('/installer-shutdown')
    $shutdown = [System.Diagnostics.Process]::Start($start)
    if ($null -eq $shutdown) { throw 'The smoke shutdown command did not start.' }
    try {
        if (-not $shutdown.WaitForExit(25000) -or -not $Process.WaitForExit(15000) -or $Process.ExitCode -ne 0) {
            throw 'The isolated smoke process did not exit normally. A following launch was not attempted.'
        }
        # The installer command can lose the race opening a mutex already closed
        # by the first app. The owned first process's normal exit and subsequent
        # migration-lock check are the acceptance evidence.
        Write-Host "Isolated smoke PID $($Process.Id) exited normally (shutdown command exit $($shutdown.ExitCode))."
    } finally {
        if (-not $shutdown.HasExited) {
            $shutdown.Kill()
            [void]$shutdown.WaitForExit(10000)
        }
        $shutdown.Dispose()
    }
}

function Invoke-SmokeSqlitePython {
    param([string]$DatabasePath, [string]$Query)
    # Stdin preserves SQL quoting. Use the same fixed queries and batch rows as sqlite3.exe.
    $pythonCode = @"
import pathlib, sqlite3, sys
uri = pathlib.Path(sys.argv[1]).resolve(strict=True).as_uri() + "?mode=rw"
connection = sqlite3.connect(uri, uri=True, timeout=5, isolation_level=None)
try:
    sql = sys.stdin.read()
    start = 0
    for position, character in enumerate(sql):
        if character == ";" and sqlite3.complete_statement(sql[start:position+1]):
            for row in connection.execute(sql[start:position+1]):
                print("|".join("" if v is None else str(v) for v in row))
            start = position + 1
    if sql[start:].strip():
        for row in connection.execute(sql[start:]):
            print("|".join("" if v is None else str(v) for v in row))
finally:
    connection.close()
"@
    $Query | & $script:sqlitePythonPath -I -c $pythonCode $DatabasePath
}

function Invoke-SmokeSqlite {
    param([string]$DatabasePath, [string]$Query)
    $output = if ($script:sqlitePythonPath) {
        @(Invoke-SmokeSqlitePython -DatabasePath $DatabasePath -Query $Query)
    } else {
        @(& $script:sqliteCliPath -batch -bail -noheader -cmd '.timeout 5000' $DatabasePath $Query 2>$null)
    }
    $exitCode = $LASTEXITCODE
    if ($exitCode -ne 0) {
        throw "Temporary SQLite operation failed (exit $exitCode): $Query"
    }
    return ($output -join "`n").Trim()
}

if (-not (Test-Path -LiteralPath $artifactsRoot -PathType Container)) {
    throw "Artifacts directory does not exist: $artifactsRoot"
}
Assert-DirectoryWithoutReparsePoint -Path $repo
Assert-DirectoryWithoutReparsePoint -Path $artifactsRoot
Assert-PathIsChildOf -Root $artifactsRoot -Candidate $startupSmokeRoot -Description 'Startup smoke root'
if (Test-Path -LiteralPath $startupSmokeRoot) {
    Assert-DirectoryWithoutReparsePoint -Path $startupSmokeRoot
} else {
    New-Item -ItemType Directory -Path $startupSmokeRoot -Force | Out-Null
    Assert-DirectoryWithoutReparsePoint -Path $startupSmokeRoot
}

$publishPath = [System.IO.Path]::GetFullPath((Resolve-Path -LiteralPath $PublishDirectory).Path).TrimEnd('\')
Assert-PathIsChildOf -Root $artifactsRoot -Candidate $publishPath -Description 'Published app directory'
Assert-DirectoryWithoutReparsePoint -Path $publishPath
$appExecutable = Join-Path $publishPath 'LLMGateway.exe'
if (-not (Test-Path -LiteralPath $appExecutable -PathType Leaf)) {
    throw "Published app entry point is missing: $appExecutable"
}
if (Test-Path -LiteralPath (Join-Path $publishPath 'data')) {
    throw 'Published app directory already has a data folder; pass a clean publish output to the startup smoke.'
}
$expectedVersionProps = [xml](Get-Content -LiteralPath (Join-Path $repo 'Directory.Build.props') -Raw)
$expectedFileVersion = [string]$expectedVersionProps.Project.PropertyGroup.ProductVersionFourPart
$actualFileVersion = (Get-Item -LiteralPath $appExecutable).VersionInfo.FileVersion.Trim()
if ($actualFileVersion -ne $expectedFileVersion) {
    throw "Published app FileVersion is $actualFileVersion; expected current project version $expectedFileVersion."
}
$infrastructureAssembly = Join-Path $publishPath 'LLMGateway.Infrastructure.dll'
if (-not (Test-Path -LiteralPath $infrastructureAssembly -PathType Leaf)) {
    throw "Published infrastructure assembly is missing: $infrastructureAssembly"
}
$infrastructureBytes = [System.IO.File]::ReadAllBytes($infrastructureAssembly)
$infrastructureText = [System.Text.Encoding]::Unicode.GetString($infrastructureBytes)
if (-not $infrastructureText.Contains('LLMGATEWAY_DATA_DIRECTORY')) {
    throw 'The published infrastructure assembly lacks the temporary data-root override. Refusing to launch because it could select the real LocalApplicationData database.'
}
$appAssembly = Join-Path $publishPath 'LLMGateway.dll'
if (-not (Test-Path -LiteralPath $appAssembly -PathType Leaf)) {
    throw "Published app assembly is missing: $appAssembly"
}
$appAssemblyMetadata = [System.Text.Encoding]::ASCII.GetString([System.IO.File]::ReadAllBytes($appAssembly))
foreach ($requiredScopeMarker in @('GetObjectNames', 'DataDirectoryHashLength', 'HashData', 'ToHexString')) {
    if (-not $appAssemblyMetadata.Contains($requiredScopeMarker)) {
        throw "The published app assembly lacks profile-scoped single-instance marker $requiredScopeMarker. Rebuild before startup smoke."
    }
}
$script:sqlitePythonPath = $null
if ([string]::IsNullOrWhiteSpace($SqliteCli)) {
    $sqliteCommand = Get-Command 'sqlite3.exe' -ErrorAction SilentlyContinue
    if ($sqliteCommand) {
        $script:sqliteCliPath = $sqliteCommand.Source
    } elseif ($CheckRequestServiceTiers -or $CheckProviderScrollbarEdge -or $CheckBailianKeyGuide -or $CheckSidebarComponents -or $CheckProviderEditing -or $CheckBrowserToolbarInput) {
        $script:sqlitePythonPath = (Get-Command python.exe -CommandType Application -ErrorAction Stop | Select-Object -First 1).Source
        & $script:sqlitePythonPath -I -c 'import sqlite3'
        if ($LASTEXITCODE -ne 0) { throw 'Hosted acceptance smoke requires Python sqlite3 when sqlite3.exe is not on PATH.' }
    } else {
        throw 'sqlite3.exe is required to seed a temporary Gateway.Port after the isolated bootstrap migration. Pass -SqliteCli with its exact path.'
    }
} else {
    $script:sqliteCliPath = [System.IO.Path]::GetFullPath((Resolve-Path -LiteralPath $SqliteCli).Path)
    if ([System.IO.Path]::GetFileName($script:sqliteCliPath) -ine 'sqlite3.exe') {
        throw "The SQLite command must be sqlite3.exe: $script:sqliteCliPath"
    }
}
if (-not $script:sqlitePythonPath -and -not (Test-Path -LiteralPath $script:sqliteCliPath -PathType Leaf)) {
    throw "The SQLite command does not exist: $script:sqliteCliPath"
}
if ($GatewayPort -eq 0) { $GatewayPort = Get-FreeLoopbackPort }
if (-not (Test-LoopbackPortAvailable -Port $GatewayPort)) {
    throw "Loopback gateway port $GatewayPort is already in use. Choose another port with -GatewayPort."
}

$smokeName = "startup-$PID-$([Guid]::NewGuid().ToString('N'))"
$smokeDirectory = [System.IO.Path]::GetFullPath((Join-Path $startupSmokeRoot $smokeName))
$smokePrefix = $startupSmokeRoot + '\'
if (-not $smokeDirectory.StartsWith($smokePrefix, [System.StringComparison]::OrdinalIgnoreCase) -or
    [System.IO.Path]::GetFileName($smokeDirectory) -ne $smokeName -or
    $smokeName -notmatch '^startup-\d+-[0-9a-f]{32}$') {
    throw 'Refusing to create a smoke directory outside artifacts/startup-smoke.'
}
if (Test-Path -LiteralPath $smokeDirectory) {
    throw "The unique startup smoke directory already exists: $smokeDirectory"
}

$smokePublishDirectory = Join-Path $smokeDirectory 'publish'
$dataDirectory = Join-Path $smokeDirectory 'gateway-data'
$profileMutexName = Get-ProfileMutexName -DataDirectory $dataDirectory
Assert-ProfileMutexAvailable -Name $profileMutexName
$profileDirectory = Join-Path $smokeDirectory 'profile'
$localAppDataDirectory = Join-Path $profileDirectory 'AppData\Local'
$roamingAppDataDirectory = Join-Path $profileDirectory 'AppData\Roaming'
$codexHomeDirectory = Join-Path $smokeDirectory 'codex-home'
$tempDirectory = Join-Path $smokeDirectory 'temp'
$process = $null
$smokeDirectoryCreated = $false
$smokeProcessStopped = $true
$browserToolbarSite = $null

try {
    New-Item -ItemType Directory -Path $smokeDirectory | Out-Null
    $smokeDirectoryCreated = $true
    New-Item -ItemType Directory -Path $smokePublishDirectory, $dataDirectory, $profileDirectory, $localAppDataDirectory, $roamingAppDataDirectory, $codexHomeDirectory, $tempDirectory | Out-Null

    $sourceReparsePoint = Get-ChildItem -LiteralPath $publishPath -Force -Recurse -ErrorAction Stop |
        Where-Object { ($_.Attributes -band [System.IO.FileAttributes]::ReparsePoint) -ne 0 } |
        Select-Object -First 1
    if ($sourceReparsePoint) {
        throw "Published app tree contains a reparse point and cannot be copied safely: $($sourceReparsePoint.FullName)"
    }
    foreach ($entry in Get-ChildItem -LiteralPath $publishPath -Force) {
        Copy-Item -LiteralPath $entry.FullName -Destination $smokePublishDirectory -Recurse -Force
    }

    $smokeExecutable = Join-Path $smokePublishDirectory 'LLMGateway.exe'
    if (-not (Test-Path -LiteralPath $smokeExecutable -PathType Leaf)) {
        throw "Copied smoke app entry point is missing: $smokeExecutable"
    }

    $childVariables = @{
        'LLMGATEWAY_DATA_DIRECTORY' = $dataDirectory
        'USERPROFILE' = $profileDirectory
        'LOCALAPPDATA' = $localAppDataDirectory
        'APPDATA' = $roamingAppDataDirectory
        'CODEX_HOME' = $codexHomeDirectory
        'TEMP' = $tempDirectory
        'TMP' = $tempDirectory
        'NUGET_SCRATCH' = $tempDirectory
    }
    if ($CheckProviderEditing) {
        # The catalog fixture is the loopback upstream; never inherit a proxy for it.
        $childVariables['HTTP_PROXY'] = ''
        $childVariables['HTTPS_PROXY'] = ''
        $childVariables['ALL_PROXY'] = ''
        $childVariables['NO_PROXY'] = '127.0.0.1,localhost'
    }
    if ($CheckBrowserToolbarInput) {
        # Only the copied child uses direct loopback and its generated WebView
        # profile. Chromium DNS flags are not a hard network isolation boundary.
        $childVariables['HTTP_PROXY'] = ''
        $childVariables['HTTPS_PROXY'] = ''
        $childVariables['ALL_PROXY'] = ''
        $childVariables['NO_PROXY'] = '127.0.0.1,localhost'
        $childVariables['WEBVIEW2_USER_DATA_FOLDER'] = Join-Path $smokeDirectory 'webview-fixture'
        $childVariables['WEBVIEW2_ADDITIONAL_BROWSER_ARGUMENTS'] = '--no-proxy-server --disable-background-networking --disable-component-update --disable-sync --no-first-run --host-resolver-rules="MAP * ~NOTFOUND, EXCLUDE 127.0.0.1"'
    }
    $databasePath = Join-Path $dataDirectory 'gateway.db'

    # The first launch only runs EF migrations in this unique data root. It may
    # fail to bind its default 8317 port; this phase proves no app-startup claim.
    Assert-ProfileMutexAvailable -Name $profileMutexName
    $bootstrapStartInfo = New-SmokeProcessStartInfo -Executable $smokeExecutable -WorkingDirectory $smokePublishDirectory -Variables $childVariables
    $process = [System.Diagnostics.Process]::Start($bootstrapStartInfo)
    if ($null -eq $process) { throw 'Process.Start did not return the smoke process.' }
    Write-Host "Started isolated initialization-only bootstrap PID $($process.Id); its default-port result is not startup acceptance."
    [void](Wait-ForMainWindowAndDatabase -Process $process -DatabasePath $databasePath -Timeout $TimeoutSeconds)

    $migrationSourceRoot = Join-Path $repo 'src/LLMGateway.Infrastructure/Persistence/Migrations'
    $expectedMigrationCount = @(
        Get-ChildItem -LiteralPath $migrationSourceRoot -File -Filter '*.cs' |
            Select-String -Pattern '^\s*\[Migration\('
    ).Count
    if ($expectedMigrationCount -lt 1) { throw "No EF migration declarations found under $migrationSourceRoot" }
    $migrationDeadline = [DateTime]::UtcNow.AddSeconds($TimeoutSeconds)
    $appliedMigrationCount = -1
    while ([DateTime]::UtcNow -lt $migrationDeadline) {
        $process.Refresh()
        if ($process.HasExited) {
            throw "The isolated bootstrap process exited before database migrations completed (exit $($process.ExitCode))."
        }
        try {
            $appliedMigrationCount = [int](Invoke-SmokeSqlite -DatabasePath $databasePath -Query 'SELECT COUNT(*) FROM "__EFMigrationsHistory";')
            if ($appliedMigrationCount -eq $expectedMigrationCount) { break }
        } catch {
            # The first process may still be applying migrations. Retry read-only.
        }
        Start-Sleep -Milliseconds 350
    }
    if ($appliedMigrationCount -ne $expectedMigrationCount) {
        throw "Temporary SQLite migration count was $appliedMigrationCount; expected $expectedMigrationCount before port seeding."
    }
    if ($CheckRequestServiceTiers -or $CheckProviderScrollbarEdge -or $CheckBailianKeyGuide -or $CheckSidebarComponents -or $CheckProviderEditing -or $CheckBrowserToolbarInput) {
        # Seeing all migration history rows does not prove EF has released its
        # SQLite lock row. Killing the bootstrap in that gap can leave the next
        # launch waiting indefinitely. Never clear that lock to make CI pass.
        Stop-HostedSmokeProcessCleanly -Process $process -ExpectedExecutable $smokeExecutable -SmokeRoot $smokeDirectory -Variables $childVariables
        $lockRows = Invoke-SmokeSqlite -DatabasePath $databasePath -Query 'SELECT COUNT(*) FROM "__EFMigrationsLock";'
        if ($lockRows -cne '0') { throw 'The exited smoke bootstrap left a SQLite migration lock; refusing to start acceptance.' }
        Write-Host 'The isolated smoke bootstrap released its SQLite migration lock before seeding.'
        $process.Dispose()
    } else {
        Stop-SmokeProcess -Process $process
    }
    $process = $null
    Write-Host "Initialization-only phase completed $appliedMigrationCount migrations in the unique temporary database."

    $portSettingSql = "INSERT INTO app_settings (`"Key`", `"Value`", `"UpdatedAtUtc`") VALUES ('Gateway.Port', '$GatewayPort', datetime('now')) ON CONFLICT(`"Key`") DO UPDATE SET `"Value`"=excluded.`"Value`", `"UpdatedAtUtc`"=excluded.`"UpdatedAtUtc`";"
    [void](Invoke-SmokeSqlite -DatabasePath $databasePath -Query $portSettingSql)
    $storedGatewayPort = Invoke-SmokeSqlite -DatabasePath $databasePath -Query 'SELECT "Value" FROM app_settings WHERE "Key" = ''Gateway.Port'';'
    if ($storedGatewayPort -ne [string]$GatewayPort) {
        throw "Temporary database contains Gateway.Port '$storedGatewayPort', expected '$GatewayPort'."
    }
    Write-Host "Seeded only the isolated smoke database with Gateway.Port=$GatewayPort."

    if ($CheckRequestServiceTiers) {
        . (Join-Path $PSScriptRoot 'Smoke-RequestServiceTiers.ps1')
        Add-SmokeRequestServiceTierRows -DatabasePath $databasePath
    }

    if ($CheckProviderScrollbarEdge) {
        . (Join-Path $PSScriptRoot 'Smoke-ProviderScrollbarEdge.ps1')
        Add-SmokeProviderScrollbarRows -DatabasePath $databasePath
    }

    if ($CheckBailianKeyGuide) {
        . (Join-Path $PSScriptRoot 'Smoke-BailianKeyGuide.ps1')
        Add-SmokeBailianKeyFixture -DatabasePath $databasePath -DataDirectory $dataDirectory
    }

    if ($CheckSidebarComponents) {
        . (Join-Path $PSScriptRoot 'Smoke-SidebarComponents.ps1')
        Assert-SmokeSidebarFixtureReady -DatabasePath $databasePath
    }
    if ($CheckProviderEditing) {
        . (Join-Path $PSScriptRoot 'Smoke-ProviderEditing.ps1')
        Add-SmokeProviderEditingFixture -DatabasePath $databasePath
    }

    if ($CheckBrowserToolbarInput) {
        . (Join-Path $PSScriptRoot 'Smoke-BrowserToolbarInput.ps1')
        $browserToolbarSite = New-SmokeBrowserToolbarBookmarkSite -SmokeRoot $smokeDirectory -DataDirectory $dataDirectory -DatabasePath $databasePath
    }

    Assert-ProfileMutexAvailable -Name $profileMutexName
    if (-not (Test-LoopbackPortAvailable -Port $GatewayPort)) {
        throw "Loopback gateway port $GatewayPort became occupied before startup acceptance."
    }
    $acceptanceStartInfo = New-SmokeProcessStartInfo -Executable $smokeExecutable -WorkingDirectory $smokePublishDirectory -Variables $childVariables
    $acceptanceStartedUtc = [datetimeoffset]::UtcNow
    $process = [System.Diagnostics.Process]::Start($acceptanceStartInfo)
    if ($null -eq $process) { throw 'Process.Start did not return the startup acceptance process.' }
    Write-Host "Started isolated startup acceptance PID $($process.Id) on temporary port $GatewayPort."

    $windowHandle = Wait-ForMainWindowAndDatabase -Process $process -DatabasePath $databasePath -Timeout $TimeoutSeconds
    $deadline = [DateTime]::UtcNow.AddSeconds($TimeoutSeconds)
    $gatewayReady = $false
    while ([DateTime]::UtcNow -lt $deadline) {
        $process.Refresh()
        if ($process.HasExited) {
            throw "The startup acceptance process exited early with code $($process.ExitCode). Smoke root: $smokeDirectory"
        }
        $gatewayReady = Test-LoopbackPortReady -Port $GatewayPort
        if ($gatewayReady) { break }
        Start-Sleep -Milliseconds 350
    }
    if ($windowHandle -eq [IntPtr]::Zero) { throw "No main window appeared within $TimeoutSeconds seconds. Smoke root: $smokeDirectory" }
    if (-not $gatewayReady) {
        try {
            Write-HostedStartupFailureSummary -Process $process -ExpectedExecutable $smokeExecutable `
                -SmokeRoot $smokeDirectory -DataDirectory $dataDirectory -ExpectedPort $GatewayPort `
                -AcceptanceStartedUtc $acceptanceStartedUtc
        } catch {
            Write-Host 'Hosted startup diagnostics unavailable; no raw diagnostics exported.'
        }
        throw "Gateway port $GatewayPort did not accept a local connection within $TimeoutSeconds seconds."
    }

    if ($CheckRequestServiceTiers) {
        Assert-SmokeRequestServiceTiers -WindowHandle $windowHandle -ProcessId $process.Id
    }

    if ($CheckProviderScrollbarEdge) {
        Assert-SmokeProviderScrollbarFixtureRows -DatabasePath $databasePath -Phase 'app ready'
        try {
            Assert-SmokeProviderViewportScroll -WindowHandle $windowHandle -ProcessId $process.Id
        } catch {
            try {
                Write-HostedStartupFailureSummary -Process $process -ExpectedExecutable $smokeExecutable `
                    -SmokeRoot $smokeDirectory -DataDirectory $dataDirectory -ExpectedPort $GatewayPort `
                    -AcceptanceStartedUtc $acceptanceStartedUtc
            } catch {
                Write-Host 'Hosted provider diagnostics unavailable; no raw diagnostics exported.'
            }
            throw
        }
    }

    if ($CheckBailianKeyGuide) {
        Assert-SmokeBailianKeyGuide -WindowHandle $windowHandle -ProcessId $process.Id -DatabasePath $databasePath -Port $GatewayPort
    }

    if ($CheckSidebarComponents) {
        $helperPath = Join-Path $smokePublishDirectory 'lg-progress.exe'
        Assert-PathIsChildOf -Root $smokeDirectory -Candidate $helperPath -Description 'Sidebar helper'
        Assert-SmokeSidebarComponents -ProcessId $process.Id -DatabasePath $databasePath -HelperPath $helperPath -Variables $childVariables
        Stop-HostedSmokeProcessCleanly -Process $process -ExpectedExecutable $smokeExecutable -SmokeRoot $smokeDirectory -Variables $childVariables
        $process.Dispose()
        $process = $null
        Assert-ProfileMutexAvailable -Name $profileMutexName
        if (-not (Test-LoopbackPortAvailable -Port $GatewayPort)) { throw 'The isolated sidebar listener did not stop.' }
        $process = [System.Diagnostics.Process]::Start((New-SmokeProcessStartInfo -Executable $smokeExecutable -WorkingDirectory $smokePublishDirectory -Variables $childVariables))
        if ($null -eq $process) { throw 'Could not restart the isolated sidebar candidate.' }
        [void](Wait-ForMainWindowAndDatabase -Process $process -DatabasePath $databasePath -Timeout $TimeoutSeconds)
        Assert-SmokeSidebarComponents -ProcessId $process.Id -DatabasePath $databasePath -HelperPath $helperPath -Variables $childVariables -AfterRestart
    }

    if ($CheckProviderEditing) {
        Assert-SmokeProviderEditing -WindowHandle $windowHandle -ProcessId $process.Id -DatabasePath $databasePath -SmokeRoot $smokeDirectory
    }

    if ($CheckBrowserToolbarInput) {
        $observedBackRegression = $false
        try {
            Assert-SmokeBrowserToolbarInput -Process $process -SmokeRoot $smokeDirectory -DataDirectory $dataDirectory -ExpectedExecutable $smokeExecutable -ChildVariables $childVariables -Site $browserToolbarSite -BackOnly:$ExpectBrowserToolbarBackRegression
        } catch {
            # This exact timeout is only raised after the fixture has physically
            # sent Back, moved into the uncovered WebView, and received the
            # middle page's activation. All setup/geometry or input failures
            # must still fail the baseline job rather than masquerade as repro.
            if (-not $ExpectBrowserToolbarBackRegression -or
                $_.Exception.Message -cne 'Browser toolbar fixture stopped at: toolbar collapses after Back and mouse-only leave.') {
                throw
            }
            $observedBackRegression = $true
        }
        if ($ExpectBrowserToolbarBackRegression -and -not $observedBackRegression) {
            throw 'The exact released baseline did not reproduce the post-Back toolbar hold.'
        }
        if ($observedBackRegression) { Write-Host 'Baseline reproduced the exact post-navigation Back toolbar hold.' }
        Stop-HostedSmokeProcessCleanly -Process $process -ExpectedExecutable $smokeExecutable -SmokeRoot $smokeDirectory -Variables $childVariables
        $process.Dispose()
        $process = $null
        return
    }

    $databaseInfo = Get-Item -LiteralPath $databasePath
    Write-Host "Startup smoke passed: PID $($process.Id), main window '$($process.MainWindowTitle)', isolated gateway port $GatewayPort, temporary database $databasePath ($($databaseInfo.Length) bytes)."
} finally {
    if ($null -ne $process) {
        try {
            $process.Refresh()
            if (-not $process.HasExited) {
                if ($CheckBrowserToolbarInput -and -not [string]::Equals($process.MainModule.FileName, $smokeExecutable, [StringComparison]::OrdinalIgnoreCase)) {
                    throw 'Browser startup cleanup refused a process outside the copied fixture.'
                }
                $smokePid = $process.Id
                $process.Kill()
                if (-not $process.WaitForExit(10000)) {
                    throw "Could not stop smoke process PID $smokePid."
                }
                Write-Host "Stopped only the startup smoke process PID $smokePid."
            }
        } catch {
            $smokeProcessStopped = $false
            Write-Warning "Could not stop only the startup smoke process: $($_.Exception.Message)"
        } finally {
            $process.Dispose()
        }
    }

    if ($null -ne $browserToolbarSite) {
        $browserToolbarSite.Dispose()
        $browserToolbarSite = $null
    }

    if (-not $smokeProcessStopped -and $smokeDirectoryCreated -and (Test-Path -LiteralPath $smokeDirectory)) {
        Write-Warning "Startup smoke files retained because its process may still be running: $smokeDirectory"
    } elseif ($KeepSmokeFiles -and $smokeDirectoryCreated -and (Test-Path -LiteralPath $smokeDirectory)) {
        Write-Host "Startup smoke files retained at: $smokeDirectory"
    } elseif ($smokeDirectoryCreated -and (Test-Path -LiteralPath $smokeDirectory)) {
        try {
            Assert-DirectoryWithoutReparsePoint -Path $artifactsRoot
            Assert-DirectoryWithoutReparsePoint -Path $startupSmokeRoot
            Assert-DirectoryWithoutReparsePoint -Path $smokeDirectory
            $resolvedSmokeRoot = (Resolve-Path -LiteralPath $startupSmokeRoot).Path.TrimEnd('\')
            $resolvedSmokeDirectory = (Resolve-Path -LiteralPath $smokeDirectory).Path.TrimEnd('\')
            if (-not $resolvedSmokeDirectory.StartsWith(($resolvedSmokeRoot + '\'), [System.StringComparison]::OrdinalIgnoreCase) -or
                [System.IO.Path]::GetFileName($resolvedSmokeDirectory) -ne $smokeName) {
                throw "Resolved smoke path is outside the expected root: $resolvedSmokeDirectory"
            }
            $nestedReparsePoint = Get-ChildItem -LiteralPath $resolvedSmokeDirectory -Force -Recurse -ErrorAction Stop |
                Where-Object { ($_.Attributes -band [System.IO.FileAttributes]::ReparsePoint) -ne 0 } |
                Select-Object -First 1
            if ($nestedReparsePoint) {
                throw "Smoke tree contains a reparse point: $($nestedReparsePoint.FullName)"
            }
            Remove-Item -LiteralPath $resolvedSmokeDirectory -Recurse -Force
        } catch {
            Write-Warning "Startup smoke cleanup skipped: $($_.Exception.Message)"
        }
    }
}
