function Invoke-ProjectScopedCommand {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory = $true)]
        [string]$RepositoryRoot,
        [Parameter(Mandatory = $true)]
        [string]$FilePath,
        [Parameter(Mandatory = $true)]
        [string[]]$ArgumentList,
        [switch]$KeepTemporaryDirectory
    )

    $ErrorActionPreference = 'Stop'
    $repositoryPath = [System.IO.Path]::GetFullPath($RepositoryRoot).TrimEnd('\')
    $artifactsRoot = [System.IO.Path]::GetFullPath((Join-Path $repositoryPath 'artifacts')).TrimEnd('\')
    $tempRoot = [System.IO.Path]::GetFullPath((Join-Path $artifactsRoot 'process-temp')).TrimEnd('\')

    function Assert-PathBelowRoot {
        param([string]$Root, [string]$Candidate, [string]$Description)
        $relativePath = [System.IO.Path]::GetRelativePath($Root, $Candidate)
        if ([System.IO.Path]::IsPathRooted($relativePath) -or
            $relativePath -eq '..' -or
            $relativePath.StartsWith('..' + [System.IO.Path]::DirectorySeparatorChar, [System.StringComparison]::Ordinal) -or
            $relativePath.StartsWith('..' + [System.IO.Path]::AltDirectorySeparatorChar, [System.StringComparison]::Ordinal)) {
            throw "$Description must be below $Root; resolved path was $Candidate."
        }
    }

    function Assert-SafeDirectory {
        param([string]$Path)
        if (-not (Test-Path -LiteralPath $Path)) { return }
        $directory = Get-Item -LiteralPath $Path -Force
        if (-not $directory.PSIsContainer) { throw "Expected a directory at $Path." }
        if (($directory.Attributes -band [System.IO.FileAttributes]::ReparsePoint) -ne 0) {
            throw "Refusing to use a reparse point as a project temporary directory: $Path"
        }
    }

    Assert-PathBelowRoot -Root $repositoryPath -Candidate $artifactsRoot -Description 'Artifacts root'
    if (Test-Path -LiteralPath $repositoryPath) { Assert-SafeDirectory -Path $repositoryPath }
    if (-not (Test-Path -LiteralPath $artifactsRoot)) {
        New-Item -ItemType Directory -Path $artifactsRoot -Force | Out-Null
    }
    Assert-SafeDirectory -Path $artifactsRoot

    if (Test-Path -LiteralPath $tempRoot) {
        Assert-SafeDirectory -Path $tempRoot
    } else {
        New-Item -ItemType Directory -Path $tempRoot -Force | Out-Null
        Assert-SafeDirectory -Path $tempRoot
    }

    $tempName = "process-$PID-$([Guid]::NewGuid().ToString('N'))"
    $tempDirectory = [System.IO.Path]::GetFullPath((Join-Path $tempRoot $tempName))
    $tempPrefix = $tempRoot + '\'
    if (-not $tempDirectory.StartsWith($tempPrefix, [System.StringComparison]::OrdinalIgnoreCase) -or
        [System.IO.Path]::GetFileName($tempDirectory) -ne $tempName -or
        $tempName -notmatch '^process-\d+-[0-9a-f]{32}$') {
        throw 'Refusing to create a temporary directory outside artifacts/process-temp.'
    }
    if (Test-Path -LiteralPath $tempDirectory) {
        throw "The unique temporary directory already exists: $tempDirectory"
    }

    $previousEnvironment = @{}
    $environmentNames = @('TEMP', 'TMP', 'TMPDIR', 'NUGET_SCRATCH', 'LLMGATEWAY_DATA_DIRECTORY')
    foreach ($name in $environmentNames) {
        $previousEnvironment[$name] = [System.Environment]::GetEnvironmentVariable($name, 'Process')
    }
    $isDotnetTest = [System.IO.Path]::GetFileNameWithoutExtension($FilePath) -ieq 'dotnet' -and
        $ArgumentList.Count -gt 0 -and
        $ArgumentList[0] -ieq 'test'
    $testDataDirectory = Join-Path $tempDirectory 'data'
    $commandExitCode = $null
    $temporaryDirectoryCreated = $false

    try {
        New-Item -ItemType Directory -Path $tempDirectory | Out-Null
        $temporaryDirectoryCreated = $true
        Assert-SafeDirectory -Path $tempDirectory
        foreach ($name in @('TEMP', 'TMP', 'TMPDIR', 'NUGET_SCRATCH')) {
            [System.Environment]::SetEnvironmentVariable($name, $tempDirectory, 'Process')
        }
        if ($isDotnetTest) {
            New-Item -ItemType Directory -Path $testDataDirectory | Out-Null
            Assert-SafeDirectory -Path $testDataDirectory
            [System.Environment]::SetEnvironmentVariable('LLMGATEWAY_DATA_DIRECTORY', $testDataDirectory, 'Process')
            Write-Host "dotnet test detected; its Gateway database/log root is isolated at: $testDataDirectory"
        }

        & $FilePath @ArgumentList
        $commandExitCode = $LASTEXITCODE
    } finally {
        foreach ($name in $environmentNames) {
            [System.Environment]::SetEnvironmentVariable($name, $previousEnvironment[$name], 'Process')
        }

        if ($temporaryDirectoryCreated -and (Test-Path -LiteralPath $tempDirectory)) {
            try {
                Assert-SafeDirectory -Path $tempDirectory
                $resolvedTempRoot = (Resolve-Path -LiteralPath $tempRoot).Path.TrimEnd('\')
                $resolvedTempDirectory = (Resolve-Path -LiteralPath $tempDirectory).Path.TrimEnd('\')
                if (-not $resolvedTempDirectory.StartsWith(($resolvedTempRoot + '\'), [System.StringComparison]::OrdinalIgnoreCase) -or
                    [System.IO.Path]::GetFileName($resolvedTempDirectory) -ne $tempName) {
                    throw "Refusing to remove a temporary directory outside the expected project path: $resolvedTempDirectory"
                }

                $nestedReparsePoint = Get-ChildItem -LiteralPath $resolvedTempDirectory -Force -Recurse -ErrorAction Stop |
                    Where-Object { ($_.Attributes -band [System.IO.FileAttributes]::ReparsePoint) -ne 0 } |
                    Select-Object -First 1
                if ($nestedReparsePoint) {
                    throw "Refusing to recursively remove a temporary tree containing a reparse point: $($nestedReparsePoint.FullName)"
                }

                if ($KeepTemporaryDirectory) {
                    Write-Host "Project temporary files retained at: $resolvedTempDirectory"
                } else {
                    Remove-Item -LiteralPath $resolvedTempDirectory -Recurse -Force
                }
            } catch {
                Write-Warning "Project temporary cleanup skipped: $($_.Exception.Message)"
            }
        }
    }

    if ($null -ne $commandExitCode -and $commandExitCode -ne 0) {
        throw "Command '$FilePath' failed with exit code $commandExitCode."
    }
}
