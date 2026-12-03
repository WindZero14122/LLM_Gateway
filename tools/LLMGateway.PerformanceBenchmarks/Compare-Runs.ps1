[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)]
    [string[]]$BaselineReports,
    [Parameter(Mandatory = $true)]
    [string[]]$OptimizedReports,
    [string]$OutputPath = 'docs/performance/backend-comparison.md'
)

$ErrorActionPreference = 'Stop'

function Read-Reports {
    param([string[]]$Paths)

    if ($Paths.Count -lt 3) {
        throw 'Provide at least three independent reports for each revision.'
    }

    foreach ($path in $Paths) {
        $resolved = [System.IO.Path]::GetFullPath($path)
        if (-not (Test-Path -LiteralPath $resolved -PathType Leaf)) {
            throw "Benchmark report does not exist: $resolved"
        }

        $report = [System.IO.File]::ReadAllText($resolved) | ConvertFrom-Json
        if ($null -eq $report -or $report.scenarios.Count -eq 0) {
            throw "Benchmark report is empty or invalid: $resolved"
        }

        $report
    }
}

function Get-Median {
    param([object[]]$Values)

    $numeric = [System.Collections.Generic.List[double]]::new()
    foreach ($value in $Values) {
        if ($null -ne $value) {
            $numeric.Add([double]$value)
        }
    }

    $sorted = $numeric.ToArray()
    [System.Array]::Sort($sorted)
    if ($sorted.Length -eq 0) {
        return $null
    }

    $middle = [int][Math]::Floor($sorted.Length / 2)
    if ($sorted.Length % 2 -eq 1) {
        return $sorted[$middle]
    }

    return ($sorted[$middle - 1] + $sorted[$middle]) / 2
}

function Format-Number {
    param(
        [object]$Value,
        [int]$Digits = 2
    )

    if ($null -eq $Value) {
        return '-'
    }

    return ([double]$Value).ToString("F$Digits", [System.Globalization.CultureInfo]::InvariantCulture)
}

function Get-ScenarioSummary {
    param(
        [object[]]$Reports,
        [string]$Name
    )

    $samples = @($Reports | ForEach-Object { $_.scenarios | Where-Object name -eq $Name })
    if ($samples.Count -ne $Reports.Count) {
        throw "Scenario '$Name' is missing from one or more reports."
    }

    $p95Values = @($samples | ForEach-Object p95LatencyMilliseconds)
    [pscustomobject]@{
        Name = $Name
        P50 = Get-Median -Values @($samples | ForEach-Object p50LatencyMilliseconds)
        P95 = Get-Median -Values $p95Values
        P95Min = ($p95Values | Measure-Object -Minimum).Minimum
        P95Max = ($p95Values | Measure-Object -Maximum).Maximum
        P99 = Get-Median -Values @($samples | ForEach-Object p99LatencyMilliseconds)
        AddedTtftP95 = Get-Median -Values @($samples | ForEach-Object p95GatewayAddedTtftMilliseconds)
        RequestMiBPerSecond = Get-Median -Values @($samples | ForEach-Object totalThroughputMiBPerSecond)
        ResponseMiBPerSecond = Get-Median -Values @($samples | ForEach-Object responseThroughputMiBPerSecond)
        AllocatedMiBPerOperation = (Get-Median -Values @($samples | ForEach-Object { $_.processDelta.allocatedBytesPerOperation })) / 1MB
        PrivateAfterMiB = (Get-Median -Values @($samples | ForEach-Object { $_.processDelta.privateBytesAfter })) / 1MB
        PeakPrivateDeltaMiB = (Get-Median -Values @($samples | ForEach-Object { $_.processDelta.peakPrivateBytesDelta })) / 1MB
        PeakWorkingSetDeltaMiB = (Get-Median -Values @($samples | ForEach-Object { $_.processDelta.peakWorkingSetBytesDelta })) / 1MB
        CpuMachinePercent = Get-Median -Values @($samples | ForEach-Object { $_.processDelta.cpuMachinePercent })
        GcPauseMilliseconds = Get-Median -Values @($samples | ForEach-Object { $_.processDelta.gcPauseMilliseconds })
        QueueP50 = Get-Median -Values @($samples | ForEach-Object p50QueueWaitMilliseconds)
        QueueP95 = Get-Median -Values @($samples | ForEach-Object p95QueueWaitMilliseconds)
        QueueP99 = Get-Median -Values @($samples | ForEach-Object p99QueueWaitMilliseconds)
        OperationsPerSecond = Get-Median -Values @($samples | ForEach-Object operationsPerSecond)
        Successes = Get-Median -Values @($samples | ForEach-Object successfulOperations)
        Failures = Get-Median -Values @($samples | ForEach-Object failedOperations)
        Http429 = Get-Median -Values @($samples | ForEach-Object http429Responses)
        CacheEntries = Get-Median -Values @($samples | ForEach-Object cacheRetainedEntries)
        CacheBytes = Get-Median -Values @($samples | ForEach-Object cacheRetainedBytes)
    }
}

