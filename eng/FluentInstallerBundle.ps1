function New-FluentInstallerExecutable {
    param([string]$RepositoryRoot, [string]$Layout, [string]$Work, [string]$Output,
        [string]$FileVersion, [string]$ProductVersion, [int]$SharedFileCount = 0)

    $tar = Join-Path ([Environment]::SystemDirectory) 'tar.exe'
    $archive = Join-Path $Work 'bundle.tar.xz'
    & $tar -cJf $archive -C $Layout .
    if ($LASTEXITCODE) { throw 'Fluent installer archive creation failed.' }
    $entries = @(& $tar -tvf $archive)
    if ($LASTEXITCODE -or @($entries | Where-Object { $_ -match '^h' }).Count -ne $SharedFileCount) {
        throw 'Fluent installer archive could not be read or did not preserve the shared files.'
    }
    $stamp = Join-Path $Work 'Version.cs'
    @"
[assembly: System.Reflection.AssemblyFileVersion("$FileVersion")]
[assembly: System.Reflection.AssemblyVersion("$FileVersion")]
[assembly: System.Reflection.AssemblyInformationalVersion("$ProductVersion")]
[assembly: System.Reflection.AssemblyProduct("LLM Gateway")]
"@ | Set-Content -LiteralPath $stamp -Encoding ascii
    $compiler = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
    if (!(Test-Path -LiteralPath $compiler -PathType Leaf)) { throw 'Windows .NET Framework compiler was not found.' }
    $source = Join-Path $RepositoryRoot 'installer\Fluent\Bootstrap.cs'
    $icon = Join-Path $RepositoryRoot 'src\LLMGateway.App\Assets\AppIcon.ico'
    & $compiler /nologo /optimize+ /target:winexe /codepage:65001 "/out:$Output" "/resource:$archive,Bundle" "/win32icon:$icon" /reference:System.Windows.Forms.dll $source $stamp
    if ($LASTEXITCODE) { throw 'Fluent installer bootstrap compilation failed.' }
}

function Build-FluentInstallerBundle {
    param([string]$RepositoryRoot, [string]$InnoCompiler, [string]$InnoScript,
        [string]$Payload, [string]$Work, [string]$Output, [string]$Platform,
        [string]$RuntimeIdentifier, [string]$Version, [string]$VersionFourPart)

    $layout = Join-Path $Work 'Layout'
    $front = Join-Path $layout 'Frontend'
    $engine = [IO.Directory]::CreateDirectory((Join-Path $layout 'Engine')).FullName
    $payloadCopy = [IO.Directory]::CreateDirectory((Join-Path $layout 'Payload')).FullName
    $project = Join-Path $RepositoryRoot 'installer\Fluent\FluentSetup.csproj'
    Invoke-ProjectScopedCommand -RepositoryRoot $RepositoryRoot -FilePath 'dotnet' -ArgumentList @(
        'build', $project, '-c', 'Release', '-r', $RuntimeIdentifier, "-p:Platform=$Platform", '-o', $front)
    foreach ($file in 'FluentSetup.exe','FluentSetup.dll','FluentSetup.pri','App.xbf','MainWindow.xbf','Logo.png','coreclr.dll','Microsoft.ui.xaml.dll') {
        if (!(Test-Path -LiteralPath (Join-Path $front $file) -PathType Leaf)) { throw "Missing Fluent resource: $file" }
    }
    $oldShared = $env:LLMGATEWAY_SHARED_BUNDLE
    $oldDir = $env:LLMGATEWAY_OUTPUT_DIR
    $oldName = $env:LLMGATEWAY_OUTPUT_FILENAME
    try {
        $env:LLMGATEWAY_SHARED_BUNDLE = '1'
        $env:LLMGATEWAY_OUTPUT_DIR = $engine
        $env:LLMGATEWAY_OUTPUT_FILENAME = 'Setup'
        Invoke-ProjectScopedCommand -RepositoryRoot $RepositoryRoot -FilePath $InnoCompiler -ArgumentList @('/Qp', $InnoScript)
    } finally {
        $env:LLMGATEWAY_SHARED_BUNDLE = $oldShared
        $env:LLMGATEWAY_OUTPUT_DIR = $oldDir
        $env:LLMGATEWAY_OUTPUT_FILENAME = $oldName
    }
    (Get-FileHash -LiteralPath (Join-Path $engine 'Setup.exe')).Hash | Set-Content -LiteralPath (Join-Path $engine 'Setup.sha256') -Encoding ascii

    $sharedCount = 0
    foreach ($file in Get-ChildItem -LiteralPath $Payload -File -Recurse -Force) {
        if ($file.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw 'Unexpected reparse point in installer payload.' }
        if ($file.Extension -eq '.pdb') { continue }
        $relative = [IO.Path]::GetRelativePath($Payload, $file.FullName)
        $destination = Join-Path $payloadCopy $relative
        $match = Join-Path $front $relative
        $null = [IO.Directory]::CreateDirectory((Split-Path -Parent $destination))
        if ((Test-Path -LiteralPath $match -PathType Leaf) -and
            (Get-FileHash -LiteralPath $match).Hash -eq (Get-FileHash -LiteralPath $file.FullName).Hash) {
            $null = New-Item -ItemType HardLink -Path $destination -Target $match
            $sharedCount++
        } else {
            Copy-Item -LiteralPath $file.FullName -Destination $destination
        }
    }

    $candidate = Join-Path $Work 'FluentInstaller.exe'
    New-FluentInstallerExecutable -RepositoryRoot $RepositoryRoot -Layout $layout -Work $Work -Output $candidate `
        -FileVersion $VersionFourPart -ProductVersion $Version -SharedFileCount $sharedCount
    [IO.File]::Move($candidate, $Output, $true)
}
