# Capability-gate probe via curl.exe (node fetch is blocked by the sandbox for some ports).
# Usage: & tmp/scripts/probe-capability-curl.ps1 -Base http://127.0.0.1:8399 -Key <localApiKey> -Model "DeepSeek/DeepSeek-V4.1-Flash"
param(
    [string]$Base = 'http://127.0.0.1:8317',
    [Parameter(Mandatory = $true)][string]$Key,
    [Parameter(Mandatory = $true)][string]$Model
)
$png = 'iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg=='
$tool = @{ type = 'function'; function = @{ name = 'lookup_test_value'; description = 'Return a fixed test value.'; parameters = @{ type = 'object'; properties = @{ key = @{ type = 'string' } }; required = @('key') } } }
$cases = [ordered]@{
    'baseline(text only)'          = @{ messages = @(@{ role = 'user'; content = 'reply ok' }) }
    'tools'                        = @{ messages = @(@{ role = 'user'; content = 'reply ok' }); tools = @($tool) }
    'reasoning_effort=high'        = @{ messages = @(@{ role = 'user'; content = 'reply ok' }); reasoning_effort = 'high' }
    'image content'                = @{ messages = @(@{ role = 'user'; content = @(@{ type = 'text'; text = 'what color? one word' }, @{ type = 'image_url'; image_url = @{ url = "data:image/png;base64,$png" } }) }) }
    'response_format json_schema'  = @{ messages = @(@{ role = 'user'; content = 'reply ok' }); response_format = @{ type = 'json_schema'; json_schema = @{ name = 'r'; schema = @{ type = 'object'; properties = @{ v = @{ type = 'string' } } } } } }
}
"=== $Base  model=$Model"
foreach ($name in $cases.Keys) {
    $body = @{ model = $Model; max_tokens = 8 } + $cases[$name]
    $tmp = [IO.Path]::GetTempFileName()
    [IO.File]::WriteAllText($tmp, ($body | ConvertTo-Json -Depth 12 -Compress), (New-Object Text.UTF8Encoding($false)))
    $out = & curl.exe -s -m 90 -w "`nHTTPSTATUS:%{http_code}" -H "Content-Type: application/json" -H "Authorization: Bearer $Key" --data-binary "@$tmp" "$Base/v1/chat/completions"
    Remove-Item $tmp -Force
    $text = ($out -join "`n")
    $status = ([regex]::Match($text, 'HTTPSTATUS:(\d+)')).Groups[1].Value
    $short = ($text -replace '\s+', ' ')
    if ($short.Length -gt 200) { $short = $short.Substring(0, 200) }
    "{0,5}  {1,-28} {2}" -f $status, $name, $short
}