$baseline = @(Read-Reports -Paths $BaselineReports)
$optimized = @(Read-Reports -Paths $OptimizedReports)
if ($baseline.Count -ne $optimized.Count) {
    throw 'Baseline and optimized report groups must contain the same number of runs.'
}

foreach ($group in @(@{ Name = 'baseline'; Reports = $baseline }, @{ Name = 'optimized'; Reports = $optimized })) {
    $fingerprints = @($group.Reports | ForEach-Object productSourceFingerprint | Select-Object -Unique)
    if ($fingerprints.Count -ne 1) {
        throw "The $($group.Name) reports have different product source fingerprints."
    }

    $versions = @($group.Reports | ForEach-Object productVersion | Select-Object -Unique)
    if ($versions.Count -ne 1) {
        throw "The $($group.Name) reports have different product versions."
    }
}

if (@($baseline | Where-Object { $_.productSourceDirty }).Count -gt 0) {
    throw 'Baseline product source must be clean.'
}

$reference = $baseline[0]
$settingsJson = $reference.settings | ConvertTo-Json -Depth 30 -Compress
$environmentJson = $reference.environment | ConvertTo-Json -Depth 30 -Compress
$scenarioNames = @($reference.scenarios | ForEach-Object name)
foreach ($report in @($baseline + $optimized)) {
    if (($report.settings | ConvertTo-Json -Depth 30 -Compress) -ne $settingsJson) {
        throw 'Benchmark settings differ between runs.'
    }
    if (($report.environment | ConvertTo-Json -Depth 30 -Compress) -ne $environmentJson) {
        throw 'Benchmark environments differ between runs.'
    }
    if ((@($report.scenarios | ForEach-Object name) -join '|') -ne ($scenarioNames -join '|')) {
        throw 'Benchmark scenario lists differ between runs.'
    }
}

$baselineVersion = [string]$baseline[0].productVersion
$optimizedVersion = [string]$optimized[0].productVersion
$baselineSummary = @{}
$optimizedSummary = @{}
foreach ($name in $scenarioNames) {
    $baselineSummary[$name] = Get-ScenarioSummary -Reports $baseline -Name $name
    $optimizedSummary[$name] = Get-ScenarioSummary -Reports $optimized -Name $name
}

