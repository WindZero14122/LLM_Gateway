[CmdletBinding(SupportsShouldProcess = $true, ConfirmImpact = 'High')]
param(
    [Parameter(Mandatory = $true)]
    [string] $InstallDirectory,

    [string] $SourceDirectory = $(if ([string]::IsNullOrWhiteSpace($env:LOCALAPPDATA)) { '' } else { Join-Path $env:LOCALAPPDATA 'LLMGateway' }),

    [ValidateSet('Migrate', 'RepairMarker')]
    [string] $Action = 'Migrate'
)

$ErrorActionPreference = 'Stop'
$markerName = 'data-directory-migration.json'
$markerSchemaVersion = 1
$sqliteAssemblies = @(
    'SQLitePCLRaw.core.dll',
    'SQLitePCLRaw.provider.e_sqlite3.dll',
    'SQLitePCLRaw.batteries_v2.dll',
    'Microsoft.Data.Sqlite.dll'
)

function Get-NormalizedPath([string] $Path) {
    if ([string]::IsNullOrWhiteSpace($Path) -or -not [IO.Path]::IsPathRooted($Path)) {
        throw 'SourceDirectory and InstallDirectory must be absolute paths.'
    }

    $fullPath = [IO.Path]::GetFullPath($Path)
    $rootPath = [IO.Path]::GetPathRoot($fullPath)
    if ($fullPath.Length -gt $rootPath.Length) {
        $fullPath = $fullPath.TrimEnd([IO.Path]::DirectorySeparatorChar, [IO.Path]::AltDirectorySeparatorChar)
    }
    return $fullPath
}

function Test-PathWithin([string] $Parent, [string] $Candidate) {
    $relative = [IO.Path]::GetRelativePath($Parent, $Candidate)
    return -not [IO.Path]::IsPathRooted($relative) -and
        $relative -ne '.' -and
        $relative -ne '..' -and
        -not $relative.StartsWith('..' + [IO.Path]::DirectorySeparatorChar, [StringComparison]::OrdinalIgnoreCase) -and
        -not $relative.StartsWith('..' + [IO.Path]::AltDirectorySeparatorChar, [StringComparison]::OrdinalIgnoreCase)
}

function Assert-GatewayStopped {
    $running = @(Get-Process -ErrorAction SilentlyContinue | Where-Object { $_.ProcessName -match '^LLMGateway(\.|$)' })
    if ($running.Count -gt 0) {
        $processList = ($running | ForEach-Object { "$($_.ProcessName) (PID $($_.Id))" }) -join ', '
        throw "Stop all LLM Gateway processes before migrating data. Running processes: $processList"
    }
}

function Initialize-ApplicationSqlite([string] $Directory) {
    if ($PSVersionTable.PSVersion.Major -lt 7 -or [Environment]::Version.Major -lt 8) {
        throw 'Run this script with PowerShell 7 on .NET 8 or later (pwsh). It uses the SQLite assemblies shipped beside the Gateway.'
    }

    foreach ($name in $sqliteAssemblies) {
        $path = Join-Path $Directory $name
        if (-not (Test-Path -LiteralPath $path -PathType Leaf)) {
            throw "The SQLite runtime assembly '$name' is missing from the application directory. Use the matching installed Gateway folder."
        }
    }

    $nativePath = Join-Path $Directory 'e_sqlite3.dll'
    if (-not (Test-Path -LiteralPath $nativePath -PathType Leaf)) {
        throw "The SQLite native library is missing from '$Directory'. Use the matching installed Gateway folder."
    }

    # SQLitePCLRaw loads e_sqlite3 by DLL name. Search the selected app's own
    # runtime first; no separate sqlite3 installation is needed.
    $env:PATH = $Directory + [IO.Path]::PathSeparator + $env:PATH
    foreach ($name in $sqliteAssemblies) {
        Add-Type -Path (Join-Path $Directory $name)
    }
    [SQLitePCL.Batteries_V2]::Init()
}

function New-SqliteConnectionString([string] $DatabasePath, [string] $ModeName) {
    $builder = [Microsoft.Data.Sqlite.SqliteConnectionStringBuilder]::new()
    $builder.DataSource = $DatabasePath
    $builder.Mode = [Enum]::Parse([Microsoft.Data.Sqlite.SqliteOpenMode], $ModeName)
    # Backup sources and staging targets must release every SQLite handle before
    # the containing directory is atomically moved into its final location.
    $builder.Pooling = $false
    return $builder.ConnectionString
}

