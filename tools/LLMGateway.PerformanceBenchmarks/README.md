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

## 桌面发布物内存测试

桌面程序需使用干净的 self-contained 发布目录。把需要对照的副本明确放进 `artifacts/memory`。工具在该目录下创建临时数据、用户配置、Codex home、随机回环端口和独立单实例身份。它先核对临时数据库中的端口，再以 `--silent` 启动发布文件。发起 HTTP 请求前检查监听 PID 与该进程一致。结束时清理本轮进程及临时数据。

```powershell
$driver = 'tools/LLMGateway.PerformanceBenchmarks/bin/Release/net10.0/LLMGateway.PerformanceBenchmarks.dll'
foreach ($round in 1..3) {
    foreach ($publishName in @('baseline-<commit>', 'candidate-<commit>')) {
        dotnet $driver --desktop-memory --publish "artifacts/memory/$publishName" --output "artifacts/memory/$publishName-r$round.json" --round $round
        if ($LASTEXITCODE -ne 0) { throw "Desktop benchmark failed for $publishName, round $round." }
    }
}
```

每轮在 HTTP 就绪后采集 360 秒静默数据，取最后 60 个样本统计 P95。随后分别发送 64 KiB 和 1 MiB 的文本输入，覆盖 Chat、Responses 转 Chat、非流式、SSE 及 1/2 路并发。每场景默认 20 个请求。记录成功数、状态码、总延迟和流式首个文本输出的时间。使用 `--idle-seconds` 和 `--requests-per-scenario` 可做短测，保留实际测试参数。输入尺寸为文本段长度，JSON 封装略增请求字节。

可用 `--window-cycles 30` 运行同一隔离窗口的显示和收回托盘循环，并用 `--gc-conserve 5` 或 `7` 对比只作用于目标子进程的 GC 设置。报告保留各场景的 PSAPI EX2 私有工作集、私有提交量和总工作集。当前测量范围为主进程和就绪后的内存，浏览器进程归属、完整页面访问、原生 Codex 上游与长期耐久需要各自的隔离验收。

同发行条件对照使用干净的桌面发布副本。仅在该副本中加入同一次构建的对应架构 `LLMGateway.Server.exe` apphost，将副本中的 `LLMGateway.runtimeconfig.json` 复制为 `LLMGateway.Server.runtimeconfig.json` 以对齐 GC 与框架版本。保留同一套已发布的 Server DLL 和本机运行时。对同一目录分别执行上述命令以及加上 `--server-only` 的命令，输出分开保存。独立 Server 使用子进程环境变量 `Gateway__ListenUrl` 指定独立回环端口，不接受窗口循环选项。报告中的 Runtime 是采样器的框架版本，目标运行时版本从发布目录核对。

`--varied-text` 改用按请求序号生成的固定随机 ASCII 文本，检查压缩率较低时的表现。模拟上游为每个非流式请求分配不同响应 ID。默认在负载后执行指定的窗口循环，期间额外发起一组跨唤醒续聊探针，校验原问题、完整助手输出与新问题均到达模拟上游。探针不计入 321 个矩阵请求。`--activate-first` 配合正数 `--window-cycles` 改在负载前打开并隐藏主窗口，此时不执行跨唤醒探针。首次激活耗时以发现可见窗口为终点。桌面样本结束前重新校验端口归属和模型目录，通过临时数据根专属退出事件验证有序退出。基准报告不会保存请求或响应正文。

用 `dotnet $driver --codex-rewrite` 比较 Codex 原生请求改写的单线程累计分配。工具在计时前校验合并改写与原逐步骤调用产生的 UTF-8 字节一致。这个场景只测 JSON 改写。

记录测试机 CPU 逻辑核心数、OS、.NET、架构、源码 commit、应用版本和 JSON 输出中的固定场景。模拟上游不代表真实供应商延迟、TLS 或公网吞吐；网关 CPU/内存来自隔离的网关进程，流量生成器与模拟上游使用独立进程。

使用 --responses-sse-pair --varied-text --requests-per-scenario 120 单独复测 1 MiB 双路流式 Responses 转 Chat 的首字延迟。输出仅包含这一种场景和一次 Chat 预热，不可用来替代完整矩阵。