$lines = [System.Collections.Generic.List[string]]::new()
$lines.Add('# 后端性能基准对比')
$lines.Add('')
$lines.Add("生成时间 UTC：$([DateTimeOffset]::UtcNow.ToString('yyyy-MM-dd HH:mm:ss'))")
$lines.Add('')
$lines.Add("| 版本 | 产品版本 | Commit | 产品源码指纹 | 源码有改动 |")
$lines.Add('|---|---|---|---|---|')
$lines.Add("| 基线 | $baselineVersion | $($baseline[0].commit) | $($baseline[0].productSourceFingerprint) | $($baseline[0].productSourceDirty) |")
$lines.Add("| 优化版 | $optimizedVersion | $($optimized[0].commit) | $($optimized[0].productSourceFingerprint) | $($optimized[0].productSourceDirty) |")
$lines.Add('')
$lines.Add("环境：$($reference.environment.os)；$($reference.environment.dotnet)；$($reference.environment.architecture)；$($reference.environment.processorCount) 个逻辑处理器。")
$lines.Add("传输：$($reference.settings.transport)。模拟上游首字节延迟：$($reference.settings.upstreamFirstByteDelayMilliseconds) ms；流式响应负载：$($reference.settings.streamResponsePayloadBytes) 字节。")
$lines.Add("每个版本运行 $($baseline.Count) 次。表中各值为每次测量结果的中位数；P95 范围显示各次运行所得 P95 的最小值至最大值，未将请求样本合并后计算分位数。")
$lines.Add('')
$lines.Add('## HTTP、内存、CPU 与 GC')
$lines.Add('')
$lines.Add('| 场景 | 版本 | P50 ms | P95 ms（运行范围） | P99 ms | 网关附加 TTFT P95 ms | 请求 MiB/s | 响应 MiB/s | 每次分配 MiB | 测量后 Private MiB | 峰值 Private 增量 MiB | 峰值工作集增量 MiB | 整机 CPU % | GC 暂停 ms | 成功 / 失败 / 429 |')
$lines.Add('|---|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|')
$httpNames = @('idle_before_load', 'chat_64k_serial', 'chat_64k_concurrent16', 'chat_1m_concurrent8', 'chat_4m_concurrent8', 'stream_256k_concurrent8', 'stream_256k_concurrent16', 'idle_after_load')
foreach ($name in $httpNames) {
    foreach ($entry in @(@{ Version = $baselineVersion; Summary = $baselineSummary[$name] }, @{ Version = $optimizedVersion; Summary = $optimizedSummary[$name] })) {
        $s = $entry.Summary
        $range = "$(Format-Number $s.P95Min 3)-$(Format-Number $s.P95Max 3)"
        $outcomes = "$(Format-Number $s.Successes 1) / $(Format-Number $s.Failures 1) / $(Format-Number $s.Http429 1)"
        $lines.Add("| $name | $($entry.Version) | $(Format-Number $s.P50 3) | $(Format-Number $s.P95 3) ($range) | $(Format-Number $s.P99 3) | $(Format-Number $s.AddedTtftP95 3) | $(Format-Number $s.RequestMiBPerSecond 2) | $(Format-Number $s.ResponseMiBPerSecond 2) | $(Format-Number $s.AllocatedMiBPerOperation 3) | $(Format-Number $s.PrivateAfterMiB 2) | $(Format-Number $s.PeakPrivateDeltaMiB 2) | $(Format-Number $s.PeakWorkingSetDeltaMiB 2) | $(Format-Number $s.CpuMachinePercent 2) | $(Format-Number $s.GcPauseMilliseconds 2) | $outcomes |")
    }
}

