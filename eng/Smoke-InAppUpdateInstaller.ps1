# Uses an isolated AppId, no uninstall registration, icons or product binaries.
$ErrorActionPreference='Stop'
[Console]::OutputEncoding=[Text.Encoding]::UTF8
$stage=[IO.Path]::GetFullPath((Join-Path (Join-Path $PSScriptRoot '..\artifacts\updater') ('gate-' + [guid]::NewGuid().ToString('N'))))
$source=(New-Item -ItemType Directory -Force -Path (Join-Path $stage 'payload')).FullName
$installerInput=Join-Path $stage 'fixture.iss'
$original=Join-Path (Resolve-Path (Join-Path $PSScriptRoot '..')) 'installer'
$code=[IO.File]::ReadAllText((Join-Path $original 'LLMGateway.iss'))
$code=$code.Substring(0, $code.IndexOf('[Icons]'))
$code=$code.Replace('ChineseSimplified.isl',(Join-Path $original 'ChineseSimplified.isl'))
$code=$code.Replace('SetupIconFile="..\src\LLMGateway.App\Assets\AppIcon.ico"', '')
$code=$code.Replace('AppId={{A4DD2E28-7463-4C51-9C6B-2B4171495BC2}', ('AppId={{' + [guid]::NewGuid() + '}'))
$code=$code.Replace('AppName=LLM Gateway','AppName=UpdaterGateFixture')
$code=$code.Replace('Uninstallable=yes','Uninstallable=no')
$code=$code.Replace('CreateUninstallRegKey=yes','CreateUninstallRegKey=no')
$code=$code.Replace('UsePreviousAppDir=yes', 'UsePreviousAppDir=no')
$code=$code.Replace('DefaultDirName={localappdata}\Programs\LLMGateway', ('DefaultDirName=' + (Join-Path $stage 'default')))
if($code.Contains('A4DD2E28-7463-4C51-9C6B-2B4171495BC2') -or $code.Contains('[Icons]') -or $code.Contains('[Run]')){throw 'unsafe fixture'}
[IO.File]::WriteAllText($installerInput,$code,[text.UTF8Encoding]::new($true))
[IO.File]::WriteAllText((Join-Path $source 'success-marker.txt'),'fixture')
$env:LLMGATEWAY_PRODUCT_VERSION='1.7.8'
$env:LLMGATEWAY_APP_SOURCE=$source
$layout=(New-Item -ItemType Directory -Path (Join-Path $stage 'layout')).FullName
$env:LLMGATEWAY_OUTPUT_DIR=(New-Item -ItemType Directory -Path (Join-Path $layout 'Engine')).FullName
$env:LLMGATEWAY_OUTPUT_FILENAME='Setup'
$env:LLMGATEWAY_INSTALLER_ARCHITECTURE='x64compatible'
$env:LLMGATEWAY_SHARED_BUNDLE='0'
$compiler=(Get-Command ISCC.exe -ErrorAction SilentlyContinue | Select-Object -First 1).Source
if(!$compiler){$compiler='D:\Inno Setup\ISCC.exe'}
if(!(Test-Path -LiteralPath $compiler -PathType Leaf)){throw 'ISCC.exe was not found'}
& $compiler /Qp $installerInput
if($LASTEXITCODE){throw "fixture installer compile failed: $LASTEXITCODE"}
$exe=Join-Path $stage 'gate-fixture.exe'
. (Join-Path $PSScriptRoot 'FluentInstallerBundle.ps1')
New-FluentInstallerExecutable -RepositoryRoot (Split-Path -Parent $original) -Layout $layout -Work $stage `
    -Output $exe -FileVersion '1.7.8.0' -ProductVersion '1.7.8'
function New-Destination([string]$name) {
    $path=(New-Item -ItemType Directory -Force -Path (Join-Path $stage $name)).FullName
    Copy-Item -LiteralPath (Join-Path $env:WINDIR 'System32\ping.exe') -Destination (Join-Path $path 'LLMGateway.exe')
    [IO.File]::WriteAllText((Join-Path $path 'LLMGateway.dll'),'fixture')
    $path
}
function Start-FixtureProcess([string]$path,[int]$n) {
    if(!(Get-Item -LiteralPath $path).FullName.StartsWith($stage,[StringComparison]::OrdinalIgnoreCase)){throw 'unsafe process fixture'}
    Start-Process -WindowStyle Hidden -PassThru -FilePath (Join-Path $path 'LLMGateway.exe') -ArgumentList @('-n',$n,'127.0.0.1')
}
function Run-Case([string]$name,[string]$path,[int]$parentPid,[string]$created,[bool]$expectOk) {
    if(!(Get-Item -LiteralPath $path).FullName.StartsWith($stage,[StringComparison]::OrdinalIgnoreCase)){throw 'Unsafe path'}
    $log=Join-Path $stage "$name.log"
    $arguments=@('/SILENT','/SUPPRESSMSGBOXES','/NOCLOSEAPPLICATIONS','/NORESTART','/NORESTARTAPPLICATIONS',
      ('/DIR="' + $path + '"'),('/LOG="' + $log + '"'),"/UPDATEPID=$parentPid","/UPDATESTART=$created")
    $process=Start-Process -FilePath $exe -ArgumentList $arguments -WindowStyle Hidden -PassThru
    if(!$process.WaitForExit(45000)){throw "Timed out: $name"}
    $marker=Test-Path -LiteralPath (Join-Path $path 'success-marker.txt')
    if (!(Test-Path -LiteralPath $log -PathType Leaf)) { throw "Missing forwarded /LOG output: $name" }
    [pscustomobject]@{Case=$name; Exit=$process.ExitCode; Marker=$marker}
    if ($expectOk -ne ($process.ExitCode -eq 0) -or $expectOk -ne $marker){
      Get-Content -LiteralPath $log -Tail 22
      throw "$name wrong result"
    }
}
$dest=New-Destination 'safe'
$parent=Start-FixtureProcess $dest 6
Run-Case 'waits-for-exact-parent' $dest $parent.Id ($parent.StartTime.ToFileTimeUtc()) $true

$dest=New-Destination 'pidMismatch'
$parent=Start-FixtureProcess $dest 6
Run-Case 'mismatched-creation-time' $dest $parent.Id ($parent.StartTime.ToFileTimeUtc()-1) $false
[void]$parent.WaitForExit(8000)

$dest=New-Destination 'parent-timeout'
$parent=Start-FixtureProcess $dest 28
Run-Case 'live-exact-parent-times-out' $dest $parent.Id ($parent.StartTime.ToFileTimeUtc()) $false
if($parent.HasExited){throw 'Expected live parent (never kill it)'}
[void]$parent.WaitForExit(11000)

$dest=New-Destination 'in-use'
$other=Start-FixtureProcess $dest 16
Run-Case 'legacy-copy-mapped-files' $dest 0x7fffffff ([DateTime]::UtcNow.ToFileTimeUtc()) $false
if($other.HasExited){throw 'Expected live legacy process (never kill it)'}
[void]$other.WaitForExit(19000)

$dest=New-Destination 'lease'
$lease=[IO.File]::Open((Join-Path $dest '.llmgateway-update.lock'),[IO.FileMode]::OpenOrCreate,[IO.FileAccess]::ReadWrite,[IO.FileShare]::ReadWrite)
try {Run-Case 'other-data-root-lease' $dest 0x7fffffff ([DateTime]::UtcNow.ToFileTimeUtc()) $false}
finally{$lease.Dispose()}
Run-Case 'unlocked-after-cancel' $dest 0x7fffffff ([DateTime]::UtcNow.ToFileTimeUtc()) $true
$stage
