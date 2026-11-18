# LLM Gateway 开发规范

本文件面向在本仓库工作的开发者与编码 Agent，只记录长期有效的项目事实、实现边界和交付规则。版本记录、发布结果和逐轮排障过程分别写入 `CHANGELOG.md` 与 `docs/history/`，不在这里追加。

## 工作阶段与协作

- 按用户指令区分“方案设计”“Agent 方案设计”“执行既有方案”和“普通开发 / 排错 / 只读分析”，不擅自跨阶段。
- 方案设计先阅读相关实现，说明调用链、技术路线、关键决策、影响范围、风险和实施顺序；除非用户明确要求，否则不修改代码、不更新版本、不提交、不推送。
- Agent 方案设计面向下一轮执行模型，必须给出可直接施工的独立 `Implementation Brief`：明确文件、模块、类型与接口，调用链和数据流，错误处理、并发与兼容边界，复用组件、禁止修改范围、实施顺序及测试验证方式。不得无故推翻已确认决策；代码证据与方案冲突时，先核实并做最小必要调整。
- 执行既有方案时以确认的方案为主要依据，不重新设计；普通开发、排错和只读分析按用户当次授权范围实施。
- 除强串行或简单任务外，复杂工作先划分独立边界，可使用子代理并行处理；子代理任务必须说明目标、文件或模块范围、已知证据、禁止修改范围和验收条件。主代理负责证据、架构决策和最终验收，不能把尚未定位的问题直接下派。
- 安装工具、插件或程序时，用户未指定路径或程序只能安装到 C 盘，必须先询问安装地址。

## 项目定位

LLM Gateway 是 Windows 原生本地 LLM 供应商聚合与 OpenAI 兼容网关。管理 UI 与 Kestrel 网关运行在同一进程中，默认下游地址为 `http://127.0.0.1:8317/v1`；通过 Local API Key 统一访问固定模型映射与显式竞争池。

- 技术栈：.NET 10、C#、WinUI 3、Windows App SDK 2.3、ASP.NET Core Kestrel、EF Core、SQLite。
- 项目分层：`App`、`Server`、`Core`、`Infrastructure`、`Providers`。
- 目标框架：`net10.0-windows10.0.26100.0`，桌面应用为 unpackaged、自包含发布。
- 设计约束以根目录 `设计指标.md` 为准；模型架构、存储和诊断说明分别见 `docs/model-architecture.md`、`docs/storage-layout.md`、`docs/diagnostics.md`。

## 开始工作

1. 阅读本文件、`README.md`、`CHANGELOG.md` 和与任务直接相关的设计文档。
2. 检查 `git branch --show-current`、`git rev-parse HEAD`、`git remote -v`、upstream 与 `git status`。
3. 先定位现有实现和调用链，不要凭需求重造架构。
4. 复杂任务拆分为可独立验证的切片；运行最接近改动的测试，再运行全量验证。
5. 实际修改完成后，默认完成相关测试、Release 构建、版本更新、Git 提交和当前分支推送；仅产品功能或行为更新需要发布双架构安装器和 GitHub Release，只读分析、方案设计、纯文档维护及明确禁止交付的任务除外。

## 常用验证命令

所有命令在仓库根目录执行：

```powershell
$env:MSBUILDDISABLENODEREUSE = '1'
$env:DOTNET_CLI_USE_MSBUILD_SERVER = '0'
dotnet restore LLMGateway.slnx -p:EnableMsixTooling=false
dotnet build LLMGateway.slnx -c Release -p:EnableMsixTooling=false --no-restore --no-incremental -m:1 -nodeReuse:false
dotnet test tests/LLMGateway.Tests -c Release --no-build --no-restore -m:1
pwsh -File eng/Build-Installer.ps1
```

- 受限沙箱可能无法完成 MSBuild 节点通信、PRI 临时文件移动或 VSTest 回环连接；此时改在允许的宿主环境重跑同一命令，并区分环境阻塞与源码回归。
- 冒烟检查：隔离启动后 `GET /` 返回当前版本，`/v1/models` 与 `/mcp` 在无凭据时返回 401。
- 不要用开发探针直接访问正在运行的 8317/3080，除非用户明确要求现场验收。
- 构建脚本只生成安装器，不自动安装或启动安装程序。

## 架构边界

