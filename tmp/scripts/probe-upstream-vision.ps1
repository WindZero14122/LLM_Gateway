# Probe whether the upstream accepts image_url input. Decrypts the DPAPI provider key
# in memory only (never printed). ASCII-only on purpose: Windows PowerShell 5.1 reads
# BOM-less UTF-8 as ANSI and non-ASCII text can break parsing.
# Usage: & tmp/scripts/probe-upstream-vision.ps1 [-ProviderId <id>] [-UpstreamModel <id>]
param(
    [string]$ProviderId = 'provider-f9b20903105b43ab9014282fc3970f90',
    [string]$UpstreamModel = 'deepseek-flash',
    [string]$Db = "$env:LOCALAPPDATA\LLMGateway\gateway.db"
)

Add-Type -MemberDefinition @'
[DllImport("crypt32.dll", SetLastError = true)]
public static extern bool CryptUnprotectData(ref DATA_BLOB pDataIn, System.IntPtr ppszDataDescr, ref DATA_BLOB pOptionalEntropy, System.IntPtr pvReserved, System.IntPtr pPromptStruct, int dwFlags, ref DATA_BLOB pDataOut);
[StructLayout(LayoutKind.Sequential)]
public struct DATA_BLOB { public int cbData; public System.IntPtr pbData; }
'@ -Name 'Dpapi' -Namespace 'Win32'

$sqlite = (Get-Command sqlite3.exe).Source
$row = & $sqlite -readonly $Db "select ProtectedApiKey || char(9) || BaseUrl from providers where Id='$ProviderId';"
$parts = $row.Trim().Split("`t")
$blobText = $parts[0]; $baseUrl = $parts[1]
if (-not $blobText.StartsWith('dpapi:v1:')) { throw "unexpected key format" }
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
"decrypted key: len=$($apiKey.Length) (value not printed); baseUrl=$baseUrl; upstreamModel=$UpstreamModel"

$env:DSH_PROBE_KEY = $apiKey
$env:DSH_PROBE_BASE = $baseUrl.TrimEnd('/')
$env:DSH_PROBE_MODEL = $UpstreamModel
node "$PSScriptRoot\probe-upstream-vision.mjs"
$env:DSH_PROBE_KEY = $null

$png = 'iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8AAAwAB/AGtE1GvAAAAAElFTkSuQmCC'
$cases = [ordered]@{
    'text only' = @{ messages = @(@{ role = 'user'; content = 'reply ok' }) }
    'image_url' = @{ messages = @(@{ role = 'user'; content = @(@{ type = 'text'; text = 'what color is this? reply one word' }, @{ type = 'image_url'; image_url = @{ url = "data:image/png;base64,$png" } }) }) }
}
foreach ($name in $cases.Keys) {
    $body = @{ model = $UpstreamModel; max_tokens = 8 } + $cases[$name]
    $json = $body | ConvertTo-Json -Depth 12 -Compress
    try {
        $resp = Invoke-WebRequest -Uri "$($baseUrl.TrimEnd('/'))/chat/completions" -Method Post `
            -Headers @{ Authorization = "Bearer $apiKey"; 'Content-Type' = 'application/json' } `
            -Body $json -TimeoutSec 60 -UseBasicParsing
        "upstream[$name] -> HTTP $($resp.StatusCode) : " + (($resp.Content -replace '\s+', ' ')).Substring(0, [Math]::Min(300, $resp.Content.Length))
    } catch {
        $status = 'n/a'; $text = $_.Exception.Message
        if ($_.Exception.Response) {
            $status = [int]$_.Exception.Response.StatusCode
            $reader = New-Object IO.StreamReader($_.Exception.Response.GetResponseStream())
            $text = $reader.ReadToEnd()
        }
        "upstream[$name] -> HTTP $status : " + ($text -replace '\s+', ' ')
    }
}
