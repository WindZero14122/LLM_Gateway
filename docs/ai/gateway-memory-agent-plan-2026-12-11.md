# LLM Gateway 内存优化 Agent 实施方案

2026-12-11 · 方案设计 · 基于 `codex/sidebar-browser-toolbar-overlay` 的 `1c4dadc`（1.4.4）。本文供后续明确授权执行时使用。没有运行优化、安装、现场采样或性能验收。

## 目标与取舍

保持当前单进程 WinUI 3 + Kestrel 架构，先减少托盘常驻对象，再减少请求和回放的完整副本。网关自身静默目标为 **64 MiB**，日常峰值优先 **128 MiB**。有证据表明无法安全达到 128 时，可接受 **256 MiB**。256 只放宽峰值，静默仍按 64 验收。侧边栏打开网页等不可压缩的外部资源允许额外占用。

截图中整组为 418.4 MB，主进程为 389.2 MB，其余约 29.2 MB。该时点无法说明主进程内各模块的占用、是否泄漏或请求是否结束。旧版 [后端基准](../performance/backend-analysis.md) 的 47.73 MiB 是独立后端启动后短暂空闲的 Private Bytes。请重新测量当前桌面发行配置，禁止用旧数据推算节省量。

## Implementation Brief

### 1. 执行边界与分工

1. 先读根目录 `AGENTS.md`、`README.md`、`CHANGELOG.md`、`global.json`、[架构约束](../project-architecture.md)、[交付手册](../build-and-release.md)、[Codex 请求预算](../codex-request-budget-0742.md) 和 [现有基准说明](../../tools/LLMGateway.PerformanceBenchmarks/README.md)。核对实际 HEAD、upstream、worktree、暂存区和工作区。保留已有改动，确认实施分支包含所需修复，避免混入工具栏分支的其他工作。不要直接在 main 开发。
2. 主 Agent 先锁定 P0 负载和口径，亲自复核高占用阶段及证据。允许按下表分派独立切片。每个执行者只改负责的文件和对应测试，交回前后数据、失败样本编号、差异和未验证项。主 Agent 负责集成、交叉回归、版本和交付。
3. 所有测量使用可验证的隔离目录、随机回环端口、测试专用凭据、合成数据与模拟上游。不得安装、停止、重启、唤醒或附加诊断到用户网关，不访问用户数据及现用端口。仅在已有授权覆盖的独立测试环境运行隔离宿主。未获额外实例授权时使用隔离虚拟机或专用测试宿主，无法安全执行的层级明确标为未验证。
4. 禁止通过缩小上下文窗口、减少并发、提前拒绝合法请求、降低回放能力、丢弃工具历史、关闭现有功能或把正文写入磁盘来达标。禁止定时强制 GC、清空工作集、硬限堆或将内存移入另一个未计量的进程。

| 负责人 | 负责范围 | 合并条件 |
|---|---|---|
| 主 Agent | P0 基准、共享请求入口、测量规则、最终集成 | 对照宿主、输入及采样器一致，所有预算可重算 |
| 桌面切片 | P1、P2，限 App、对应 UI 测试和隔离宿主 | 启动、唤醒、草稿、后台功能和回收验证通过 |
| 请求切片 | P3，限读取器、Codex 规范化、执行器、客户端和协议测试 | 请求实际字节、身份、重试和限制等价 |
| 回放切片 | P4、P5，限交付跟踪、回放存储和协议测试 | 完成、失败、回放及来源隔离等价 |

`ResponsesEndpoint.cs` 由主 Agent 统一接线。先固定请求与回放接口，再并行改独立文件。P3、P4、P5 分批合入和测量，禁止同时修改同一个回放准备函数。P6 由主 Agent 在结构优化后独立对照。每批若收益落在噪声内且增加复杂度，撤回本批无效改动，保留已验证的其他批次。

### 2. P0 先做可复现的内存基线

**计量规则**