- `GatewayHost.CreateHost()` 是唯一的网关 host 构建点。新增端点和 DI 注册应接入该路径，并复用现有 endpoint mapping 方式。
- `GatewayRuntimeConfiguration` 持有运行期配置与目录快照。配置保存通过 `reload.requested` 通知 `GatewayReloadWatcher`，再执行热重载；新增设置必须补齐持久化、热重载和运行期属性。
- `GatewayCatalog.GetEnabledModels()` 决定模型可见性。天然暴露 ID 优先使用 `供应商名称/模型名称`，冲突时稳定追加 `[供应商 ID/模型 ID]`；既有 ID 的兼容查找不能随意破坏。
- 下游协议包括 `/v1/chat/completions`、`/v1/responses` 和 `/mcp`。协议转换要区分原生支持、兼容转换和明确拒绝，不能静默丢弃语义。
- Direct 模型始终绑定单一 `ProviderModel`；禁止隐式自动 Failover、Round Robin、最低延迟或最低成本路由。只有用户显式配置的竞争池可执行池内竞争或保底。
- Responses 历史必须遵守来源路由和认证分区：第一方 opaque reasoning、`encrypted_content`、原生压缩摘要只能回到同源 route；第三方 route 只接收语义历史。会话语义历史应 append-only，跨 route 不承诺共享上游缓存键。
- 竞争池是稳定的逻辑 route。落选候选的内容、用量和 opaque state 不得污染会话；只有已交付 winner 的响应可进入快照。
- 模型能力门只拒绝显式 `Unsupported`；未知能力默认允许请求进入上游，由上游判定。新增能力门必须沿用 `allowUnknownCapabilities: true`（启用未知能力时的既有语义），拒绝错误应点名具体能力。
- 使用统计通过 `SqliteUsageLedger` 记录 `logical_requests` 与 `upstream_attempts`，聚合在 Core 的 `UsageAggregator`。未知成本必须保持 unknown，不能伪造为 0。
- MCP 工具遵循 `Server/Mcp/` 的现有模式；工具类型必须是可注册的实例类。新增媒体能力应复用既有能力门、数据限制和账本规则。
- 项目上下文使用 `sk-project-` 专用凭据，并通过 `ProjectContextMcpAccessFilter` 限制工具发现与调用；持有该凭据的客户端只能访问项目上下文工具，不得接触宿主私有识图、搜索或灵感工具。

## 数据与安全

- 数据库位于用户本地数据目录，数据库结构只通过 EF Migrations 演进；禁止回退到 `EnsureCreated`。SQLite 不支持直接 DROP COLUMN，删列必须按现有迁移先例重建表。
- Provider API Key 使用 DPAPI CurrentUser 加密，密文前缀和现有保护器必须复用，禁止写入明文。
- Local API Key 保留 SHA-256 哈希用于鉴权；需要展示时使用受保护的原始 Key 字段，明文只能在 App 内存和明确操作期间存在。
- Codex Client Token 只用于回环请求。有效 token 必须精确匹配本机 Codex 当前凭据，或匹配已登记、可用且未过期的 Codex OAuth 凭据；不得仅凭 JWT 自报账号授权，也不得自动读取或导出系统凭据库。
- `.env`、Token、证书、数据库、用户数据、日志中的正文与凭据不得提交。模板使用 `.example` 后缀；已跟踪的敏感文件需要先解除跟踪并保留本地文件。
- 诊断记录只保存有界元数据，不保存请求正文、响应正文或凭据，也不得伪造上游 attempt、usage 或完成状态。
- 外部请求的凭据只能发往对应供应商、账号和来源分区；竞争池、子代理和跨路由回放必须保留这些边界。
- WebDAV 发布必须使用强 ETag 和 `If-Match` / `If-None-Match` 条件写入；附件需校验内容哈希与目标路径。远端同步数据不得包含本地物理路径，设备 DPAPI 密钥不得进入便携包；关闭 API Key 同步时不得发布或覆盖本机密钥。

## Git 与并行开发

- `main` 是集成与发布线，只接收已验证的提交。开发在 `codex/<主题>` 分支或已登记的隔离 worktree 中进行，不在 `main` 上直接开发；不 force push、不强制 rebase，也不使用 `git reset --hard`、`git clean -fd`、`filter-repo` 或其他历史重写操作。
- 开工前保留其他会话和工作区已有的修改；只暂存当前任务文件。不得把无关改动、用户数据或生成产物混入提交。
- 任务分支合并前先对齐最新 `main`，再重新运行匹配验证。出现冲突、鉴权失败、远端分叉或目标不明确时保留本地工作并报告阻塞。
- `bin/`、`obj/`、`artifacts/`、`Release/`、`.worktrees/`、`work-temp/`、`.dsh-collab/`、临时隔离目录和用户运行数据不提交。
- 任何分支构建不得覆盖正在运行实例的默认输出或用户数据库；使用隔离数据目录和独立端口验证。
- 候选安装器、验证证据、测试数据库和仍有真实未提交修改的 worktree 不属于过期产物。清理前必须确认其归属、用途和变更状态；不确定时保留并报告。

