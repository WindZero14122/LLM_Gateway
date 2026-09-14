# Decrypt a provider API key (DPAPI, current user) into env vars and run a Node probe script.
# Never prints the key. ASCII-only (Windows PowerShell 5.1 reads BOM-less UTF-8 as ANSI).
# Usage: & tmp/scripts/with-provider-key.ps1 -ProviderId <id> -NodeScript <path> [-UpstreamModel <id>]
param(
    [string]$ProviderId = 'provider-f9b20903105b43ab9014282fc3970f90',
    [Parameter(Mandatory = $true)][string]$NodeScript,
    [string[]]$NodeArgs = @(),
    [string]$UpstreamModel = 'deepseek-flash',
    [string]$DatabasePath = "$env:LOCALAPPDATA\LLMGateway\gateway.db"
)

Add-Type -MemberDefinition @'
[DllImport("crypt32.dll", SetLastError = true)]
public static extern bool CryptUnprotectData(ref DATA_BLOB pDataIn, System.IntPtr ppszDataDescr, ref DATA_BLOB pOptionalEntropy, System.IntPtr pvReserved, System.IntPtr pPromptStruct, int dwFlags, ref DATA_BLOB pDataOut);
[StructLayout(LayoutKind.Sequential)]
public struct DATA_BLOB { public int cbData; public System.IntPtr pbData; }
'@ -Name 'Dpapi' -Namespace 'Win32'

$sqlite = (Get-Command sqlite3.exe).Source
$row = & $sqlite -readonly $DatabasePath "select ProtectedApiKey || char(9) || BaseUrl from providers where Id='$ProviderId';"
$parts = $row.Trim().Split("`t")
$blobText = $parts[0]; $baseUrl = $parts[1]
if (-not $blobText.StartsWith('dpapi:v1:')) { throw 'unexpected key format' }
$bytes = [Convert]::FromBase64String($blobText.Substring('dpapi:v1:'.Length))

$in = New-Object Win32.Dpapi+DATA_BLOB
$in.cbData = $bytes.Length
$in.pbData = [Runtime.InteropServices.Marshal]::AllocHGlobal($bytes.Length)
[Runtime.InteropServices.Marshal]::Copy($bytes, 0, $in.pbData, $bytes.Length)
$out = New-Object Win32.Dpapi+DATA_BLOB
$entropy = New-Object Win32.Dpapi+DATA_BLOB
$ok = [Win32.Dpapi]::CryptUnprotectData([ref]$in, [IntPtr]::Zero, [ref]$entropy, [IntPtr]::Zero, [IntPtr]::Zero, 0, [ref]$out)
if (-not $ok) { throw "CryptUnprotectData failed: $([Runtime.InteropServices.Marshal]::GetLastWin32Error())" }
$plainBytes = New-Object byte[] $out.cbData
[Runtime.InteropServices.Marshal]::Copy($out.pbData, $plainBytes, 0, $out.cbData)
$apiKey = [Text.Encoding]::UTF8.GetString($plainBytes)
"key decrypted: len=$($apiKey.Length); base=$baseUrl; model=$UpstreamModel"

$env:DSH_PROBE_KEY = $apiKey
$env:DSH_PROBE_BASE = $baseUrl.TrimEnd('/')
$env:DSH_PROBE_MODEL = $UpstreamModel
& node $NodeScript @NodeArgs
$env:DSH_PROBE_KEY = $null