- 报告统一用 MiB（1,048,576 字节），保留原始字节。以每个采样时刻各自有进程的私有工作集之和作为网关自身占用。记录系统支持的 [PrivateWorkingSetSize](https://learn.microsoft.com/en-us/windows/win32/api/psapi/ns-psapi-process_memory_counters_ex2) 或经同机对照的等价计数器。首次测量与任务管理器同一时刻对照，记录差异。不得拿总工作集、Private Bytes、累计分配量或各进程异时峰值相加替代。
- 同时输出三列。网关自身计入主进程、WinUI、托盘、管理页、侧栏壳、网关缓存和所有自有辅助进程。外部列只计能够证明由用户选用的外部功能创建且归属明确的资源，如独立 WebView2 网页、GPU、网络和相关辅助进程。整组总量逐样本求和后再计算峰值。浏览器产生的主进程内开销仍归网关自身。共享或无法确认的进程单独标明，不能随意扣除或纳入无关软件。预算归属不清时重新测无外部资源对照组。
- 进程用 PID 和启动时间跟踪，结合子进程关系、独立 WebView2 profile 和进程退出事件校验，防止 PID 复用。使用本地固定网页对比未打开、打开 1/8 标签、切后台和全部关闭。允许外部资源突破总量，关闭后仍须检查残留引用、进程及回落。模拟上游、驱动和采样器均独立列为测试开销。
- 另记 Private Bytes、总工作集、GC 已提交字节、存活堆、LOH、碎片、分配速率、GC 暂停、进程线程数、在途请求、各回放仓条目与估算字节。独立诊断轮用分配跟踪或对象引用链区分托管对象、原生 UI、SQLite 和缓冲池。诊断轮与预算轮分开，禁止在预算轮主动触发 GC。缺指标标记缺失，禁止补零。
- 从进程启动前采到退出。建议活跃期每 20 ms、静默期每秒采样，记录实际间隔、失败次数和最大空档。峰值取有效轮所有同步样本的最大值，另报 P95、超限持续时间和峰值发生阶段。采样峰值仅代表观测值。采样缺口覆盖关键阶段时整轮重测。疑似瞬时超限用提高采样频率的独立复测确认，保留原结果。
- 同机、同架构、同一 Release 自包含配置、同一份基准驱动，基线和候选各跑至少三轮独立新进程，交替次序。记录 HEAD、实际源码与二进制指纹、运行时、缩放、系统内存压力、测试配置、状态码和成功数。固定普通配置和 1,000 模型压力配置，避免空库代替常用配置。固定普通配置建议使用 5 个合成供应商、100 个模型、2 个测试 Key、1 个竞争池及 10,000 条合成账本记录。冻结场景清单后再测基线。

**测量工具**

扩展 `tools/LLMGateway.PerformanceBenchmarks/Program.cs` 的 `RunParentAsync`、`RunIdleScenarioAsync` 和 `ProcessMetrics` 周边。保留旧的独立后端模式和 JSON 兼容性。新增仅在工具中使用的 `DesktopMemoryRunner`、`ProcessTreeSampler` 和 `MemoryScenarioResult`，支持第 7 节命令。驱动外部采样桌面发行程序，复用 `eng/Smoke-PublishedApp.ps1` 的隔离校验和 `tests/LLMGateway.UiSmokeSupport` 的适用能力。确认数据根、单实例对象名、端口、数据库和浏览器 profile 均独立后再启动。校验启动 PID、版本和监听归属，异常时仅清理本轮创建且身份匹配的进程。

普通桌面基准走真实 WinUI + 内嵌 Kestrel + 本地兼容上游。原生 Codex OAuth 改写、401 和重试走隔离宿主注入测试凭据与模拟传输，保留真实规范化及发送链路。不得给生产程序添加可改写 OAuth 认证端点的测试开关。若桌面整包不能安全复现原生路径，将该项独立列为协议宿主证据，明确桌面原生端到端未验证。不得用后端结果代填桌面数据。

新增测量开关仅属于测试工具。生产端不增加公开 API、IPC、配置键、诊断路由、数据库表或常开采样。所有原始报告置于 `artifacts/memory/<run-id>/`，只记录数字、合成场景名、版本、脱敏错误码和指纹，不保存请求正文、URL、标题、凭据、用户路径或内存转储。

### 3. 固定场景与通过规则

| 编号 | 运行方式 | 判定 |
|---|---|---|
| I0 冷静默 | `--silent` 启动，不开窗口，服务就绪后静置 5 分钟，再采 60 秒 | 每轮稳定窗口 P95 ≤64，另报最大值和启动瞬时峰值 |
| I1 用过界面 | 依次打开全部管理区、无网页侧栏，正常关闭侧栏及收回托盘，10 分钟后采 60 秒 | 每轮 P95 ≤64，验证再次打开后可用 |
| I2 用过网关 | 完成日常请求，保留有效会话，停止业务流量后 1、5、10、30 分钟记录回落 | 第 10 和 30 分钟起各 60 秒 P95 ≤64，回落后原会话仍可续聊 |
| D1 普通文本 | Chat 与 Responses 分开测，64 KiB、1 MiB 输入，非流式与 SSE，单路及双路各 20 个成功请求 | 逐场景按所有轮观测最大值判 128/256 |
| D2 多轮和工具 | 连续 100 次 Responses，固定 10 组各 10 轮，覆盖原生续聊、工具结果、跨路线可移植回放，另测双会话并发 | 同 D1，核验命中与后续内容，记录随轮次增长 |
| D3 日常界面 | 冷启动、首次唤醒、浏览主要管理页、侧栏非网页功能、打开网页同时执行 D1 | 网关自身仍按峰值分档，外部资源及整组另报 |
| S1 边界压力 | 4、16、32、接近 64 MiB 的合法请求及超限样例，gzip/zstd/chunked、大图、长 SSE、4/8 路并发、竞争池 | 分报峰值、是否越过两档、回落、成功率及拒绝原因。大请求属于网关负载，不能扣作外部资源 |
| S2 耐久 | 主窗和浏览器各开关 30 次，另做至少 8 小时混合负载，条件允许延长至 24 小时 | 分段比较稳定期和回落值，排查持续增长、未释放订阅、句柄与重复对象，未跑满不得声称通过 |

D1 默认固定 16 KiB 非流式输出、256 KiB SSE 传输、模拟上游首块延迟 20 ms。固定 SSE 分帧、工具参数、回放开关和输出字节，单路与双路分表。D2、D3 记录实际输入增量，保持前后相同。将冷启动至就绪、首次交互、稳态分段，但不得删掉启动阶段峰值。I0/I1/I2 静默期须无在途业务请求，后台维护照常运行。额外记录有未保存编辑或后台任务阻止卸载的情况，不得清空状态伪造空闲。

**决策顺序**

1. 先判正确性。全量回归、实际发送内容、鉴权、完成状态、账本、UI 恢复都通过后才判性能。按同负载三轮 P95 的中位数比较网关附加首字延迟，目标回退 ≤5%，同时列各轮范围、吞吐、成功率、429 数和界面首次恢复耗时。噪声跨线时追加成对复测，不能通过增加拒绝或丢请求换取收益。
2. I0、I1、I2 分别给出 64 MiB 结果。D1～D3 全部观测峰值 ≤128 才算日常优先目标达成。首次越线先定位对象、调用阶段及复现频率，逐一验证适用的 P1～P6，记录继续削减会损害的能力或实测无收益的原因。
3. 仍有场景超过 128 且全部 ≤256 时，按用户已同意的备用峰值交付，列出越过 128 的场景和最坏数字。不得改写成 128 已通过。超过 256、静默超过 64、关键场景缺测时分别标未达标或未验证。S1 单列极限负载，不宣称全场景限额；其峰值即使超过 256 也必须明列原因与下一步。S2 不得存在未解释的持续增长。
4. 保留外部资源开关前后数据。例如同一时刻网关 116、浏览器 220、总量 336 MiB 时，网关该采样点仍在优先档。网关 165、网页 0 时只有备用档可能通过。静默 80 即使峰值 120 也要报告静默未达标。以上为判定示例，不是实测。

### 4. P1～P2 降低桌面常驻

**P1 延迟主页面，保持后台独立运作。** 修改 `src/LLMGateway.App/` 下的 `App.xaml.cs`、`MainWindow.xaml.cs`、`MainPage.xaml.cs`、`MainPage.Sync.cs`，沿用 `SingleInstanceGuard`、`TrayIcon`、`AutoStartManager`。现有 `App.OnLaunched` 在判断静默后仍创建窗口，`MainWindow` 构造函数立即导航到主页面。托盘依赖窗口句柄，第一批保留轻量窗口和 DispatcherQueue。

1. 将构造函数中的导航移入幂等的 `MainWindow.EnsureMainPageAsync()`。由普通启动、`App.ShowMainWindow`、托盘恢复、第二实例唤醒和托盘不可用回退共用。仅 UI 线程建控件，同时到达的请求共享一次初始化，失败清理进行中状态、显示可恢复错误并允许下次重试。静默期间不导航、不创建供应商卡片或图表。保留 `App.StartGatewayAsync` 的锁、首次 Key 引导和原有启动错误处理，禁止重复创建 Host。
2. 从 `MainPage.ReloadAsync`、`InitializeWebDavAutoSyncAsync`、`RefreshWebDavAutoSyncScheduleAsync` 和 `RunWebDavAutoSyncAsync` 提取由 App 持有的 `WebDavAutoSyncController`。复用原协调器、设置键、15 分钟周期和互斥规则。页面订阅状态，卸载只退订。设置变更、手动同步和退出排空均连接同一个所有者。托盘设置提前从现有仓储读取。核对 `App` 所有 `CurrentPage` 调用，将必须常驻的 Codex 快捷状态、额度保护和侧栏模型状态接至现有服务，纯导航命令才加载主页面。避免静默时误报未连接。
3. 使用隔离 WinUI 宿主验证静默时 `CurrentPage == null` 且授权 API 能服务、首次唤醒只构造一次、端口占用、托盘失败、快速开关、第二实例及安装器提前请求退出。验证无主页面时后台同步只执行一次、侧栏可独立启动、关闭主窗口不中断 SSE。

**P2 回收可重建内容。** 修改 `DeferredSectionState.cs`、`MainPage.xaml.cs` 的 `OnMainWindowVisibilityChanged`、`Page_Unloaded`、`EnsureSelectedSectionInitializedAsync` 及对应分区。当前 `SetVisible(false)` 仅折叠。新增显式 `TryUnload` 并以单个可取消的回收调度器管理空闲期限。先试离开分区 2 分钟、收回托盘 3 分钟，作为实验参数，不增加用户设置。

- 先释放统计图表、日志、列表投影和可重建图片。停止对应计时器，取消读取，递增刷新代次，解绑事件、数据源和旧引用，重置分区初始化标记后再令 `IsLoaded=false`。逐个审查 `x:Load`、命名控件和绑定，禁止收回后后台代码访问控件触发重建。还原时按最新快照重建并恢复必要导航状态。禁止在列表项事件栈中重建集合。
- 页面存在未保存编辑、保存失败、登录、模态框、测试或导入任务时跳过对应回收，不自动选择保存或丢弃。复用 `HasProviderChangesBeforeExit` 并补齐其他编辑状态。只有实际退出才走 `ResolveProviderChangesBeforeExitAsync`。用户重新激活时取消过期任务，回调检查窗口代次及对象身份。若分区释放仍不足，再试安全卸载整个 MainPage，同时解除 Frame 历史、App 事件及后台任务对旧页的引用。
- 在 `InspirationWindow.UpdatePageActivation`、`SidebarBrowserPage.ProgressChecks.cs` 的 `NotifyPaneActiveChanged`、`SidebarBrowserPage.xaml.cs` 的标签切换、`CreateWebViewAsync` 和 `ReleaseWebView` 处统一管理活动状态。先验证实际 SDK 支持，非活动页使用 Low，恢复 Normal。确实可暂停的页面才选择 TrySuspendAsync/Resume，避免与前者叠加。无法判断下载、登录、媒体、表单或进度检查安全性时保留会话，不强制销毁。挂起失败时保留原状态，恢复竞态按最新标签和代次校正。关闭仍解绑并 Close。参考 [WebView2 内存管理](https://learn.microsoft.com/en-us/microsoft-edge/webview2/concepts/performance)。
- 真实宿主覆盖点击、键盘、缩放、窄窗、主题、编辑草稿与保存失败、侧栏独立操作、切标签、浏览器还原、晚到刷新和 30 轮反复进入。仅通过规则测试不能判定回收有效。

### 5. P3～P5 减少请求和回放副本

**P3 原生 UTF-8 路径。** 先做原生 Direct Codex 和普通 Responses 可直接转发的场景，逐条证明可复用。原入口 `RequestBodyReader.ReadUtf8Async` 会把完整缓冲区解码为字符串。接近 64 MiB 的 ASCII 或 Base64 正文在两份表示同时存在时，仅这部分就可能接近 192 MiB。

1. 在 `src/LLMGateway.Server/ResponsesEndpoint.cs` 的 `HandleAsync` 复用 `RequestBodyReader.ReadUtf8PayloadAsync`。新增请求作用域内部类型 `ResponsesRequestPayload`，持有只读 UTF-8、按需解析的文档与必要时才生成的一份兼容字符串。用完即释放，禁止借用已释放的 JsonDocument、捕获整份请求到长寿命缓存或让诊断提前解码全部正文。验证解析错误、BOM、无效 UTF-8、重复属性及未知字段的旧行为。记录内容长度、线上流量、解压后长度和序列化后长度四道检查，不能把 20/64 MiB 上限当作解压器预分配大小。
2. 调整 `ResponsesConversationReplayStore.PrepareRequest/PreparePortableRequest` 的只读检查，让无需展开的原生请求复用已解析根和原字节。必须先完成调用方、route、账号、凭据、历史来源、opaque 项、工具闭合与重复 ID 校验。遇到需要跨协议转换、回放展开、压缩或兼容修复的请求，继续走原等价路径，逐项迁移。已知拒绝不能靠切换路径绕开。普通路径不得同时常驻原文、准备后文本和上游文本。
3. 保持 provider admission 之后才生成发送正文。在 `ForwardCodexAsync`、`OAuth/CodexFastModeRequest.Apply`、`OAuth/CodexResponsesRequestNormalizer.Normalize`、`OAuth/CodexResponsesExecutor.cs` 的 `ICodexResponsesExecutor.ExecuteAsync` 与 `CodexResponsesExecutor.ExecuteAsync`、`src/LLMGateway.Providers/Codex/CodexResponsesClient.SendAsync` 串接字节重载。保留旧字符串调用者和测试替身兼容。使用结构化写入器按原顺序完成模型、Fast Mode、系统角色、工具 ID 等必要变更；无需重写时直接用 `ReadOnlyMemoryContent`。保持 Content-Type、转发头、session、turn-state、实际路由预算和最终 413 检查。先比较新旧上游语义及需原样保留的字节，再切换。
4. 每次重试重新创建 HTTP 消息，共享不可变正文，直到最后一次发送结束才归还其缓冲区。保留 401 刷新、凭据复核、响应头前传输重试共用预算及已开始下游交付后禁止重放。超时、断连、取消、异常均释放租约，池化敏感数据归还前清理。无证据时不改 Chat、竞速策略或其他供应商的协议。

**P4 增量采集可回放数据。** 修改 `ResponsesDeliveryTracker.Append/ObserveJson`、`ResponsesEndpoint.CopyResponsesBodyAsync`、`ResponsesCopyStream.ObserveWrite/Complete`、`UsageCapture`、`FinalizeDirectStreamingDeliveryAsync` 及外层结束处理。当前有保存回调时会创建整流镜像，`ParseCompletedResponse` 还会重新分行解析。

- 新增请求作用域的 `ResponsesReplayAccumulator`，让交付跟踪器把成功写出的完整事件交给它。只解析一次，增量保留必要的 `response.output_item.done` 和 `response.completed`，复用 `MergeStreamedOutputItems` 的顺序、合并与去重规则。完成帧可能不含先前的工具项，禁止只取末帧。给存储增加接收结构化结果的内部重载，保留原字符串解析入口供未迁移适配器使用。
- 终态判断、usage、TTFT 和回放可保存性分别维护。保持原有完成证据及快照校验差异。只处理实际写成功的字节，覆盖跨缓冲 UTF-8、CRLF、多行 data、事件类型冲突、断流、客户端取消、失败帧、重复完成、缺失状态和 usage 尾帧。存储成功、确定拒绝和未完成分开记录，禁止完成回调与 finally 重复写入或重新保存全流。回放过大时按现有拒绝语义处理，不截断已交付输出、不伪造快照成功。
- 为单帧及待合并项单独设有界生命周期，按最终等价条目判断容量。不能仅因累计 SSE、重复项或原请求超过 8 MiB 就提前拒绝原本可存的快照。无法证明等价的路径在开始转发前选择既有有界处理，禁止中途切换导致丢帧。保留非流式、`RequireFullResponsePayload`、压缩检查点及专用适配器所需的完整内容。竞速只允许胜者写入历史和账本。

**P5 紧凑回放。** 在 `ResponsesConversationReplayStore.TryStoreCompletedCore`、`Entry`、读取/折叠历史和 `EvictToBounds` 处消除为计量而生成完整 UTF-16 字符串的做法。先用相同序列化选项直接计量 UTF-8，再对实测占用高的语义项使用不可变、精确长度的 UTF-8 字节存储。保留检索所需最小索引，命中时短暂解码，避免双份常驻、重复持有父链或用很小的切片引用大缓冲。锁内只做必要核验和原子更新，锁外准备后复核父项、分区和过期，禁止晚到写入复活已过期链。

- `ResponsesReplayStores` 有 DirectLegacy、RaceLegacy、Portable 三仓，各自默认 512 条、单条 8 MiB、总量 32 MiB、链长 64、TTL 2 小时。保留 `ReplayCacheCleanupService` 每分钟清理及请求时检查。分仓报告逻辑字节和实际持有量，不将容量相加当作当前消耗。
- 保持调用方、供应商、账号、凭据、route、原生推理与可移植历史分区。测试驱逐、过期、折叠、压缩重置、父项缺失、并发读写、凭据撤销、跨账号与重启。快照不足时仅携带 previous_response_id 的请求沿用现有明确错误，完整历史可按原规则继续。
- 用同一组场景测量 `DeepSeekThinkingReplay.cs` 和 `OAuth/AntigravityThoughtSignatureStore.cs`，只有发现实际热点才调整存储形式。共享容量只做影子测算，报告会多淘汰哪些有效链。未经另行确认不得缩短 TTL、降低现有容量、合并身份分区或持久化会话正文。

### 6. P6 运行时实验与 P7 决策

查验实际发布程序的 runtimeconfig 和 GC 模式。仅在隔离子进程分别传入 `DOTNET_GCConserveMemory` 的默认值、5、7，单变量对比回落、LOH 碎片、暂停、吞吐和首字延迟。对缓冲池、SQLite 原生缓存、连接池分别用归因证据决定是否实验。禁止全局修改环境、每请求清连接池或缩短在途租约。仅有重复收益且无回归时才在 `src/LLMGateway.App/LLMGateway.App.csproj` 用 `RuntimeHostConfigurationOption` 固化选定的 `System.GC.ConserveMemory`，复核最终发行清单，详见 [.NET GC 配置](https://learn.microsoft.com/en-us/dotnet/core/runtime-config/garbage-collector)。

若 P1～P6 后静默仍超过 64，使用同配置、同数据对比独立 Server、轻量窗口、完整主界面卸载后和请求后各组。先判断差额来自活跃历史、托管堆保留、原生窗口还是后台服务。仅当独立后端接近目标且 WinUI 确认为主要差额时，提出 P7 后台核心与按需 UI 分进程的独立决策，估算启动延迟、双运行时开销、单实例、IPC 身份验证、升级退出和故障恢复。此轮不直接拆进程。即使以后拆分，所有自有进程仍合并计量。

### 7. 回归和执行命令

在仓库根目录按阶段执行。以下为未来实施要求。每条命令均核对退出码、测试发现数和结果，失败先定位并与干净基线逐项比较。不可运行的验证层级必须单列。

**构建、定向与全量。** 在 `tests/LLMGateway.Tests` 增加 `DesktopMemoryLifecycleTests`、`ResponsesPayloadMemoryTests`、`ResponsesReplayAccumulatorTests` 和 `MemoryBudgetAccountingTests`。计量测试覆盖异时峰值、外部进程误归属、PID 复用、缺样及 64/128/256 边界。补充真实 Kestrel 的 20/64 MiB 边界、65 MiB 超限、gzip/zstd、chunked、规范化后超限及零上游尝试检查。覆盖重试实际字节、缓存键、加密推理、同名工具、跨分区拒绝、完整历史恢复、回放溢出、取消及下游写失败。测试内容和凭据不得进入报告。

```powershell
dotnet restore LLMGateway.slnx -r win-x64 -p:Configuration=Release -p:EnableMsixTooling=false
dotnet build LLMGateway.slnx -c Release -p:EnableMsixTooling=false --no-restore --no-incremental -m:1 -nodeReuse:false
$filter = 'FullyQualifiedName~MemoryBudgetAccounting|FullyQualifiedName~DesktopMemoryLifecycle|FullyQualifiedName~SingleInstanceGuard|FullyQualifiedName~InspirationWindowLifecycle|FullyQualifiedName~SidebarBrowser|FullyQualifiedName~RequestBodyReader|FullyQualifiedName~ResponsesPayloadMemory|FullyQualifiedName~ResponsesEndpoint|FullyQualifiedName~CodexResponses|FullyQualifiedName~ResponsesDeliveryTracker|FullyQualifiedName~Replay|FullyQualifiedName~Compaction|FullyQualifiedName~RaceResponses'
dotnet test tests/LLMGateway.Tests -c Release --no-build --no-restore -m:1 --filter $filter
dotnet test tests/LLMGateway.Tests -c Release --no-build --no-restore -m:1
pwsh -NoProfile -File eng/Validate-Project.ps1
```

**桌面验证与发行对照。** 先在隔离基线工作区保留 x64 自包含 staging，候选在实施工作区另建。用 `-KeepStaging` 的实际输出目录，避免覆盖已有安装器。两份发布物应有相同编译选项。若基线不应生成安装器，复用 `eng/Build-Installer.ps1` 的 restore/publish 属性直接发布到独立临时目录。既有 UI 脚本只覆盖局部功能。真实桌面 I0～D3、浏览器与卸载恢复必须由 P0 新增的驱动另外执行。

```powershell
pwsh -NoProfile -File eng/Validate-CodexConnectionUi.ps1 -Width 480 -Theme Dark
pwsh -NoProfile -File eng/Validate-ProjectMemoryUi.ps1
pwsh -NoProfile -File eng/Build-Installer.ps1 -Architecture x64 -KeepStaging
pwsh -NoProfile -File eng/Build-Installer.ps1 -Architecture arm64
```

**性能工具契约。** 保留原有 `--output` 后端命令；P0 新增下方 `--desktop-baseline`、`--desktop-candidate`、`--suite`、`--rounds`、`--duration-hours` 和 `--output-dir`，同步写入工具 README。它们在设计时尚不存在。用 `$baselineDir` 和 `$candidateDir` 分别指向核实过的独立发布目录，禁止按最近修改时间猜测路径。驱动拒绝同一目录、安装目录、非预期程序、共享数据根和端口冲突。基线先用同一工具单独采集并冻结。若只给 `--desktop-baseline`，仅运行基线；成对模式重新交替测量。长测单列，不用缩短的快测宣称通过。

```powershell
$runDir = Join-Path 'artifacts/memory' ([Guid]::NewGuid().ToString('N'))
$bench = 'tools/LLMGateway.PerformanceBenchmarks'
dotnet run --project $bench -c Release -- --output "$runDir/backend.json"
dotnet run --project $bench -c Release -- --desktop-baseline "$baselineDir" --suite core --rounds 3 --output-dir "$runDir/baseline"
dotnet run --project $bench -c Release -- --desktop-baseline "$baselineDir" --desktop-candidate "$candidateDir" --suite core --rounds 3 --output-dir "$runDir/core"
dotnet run --project $bench -c Release -- --desktop-baseline "$baselineDir" --desktop-candidate "$candidateDir" --suite stress --rounds 3 --output-dir "$runDir/stress"
dotnet run --project $bench -c Release -- --desktop-baseline "$baselineDir" --desktop-candidate "$candidateDir" --suite endurance --rounds 1 --duration-hours 8 --output-dir "$runDir/endurance"
pwsh -NoProfile -File eng/Smoke-PublishedApp.ps1 -PublishDirectory "$candidateDir" -GatewayPort 0
```

`core` 包含 I0～I2、D1～D3 及外部资源对照，`stress` 包含 S1，`endurance` 包含 S2。三轮适用于短场景，8 小时耐久单独跑一轮基线和一轮候选。现有启动脚本只证明进程、窗口、端口及临时数据库可用。由桌面驱动另行验证隔离 `GET /` 版本、未授权 `/v1/models` 和 `/mcp` 返回 401、授权模型目录可用，并完成实际请求。只有自包含桌面实测可判断桌面预算。

### 8. 交付与停止条件

- 每批输出一张可复算的表，列出场景、基线和候选的静默 P95、最大值、外部资源、同期整组总量、Private Bytes、GC、TTFT、成功率、回落时间和差异原因。报告触发备用峰值的场景、已尝试方案、继续压缩的具体代价、压力超限和剩余风险。无法证实的原因标为假设。
- 独立判定静默 64、日常峰值 128 或备用 256、压力与耐久、协议与 UI 正确性。任一未通过或缺证据都不得描述为全面达标。保留安全改动和证据，不提交为完成版本。不得把模拟上游、宿主 smoke、构建成功或生成安装器表述为安装或真实客户端验收。
- 实施获授权且达到适用验收条件后，按实际开发基线和交付手册处理版本。跨模块产品改动按次版本规则同步 `Directory.Build.props`、清单和相关元数据，更新 `CHANGELOG.md`、必要的架构及使用说明。最终二进制变化后重跑对应验证，交付主工作区 `Release/` 下两个架构的安装器路径。只提交任务文件并推送开发分支，未经收尾指令不合并 main、不发布、不安装。
- 最终回复先给网关自身和含外部资源的实测结果，再给分支、版本、commit、推送、测试数、构建警告、门禁、失败基线对比及未验证层级。方案阶段只交本文，不触发任何实施操作。
