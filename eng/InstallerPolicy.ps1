function Assert-DirectoryWithoutReparsePoint {
    param([Parameter(Mandatory = $true)][string]$Path)
    $directory = Get-OptionalFileSystemItem -Path $Path
    if ($null -eq $directory) { return }
    if (-not $directory.PSIsContainer) { throw "Expected a directory at $Path." }
    Assert-ItemWithoutReparsePoint -Item $directory -Path $Path
}

function Assert-PathIsChildOf {
    param(
        [Parameter(Mandatory = $true)][string]$Root,
        [Parameter(Mandatory = $true)][AllowEmptyString()][string]$Candidate,
        [Parameter(Mandatory = $true)][string]$Description
    )
    $relativePath = [System.IO.Path]::GetRelativePath($Root, $Candidate)
    if ([string]::IsNullOrEmpty($relativePath) -or
        [System.IO.Path]::IsPathRooted($relativePath) -or
        $relativePath -eq '..' -or
        $relativePath.StartsWith('..' + [System.IO.Path]::DirectorySeparatorChar, [System.StringComparison]::Ordinal) -or
        $relativePath.StartsWith('..' + [System.IO.Path]::AltDirectorySeparatorChar, [System.StringComparison]::Ordinal)) {
        throw "$Description must be a child of $Root; resolved path was $Candidate."
    }
}

function Assert-PathIsWithinRoot {
    param(
        [Parameter(Mandatory = $true)][string]$Root,
        [Parameter(Mandatory = $true)][string]$Candidate,
        [Parameter(Mandatory = $true)][string]$Description
    )
    $relativePath = [System.IO.Path]::GetRelativePath($Root, $Candidate)
    if ([System.IO.Path]::IsPathRooted($relativePath) -or
        $relativePath -eq '..' -or
        $relativePath.StartsWith('..' + [System.IO.Path]::DirectorySeparatorChar, [System.StringComparison]::Ordinal) -or
        $relativePath.StartsWith('..' + [System.IO.Path]::AltDirectorySeparatorChar, [System.StringComparison]::Ordinal)) {
        throw "$Description must remain within $Root; resolved path was $Candidate."
    }
}

function Get-OptionalFileSystemItem {
    param([Parameter(Mandatory = $true)][string]$Path)
    try {
        return Get-Item -LiteralPath $Path -Force -ErrorAction Stop
    } catch {
        if ($_.CategoryInfo.Category -eq [System.Management.Automation.ErrorCategory]::ObjectNotFound) {
            return $null
        }
        throw
    }
}

function Assert-ItemWithoutReparsePoint {
    param(
        [Parameter(Mandatory = $true)][object]$Item,
        [Parameter(Mandatory = $true)][string]$Path
    )
    if (($Item.Attributes -band [System.IO.FileAttributes]::ReparsePoint) -ne 0) {
        throw "Refusing to use a reparse point in the installer path: $Path"
    }
}

function Assert-InstallerOutputPath {
    param(
        [Parameter(Mandatory = $true)][string]$RepositoryRoot,
        [Parameter(Mandatory = $true)][string]$ReleaseRoot,
        [Parameter(Mandatory = $true)][string]$OutputPath
    )

    $repository = [System.IO.Path]::GetFullPath($RepositoryRoot).TrimEnd('\')
    $release = [System.IO.Path]::GetFullPath($ReleaseRoot).TrimEnd('\')
    $output = [System.IO.Path]::GetFullPath($OutputPath)
    $parent = [System.IO.Path]::GetDirectoryName($output)

    Assert-PathIsChildOf -Root $repository -Candidate $release -Description 'Release root'
    Assert-PathIsChildOf -Root $release -Candidate $output -Description 'Installer output'
    Assert-DirectoryWithoutReparsePoint -Path $repository
    Assert-DirectoryWithoutReparsePoint -Path $release

    $current = $parent
    while ($true) {
        Assert-PathIsWithinRoot -Root $release -Candidate $current -Description 'Installer output parent'
        $item = Get-OptionalFileSystemItem -Path $current
        if ($null -ne $item) {
            if (-not $item.PSIsContainer) { throw "Expected an output directory at $current." }
            Assert-ItemWithoutReparsePoint -Item $item -Path $current
        }

        if ([string]::Equals($current, $release, [System.StringComparison]::OrdinalIgnoreCase)) { break }
        $parentItem = [System.IO.Directory]::GetParent($current)
        if ($null -eq $parentItem) { throw "Could not resolve installer output parent: $current" }
        $current = $parentItem.FullName
    }

    $target = Get-OptionalFileSystemItem -Path $output
    if ($null -ne $target) {
        Assert-ItemWithoutReparsePoint -Item $target -Path $output
        if ($target.PSIsContainer) { throw "Installer output target must be a file: $output" }
    }

    return $output
}

function Assert-InstallerSetupSemantics {
    param([Parameter(Mandatory = $true)][string]$Definition)

    $setupSections = [regex]::Matches($Definition, '(?mi)^\[Setup\][ \t]*\r?$')
    if ($setupSections.Count -ne 1) {
        throw 'Installer must define exactly one [Setup] section.'
    }
    $setupSection = [regex]::Match($Definition, '(?ims)^\[Setup\][ \t]*\r?\n(?<content>.*?)(?=^\[|\z)')
    if (-not $setupSection.Success) { throw 'Installer [Setup] section could not be read.' }

    $expectedSettings = [ordered]@{
        AppId = '{{A4DD2E28-7463-4C51-9C6B-2B4171495BC2}'
        DefaultDirName = '{localappdata}\Programs\LLMGateway'
        DisableDirPage = 'no'
    }
    foreach ($name in $expectedSettings.Keys) {
        $settingPattern = '(?mi)^[ \t]*' + [regex]::Escape($name) + '[ \t]*(?<separator>=)[ \t]*(?<value>[^\r\n]*?)[ \t]*\r?$'
        $settings = [regex]::Matches($setupSection.Groups['content'].Value, $settingPattern)
        if ($settings.Count -ne 1 -or $settings[0].Groups['value'].Value -cne $expectedSettings[$name]) {
            throw "Installer [Setup] must define exactly one $name=$($expectedSettings[$name]) setting."
        }
    }
}
