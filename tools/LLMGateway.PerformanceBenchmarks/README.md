# 后端性能基准

从仓库根目录运行固定负载基准：

```powershell
dotnet run --project tools/LLMGateway.PerformanceBenchmarks -c Release -- --output docs/performance/backend-results.json
```

运行器会在独立子进程中启动网关和模拟上游，使用唯一临时数据目录、随机回环端口、固定 API 凭据和固定请求负载。基准结束后停止两个子进程并清理本次唯一目录。输出 JSON 不包含请求正文或凭据。

负载包含 64 KiB、1 MiB 和 4 MiB Chat Completions 请求，串行及并发流量，256 KiB 流式响应，1000 模型目录查找、供应商 admission gate 排队，以及 SQLite usage ledger 的 1/4/16 路并发写入。每项记录延迟分位数；网关进程记录 CPU、私有字节、工作集、GC 分配/暂停/代数收集，并将 TTFT 与模拟上游固定的首块延迟相减，给出本机网关附加值。

同一台机器、同一 Release 配置下分别运行基线和优化版本，再把第二次输出与第一次对比：

```powershell
dotnet run --project tools/LLMGateway.PerformanceBenchmarks -c Release -- --output docs/performance/backend-after.json --compare docs/performance/backend-before.json
```

为降低机器调度噪声，建议每个版本独立运行至少三次并保留所有 JSON 报告。汇总脚本会先核对源码指纹、运行环境、固定负载和场景列表，再计算各次结果的中位数，并列出 P95 的运行范围：

```powershell
$baseline = @('docs/performance/backend-before.json', 'docs/performance/backend-before-r2.json', 'docs/performance/backend-before-r3.json')
$optimized = @('docs/performance/backend-after.json', 'docs/performance/backend-after-r2.json', 'docs/performance/backend-after-r3.json')
& tools/LLMGateway.PerformanceBenchmarks/Compare-Runs.ps1 -BaselineReports $baseline -OptimizedReports $optimized -OutputPath docs/performance/backend-comparison.md
```

记录测试机 CPU 逻辑核心数、OS、.NET、架构、源码 commit、应用版本和 JSON 输出中的固定场景。模拟上游不代表真实供应商延迟、TLS 或公网吞吐；网关 CPU/内存来自隔离的网关进程，流量生成器与模拟上游使用独立进程。