function Invoke-SqliteIntegrityCheck([string] $DatabasePath) {
    $connection = $null
    $command = $null
    try {
        $connection = [Microsoft.Data.Sqlite.SqliteConnection]::new((New-SqliteConnectionString $DatabasePath 'ReadOnly'))
        $connection.Open()
        $command = $connection.CreateCommand()
        $command.CommandText = 'PRAGMA integrity_check;'
        $result = [string] $command.ExecuteScalar()
        if ($result -ne 'ok') {
            throw "SQLite integrity_check failed for '$DatabasePath'."
        }
    }
    finally {
        if ($null -ne $command) { $command.Dispose() }
        if ($null -ne $connection) { $connection.Dispose() }
    }
}

function New-SqliteBackup([string] $SourceDatabase, [string] $DestinationDatabase) {
    $source = $null
    $destination = $null
    try {
        $source = [Microsoft.Data.Sqlite.SqliteConnection]::new((New-SqliteConnectionString $SourceDatabase 'ReadOnly'))
        $source.Open()
        $destination = [Microsoft.Data.Sqlite.SqliteConnection]::new((New-SqliteConnectionString $DestinationDatabase 'ReadWriteCreate'))
        $destination.Open()
        $source.BackupDatabase($destination)
    }
    finally {
        if ($null -ne $destination) { $destination.Dispose() }
        if ($null -ne $source) { $source.Dispose() }
    }
}