$lines.Add('')
$lines.Add('## 模型目录、队列、SQLite 与缓存')
$lines.Add('')
$lines.Add('| 场景 | 版本 | P50 ms | P95 ms（运行范围） | P99 ms | 队列等待 P50 / P95 / P99 ms | 操作数/s | 每次分配 MiB | GC 暂停 ms | 成功 / 失败 / 429 | 缓存条目 / 字节 |')
$lines.Add('|---|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|')
$workNames = @('model_catalog_lookup_1000', 'provider_queue_c4', 'sqlite_usage_write_c1', 'sqlite_usage_write_c4', 'sqlite_usage_write_c16', 'responses_replay_cache_fill')
foreach ($name in $workNames) {
    foreach ($entry in @(@{ Version = $baselineVersion; Summary = $baselineSummary[$name] }, @{ Version = $optimizedVersion; Summary = $optimizedSummary[$name] })) {
        $s = $entry.Summary
        $range = "$(Format-Number $s.P95Min 4)-$(Format-Number $s.P95Max 4)"
        $queue = "$(Format-Number $s.QueueP50 4) / $(Format-Number $s.QueueP95 4) / $(Format-Number $s.QueueP99 4)"
        $outcomes = "$(Format-Number $s.Successes 1) / $(Format-Number $s.Failures 1) / $(Format-Number $s.Http429 1)"
        $cache = "$(Format-Number $s.CacheEntries 1) / $(Format-Number $s.CacheBytes 0)"
        $lines.Add("| $name | $($entry.Version) | $(Format-Number $s.P50 4) | $(Format-Number $s.P95 4) ($range) | $(Format-Number $s.P99 4) | $queue | $(Format-Number $s.OperationsPerSecond 1) | $(Format-Number $s.AllocatedMiBPerOperation 3) | $(Format-Number $s.GcPauseMilliseconds 3) | $outcomes | $cache |")
    }
}

$lines.Add('')
$lines.Add('## 空闲内存与连接释放')
$lines.Add('')
$lines.Add('| 版本 | 空闲采样前 Private MiB | 空闲采样后 Private MiB | 空闲采样后工作集 MiB | 空闲采样整机 CPU % | 网关停止后连接数 | 连接释放中位数 ms |')
$lines.Add('|---|---:|---:|---:|---:|---:|---:|')
foreach ($entry in @(@{ Version = $baselineVersion; Reports = $baseline }, @{ Version = $optimizedVersion; Reports = $optimized })) {
    $idle = @($entry.Reports | ForEach-Object { $_.scenarios | Where-Object name -eq 'idle_before_load' })
    $connections = @($entry.Reports | ForEach-Object { $_.connectionLifecycle.activeConnectionsAfterGatewayStop } | Select-Object -Unique)
    $lines.Add("| $($entry.Version) | $(Format-Number ((Get-Median -Values @($idle | ForEach-Object { $_.processDelta.privateBytesBefore })) / 1MB) 2) | $(Format-Number ((Get-Median -Values @($idle | ForEach-Object { $_.processDelta.privateBytesAfter })) / 1MB) 2) | $(Format-Number ((Get-Median -Values @($idle | ForEach-Object { $_.processDelta.workingSetBytesAfter })) / 1MB) 2) | $(Format-Number (Get-Median -Values @($idle | ForEach-Object { $_.processDelta.cpuMachinePercent })) 2) | $($connections -join ', ') | $(Format-Number (Get-Median -Values @($entry.Reports | ForEach-Object { $_.connectionLifecycle.releaseElapsedMilliseconds })) 2) |")
}

$lines.Add('')
$lines.Add('## 解释范围')
$lines.Add('')
$lines.Add('- P95 范围展示每次运行的波动。只有重复样本支持的变化才作为稳定结果；本机模拟传输不能预测公网供应商延迟、TLS 成本或真实网络吞吐量。')
$lines.Add('- HTTP 场景在隔离网关进程中运行；请求生成器和模拟上游使用独立进程。每次运行都使用唯一临时数据目录、随机回环端口、固定本地测试凭据和相同场景顺序。')
$lines.Add('- 基准只记录资源使用，不改变延迟目标或 admission 上限。HTTP 429 仍作为测量结果记录。')

$output = [System.IO.Path]::GetFullPath($OutputPath)
$directory = [System.IO.Path]::GetDirectoryName($output)
if (-not [System.IO.Directory]::Exists($directory)) {
    [System.IO.Directory]::CreateDirectory($directory) | Out-Null
}
[System.IO.File]::WriteAllText($output, ($lines -join [Environment]::NewLine) + [Environment]::NewLine, [System.Text.UTF8Encoding]::new($false))
Write-Output "Wrote $output"