## 版本与交付

- 版本源是根目录 `Directory.Build.props`；App 清单与相关发布元数据必须同步，`eng/Validate-Project.ps1` 必须通过。
- 小修复和小调整递增补丁版本；跨模块功能、协议或架构更新提升次版本。只修改文档、规则或开发脚本的维护提交不构成产品版本更新，不需要安装器。
- 产品更新必须生成并验证 x64 与 ARM64 两个原生自包含安装器，命名遵循 `Release/LLMGateway-Setup-<version>-<arch>.exe`。ARM64 交付必须包含原生 ARM64 二进制，不能用 x64 模拟运行替代。
- 安装器发布前必须通过版本、自包含运行时、XBF/PRI、资源和 PE 架构门禁；记录文件名、大小和验证结果。正式交付不使用 loose publish 或 `bin/Release` 下的非自包含 apphost。
- 本地可再生的安装器与发布压缩包最多保留当前版本和上一版本。只有当前产物已验证、提交、推送并存在后，才允许清理更早产物；不确定归属时保留并报告。
- 每次产品发布在 GitHub 仓库 `WindZero14122/llm-gateway` 创建或更新对应版本的 GitHub Release，上传全部架构安装器和更新说明，并核对标签、文件名、大小与页面可访问性。更新说明包含主要变更、兼容性、验证结果和已知限制。
- 不再上传 OpenList。GitHub Release 失败时保留本地产物，并在最终结果中报告阻塞原因和未发布项。

## 完成标准

- 改动涉及的定向测试通过；共享行为变化应运行全量 Release 测试。
- 完整 Release 构建成功；若存在既有警告，明确列出，不把新错误混作既有问题。
- 版本门禁通过，安装器通过必要门禁，并完成 Git diff 安全检查。
- 提交只包含当前任务文件；推送后核对本地、upstream 与远端 SHA。
- 全量测试出现失败时，与当前 `HEAD` 基线的失败清单逐项比对，不能仅凭通过数量判断是否引入回归。
- 最终说明分支、版本、提交、验证结果、发布结果、与方案的偏差和未验证项。验证失败或任务未完成时不要标记为完成。

## 关键实现陷阱

- 不要删除 publish 所需的 WinUI XAML/PRI 资源步骤；`PublishTrimmed` 必须保持关闭，self-contained 运行时修正目标必须保留。
- ContentDialog 在 UI 线程创建，同一时刻只允许一个；需要二次确认或错误提示时，应等待当前对话框关闭。启动阶段防止网关双 host。
- WinUI `x:Bind` 默认 OneTime。需要更新时必须保证通知源存在；列表控件显式绑定 `ItemsSource`；实现 `INotifyPropertyChanged` 的卡片类沿用普通构造函数模式；图标使用有效 Symbol 枚举，不要依赖 HTML/CSS 式图标字符串。
- `ItemsControl` / `ListView` 的项事件处理期间不得全量重建集合。卡片 `ToggleSwitch.Toggled` 应延迟一帧、校验事件源 `Tag` 与当前数据项一致，并在状态相同时跳过写库。
- HTTP 客户端在后台运行环境可能被代理干扰；已有明确无代理配置的位置不要擅自移除。
- Codex OAuth 的 `redirect_uri` 与 token exchange 必须使用注册的 `http://localhost:1455/auth/callback`；1455 被占用时只允许回退到 1457。回调监听只绑定回环地址。

## 文档归属

- `AGENTS.md`：长期规范、架构边界、硬约束和工作流程。
- `CHANGELOG.md`：面向版本的产品变更、验证与发布结果。
- `docs/history/AGENTS-change-history.md`：从旧 `AGENTS.md` 抽取的历史版本更新记录。
- `docs/history/agents-legacy-20261114.md`：2026-11-14 整理前原文归档，保存旧规范和交接材料全文。
- 设计细节、供应商研究、验收与排查记录保留在 `docs/` 对应主题文档。