function Get-SourceFiles([string] $Root) {
    $pending = [Collections.Generic.Stack[string]]::new()
    $pending.Push($Root)
    while ($pending.Count -gt 0) {
        $directory = $pending.Pop()
        foreach ($entry in [IO.Directory]::EnumerateFileSystemEntries($directory)) {
            $attributes = [IO.File]::GetAttributes($entry)
            if (($attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0) {
                throw "Migration stopped because the source contains a reparse point: '$entry'."
            }

            if (($attributes -band [IO.FileAttributes]::Directory) -ne 0) {
                $pending.Push($entry)
            }
            else {
                $entry
            }
        }
    }
}

function Assert-OwnedStageForCleanup([string] $Stage, [string] $Target) {
    $targetParent = [IO.Path]::GetFullPath([IO.Path]::GetDirectoryName($Target))
    $stageParent = [IO.Path]::GetFullPath([IO.Path]::GetDirectoryName($Stage))
    $pathComparison = if ([IO.Path]::DirectorySeparatorChar -eq '\') { [StringComparison]::OrdinalIgnoreCase } else { [StringComparison]::Ordinal }
    $namePattern = '^' + [Regex]::Escape([IO.Path]::GetFileName($Target)) + '\.migrate-[0-9a-f]{32}$'
    if (-not [string]::Equals($targetParent, $stageParent, $pathComparison) -or
        [IO.Path]::GetFileName($Stage) -notmatch $namePattern) {
        throw 'The staging path does not match this migration operation.'
    }

    $pending = [Collections.Generic.Stack[string]]::new()
    $pending.Push($Stage)
    while ($pending.Count -gt 0) {
        foreach ($entry in [IO.Directory]::EnumerateFileSystemEntries($pending.Pop())) {
            $attributes = [IO.File]::GetAttributes($entry)
            if (($attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0) {
                throw 'The staging tree contains a reparse point.'
            }
            if (($attributes -band [IO.FileAttributes]::Directory) -ne 0) {
                $pending.Push($entry)
            }
        }
    }
}

function Test-SourceRootReference([string] $Text, [string[]] $Needles) {
    foreach ($needle in $Needles) {
        if ($needle.Length -gt 0 -and $Text.IndexOf($needle, [StringComparison]::OrdinalIgnoreCase) -ge 0) {
            return $true
        }
    }

    return $false
}

function Get-PathVariants([string] $Path) {
    return @(
        $Path,
        $Path.Replace('\', '/'),
        $Path.Replace('\', '\\'),
        $Path.Replace('/', '\\')
    ) | Select-Object -Unique
}

function Assert-NoCatalogReference([string] $Source) {
    $codexHome = $env:CODEX_HOME
    if ([string]::IsNullOrWhiteSpace($codexHome)) {
        if ([string]::IsNullOrWhiteSpace($env:USERPROFILE)) { return }
        $codexHome = Join-Path $env:USERPROFILE '.codex'
    }
    if (-not [IO.Path]::IsPathFullyQualified($codexHome)) {
        throw 'CODEX_HOME is not absolute, so the managed model_catalog_json reference cannot be checked safely.'
    }

    $configPath = Join-Path ([IO.Path]::GetFullPath($codexHome)) 'config.toml'
    if (-not (Test-Path -LiteralPath $configPath -PathType Leaf)) { return }

    $config = [IO.File]::ReadAllText($configPath, [Text.UTF8Encoding]::new($false, $true))
    foreach ($line in ($config -split "`r?`n")) {
        if ($line -match '^\s*model_catalog_json\s*=\s*(?<value>.*)$' -and
            (Test-SourceRootReference $Matches.value (Get-PathVariants $Source))) {
            throw 'Codex model_catalog_json points into the old data directory. Restore the Gateway Codex integration or update this path, run the migration, then reconnect Codex to write a fresh managed catalog path. The script does not rewrite the Codex config.'
        }
    }
}

function Copy-DataFiles([string] $Source, [string] $Stage, [string] $Target) {
    $sourceVariants = Get-PathVariants $Source
    $targetVariants = Get-PathVariants $Target
    $textExtensions = @('.json', '.jsonc', '.json5', '.toml', '.txt', '.md', '.yaml', '.yml', '.xml', '.ini', '.cfg', '.conf', '.ps1', '.cmd', '.bat')

    foreach ($file in Get-SourceFiles $Source) {
        $relative = [IO.Path]::GetRelativePath($Source, $file)
        if ([IO.Path]::IsPathRooted($relative) -or $relative -eq '..' -or
            $relative.StartsWith('..' + [IO.Path]::DirectorySeparatorChar, [StringComparison]::OrdinalIgnoreCase) -or
            $relative.StartsWith('..' + [IO.Path]::AltDirectorySeparatorChar, [StringComparison]::OrdinalIgnoreCase)) {
            throw "A source entry resolved outside the selected data directory: '$file'."
        }

        $rootFileName = [IO.Path]::GetFileName($relative)
        if ($relative -eq 'gateway.db' -or
            $relative -eq 'gateway.db-wal' -or
            $relative -eq 'gateway.db-shm' -or
            $relative -eq 'gateway.db-journal' -or
            $rootFileName -eq $markerName -or
            $rootFileName.StartsWith($markerName + '.', [StringComparison]::OrdinalIgnoreCase)) {
            continue
        }

        $destination = Join-Path $Stage $relative
        $destinationParent = [IO.Path]::GetDirectoryName($destination)
        if (-not [string]::IsNullOrWhiteSpace($destinationParent)) {
            [void][IO.Directory]::CreateDirectory($destinationParent)
        }

        $extension = [IO.Path]::GetExtension($file)
        if ($textExtensions -contains $extension.ToLowerInvariant()) {
            $text = [IO.File]::ReadAllText($file, [Text.UTF8Encoding]::new($false, $true))
            $hasOldRootReference = Test-SourceRootReference $text $sourceVariants
            if ($hasOldRootReference) {
                if ($rootFileName -ne 'models.json') {
                    throw "Migration stopped because '$relative' contains a reference to the old data directory that this tool does not rewrite."
                }

                foreach ($index in 0..($sourceVariants.Count - 1)) {
                    $text = $text.Replace($sourceVariants[$index], $targetVariants[$index], [StringComparison]::OrdinalIgnoreCase)
                }
                try {
                    $parsed = [System.Text.Json.JsonDocument]::Parse($text)
                    $parsed.Dispose()
                }
                catch {
                    throw "Migration stopped because '$relative' is not valid JSON after updating its data-directory references."
                }
                if (Test-SourceRootReference $text $sourceVariants) {
                    throw "Migration stopped because '$relative' still contains an unhandled reference to the old data directory."
                }
            }

            [IO.File]::WriteAllText($destination, $text, [Text.UTF8Encoding]::new($false))
        }
        else {
            [IO.File]::Copy($file, $destination, $false)
        }
    }
}

function Write-MigrationMarker([string] $Source, [string] $Target, [bool] $Overwrite) {
    $markerPath = Join-Path $Source $markerName
    $temporaryMarker = $markerPath + '.' + [Guid]::NewGuid().ToString('N') + '.tmp'
    $payload = [ordered]@{
        schemaVersion = $markerSchemaVersion
        sourceDirectory = $Source
        targetDirectory = $Target
        migratedAtUtc = [DateTimeOffset]::UtcNow.ToString('O')
    } | ConvertTo-Json -Depth 3

    try {
        [IO.File]::WriteAllText($temporaryMarker, $payload + [Environment]::NewLine, [Text.UTF8Encoding]::new($false))
        [IO.File]::Move($temporaryMarker, $markerPath, $Overwrite)
    }
    finally {
        if (Test-Path -LiteralPath $temporaryMarker) {
            Remove-Item -LiteralPath $temporaryMarker -Force
        }
    }
}

    $install = Get-NormalizedPath $InstallDirectory
$source = Get-NormalizedPath $SourceDirectory
$target = Get-NormalizedPath (Join-Path $install 'data')
$sourceDatabase = Join-Path $source 'gateway.db'
$targetDatabase = Join-Path $target 'gateway.db'
$markerPath = Join-Path $source $markerName
$pathComparison = if ([IO.Path]::DirectorySeparatorChar -eq '\') { [StringComparison]::OrdinalIgnoreCase } else { [StringComparison]::Ordinal }

if (-not [string]::IsNullOrWhiteSpace($env:LLMGATEWAY_DATA_DIRECTORY)) {
    throw 'Unset LLMGATEWAY_DATA_DIRECTORY before using the offline migration tool. The process override takes precedence over migration markers.'
}
if ([string]::IsNullOrWhiteSpace($env:LOCALAPPDATA)) {
    throw 'LOCALAPPDATA is unavailable; the canonical legacy Gateway data path cannot be verified.'
}
$canonicalSource = Get-NormalizedPath (Join-Path $env:LOCALAPPDATA 'LLMGateway')
if (-not [string]::Equals($source, $canonicalSource, $pathComparison)) {
    throw 'Only the canonical %LOCALAPPDATA%\LLMGateway source is supported. A custom source would not be selected by the default provider marker.'
}

if (-not (Test-Path -LiteralPath $install -PathType Container)) {
    throw "The selected Gateway installation directory does not exist: '$install'."
}
if (-not (Test-Path -LiteralPath (Join-Path $install 'LLMGateway.exe') -PathType Leaf)) {
    throw "The selected installation folder does not contain LLMGateway.exe: '$install'."
}
if (([IO.File]::GetAttributes($install) -band [IO.FileAttributes]::ReparsePoint) -ne 0) {
    throw 'The selected install directory is a reparse point. Select the resolved installation folder.'
}
if (-not (Test-Path -LiteralPath $source -PathType Container)) {
    throw "The legacy data directory does not exist: '$source'."
}
if (([IO.File]::GetAttributes($source) -band [IO.FileAttributes]::ReparsePoint) -ne 0) {
    throw 'The selected source directory is a reparse point. Select the resolved legacy data folder.'
}
if ([string]::Equals($source, $target, $pathComparison) -or (Test-PathWithin $source $target) -or (Test-PathWithin $target $source)) {
    throw 'The source and target directories overlap. Select the matching Gateway installation and legacy data folders.'
}
if (-not (Test-Path -LiteralPath $sourceDatabase -PathType Leaf)) {
    throw "The legacy SQLite database was not found at '$sourceDatabase'. No migration was performed."
}

Assert-GatewayStopped
if ($Action -eq 'Migrate') {
    Assert-NoCatalogReference $source
}
Initialize-ApplicationSqlite $install

switch ($Action) {
    'Migrate' {
        if (Test-Path -LiteralPath $markerPath) {
            throw "A migration marker already exists at '$markerPath'. Use -Action RepairMarker after verifying the target."
        }
        if (Test-Path -LiteralPath $target) {
            throw "The target already exists at '$target'. The tool never merges or overwrites an existing data directory."
        }

        Invoke-SqliteIntegrityCheck $sourceDatabase
        if (-not $PSCmdlet.ShouldProcess($target, "Create an offline SQLite backup and copy data from '$source'")) { return }

        $stage = $target + '.migrate-' + [Guid]::NewGuid().ToString('N')
        $stageCreated = $false
        try {
            if (Test-Path -LiteralPath $stage) {
                throw 'The generated staging path already exists; no files were changed.'
            }
            [void][IO.Directory]::CreateDirectory($stage)
            $stageCreated = $true
            $stagedDatabase = Join-Path $stage 'gateway.db'
            New-SqliteBackup $sourceDatabase $stagedDatabase
            Invoke-SqliteIntegrityCheck $stagedDatabase
            Copy-DataFiles $source $stage $target

            if (Test-Path -LiteralPath $target) {
                throw "The target appeared while migration was running: '$target'."
            }
            [IO.Directory]::Move($stage, $target)

            # The source database and every source file remain untouched. If marker
            # creation fails, the app keeps using the legacy root; run RepairMarker.
            Write-MigrationMarker $source $target $false
            Write-Output "Migration complete. The old data remains at '$source'; the Gateway will use '$target'."
        }
        finally {
            if ($stageCreated -and (Test-Path -LiteralPath $stage)) {
                try {
                    if (-not (Test-Path -LiteralPath $stage -PathType Container)) {
                        throw 'The generated staging path is no longer a directory.'
                    }
                    Assert-OwnedStageForCleanup $stage $target
                    Remove-Item -LiteralPath $stage -Recurse -Force
                }
                catch {
                    Write-Warning "The staging directory was preserved because safe ownership could not be verified: '$stage'. $($_.Exception.Message)"
                }
            }
        }
    }

    'RepairMarker' {
        if (-not (Test-Path -LiteralPath $targetDatabase -PathType Leaf)) {
            throw "The target database is missing at '$targetDatabase'; the migration marker was not changed."
        }
        Invoke-SqliteIntegrityCheck $sourceDatabase
        Invoke-SqliteIntegrityCheck $targetDatabase
        if (-not $PSCmdlet.ShouldProcess($markerPath, "Activate the verified target '$target' while preserving the legacy source")) { return }
        Write-MigrationMarker $source $target $true
        Write-Output "The target marker was repaired. The legacy data remains at '$source'."
    }
}
