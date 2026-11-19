# LLM Gateway 开发与交付规范

本文件面向在本仓库工作的开发者与编码 Agent，只记录长期有效的项目事实、架构边界、安全约束、验证门禁和交付规则。版本变更、一次性 trace、PR 状态、测试数字和排障经过分别写入 `CHANGELOG.md`、`docs/` 研究文档和 `docs/history/`。

## 工作阶段与协作

按用户指令区分阶段，不擅自跨阶段：

1. **方案设计**：用户说“设计方案”“先出方案”“先分析怎么实现”时进入。先读相关代码，说明当前实现和调用链、推荐技术路线与理由、关键决策、必要备选方案、影响模块、状态/数据/API 变化、风险与高层实施顺序。
2. **Agent 方案设计**：只有用户明确要求“设计 Agent 方案”“给执行模型写方案”或“生成 Implementation Brief”时进入。不得推翻已确认方案；若代码证据冲突，指出冲突并做最小调整。
3. **执行既有方案**：用户说“开始实现”“执行方案”“按 Agent 方案执行”时进入。以确认的总体方案和 Implementation Brief 为主要施工依据，不重新设计；仅在代码事实冲突时做最小必要偏差并汇报。
4. **普通开发 / 排错 / 只读分析**：按用户当次授权范围工作。只读调查不得因发现明显问题就自动进入修改、提交或发布。

方案设计阶段除非用户明确要求实现，否则不修改代码、不更新版本、不提交、不推送。用户要求只读、不提交或不发布时，该限制覆盖默认交付流程。

复杂任务由主 Agent 先确定模块边界、证据和任务拆分，再尽量使用子代理并行处理独立切片。子代理任务应包含明确目标、文件范围、已知证据、禁止修改范围、验收条件；主 Agent 对架构、证据、最终验证和技术决策负责，不能把尚未定位的问题直接下派。

Agent 方案设计的最终产物必须包含独立的 `Implementation Brief`，用命令式语言明确：

- 修改哪些文件、模块、类和函数；
- 新增或修改哪些类型、接口、配置键和 API/IPC；
- 如何接入现有调用链，数据、状态和生命周期如何流动；
- 错误处理、并发、重试、fallback 和兼容边界；
- 复用哪些现有组件，禁止修改或无关重构的范围；
- 实施顺序、测试范围、回归点和最终验证命令。

安装工具、插件或程序时，用户未指定安装路径，或程序只能安装到 C 盘，必须先询问安装地址。

## 项目定位

LLM Gateway 是 Windows 原生本地 LLM 供应商聚合与 OpenAI 兼容网关。管理 UI、WinUI 3 桌面壳和 Kestrel 网关在同一进程中运行；默认下游基址为 `http://127.0.0.1:8317/v1`，通过 Local API Key 统一访问显式 Direct 映射和显式竞争池。

- 技术栈：.NET 10、C#、WinUI 3、Windows App SDK 2.3、ASP.NET Core Kestrel、EF Core、SQLite。
- 分层：`App`、`Server`、`Core`、`Infrastructure`、`Providers`、`tools` 和独立 smoke/test 项目。
- 目标框架与 SDK：`net10.0-windows10.0.26100.0`，SDK 固定规则见 `global.json`。
- 桌面交付：unpackaged、self-contained、单入口 All-in-One 程序，正式交付不用 loose publish。
- 设计基线：`设计指标.md`；模型目录、存储、诊断和项目上下文分别以 `docs/model-architecture.md`、`docs/storage-layout.md`、`docs/diagnostics.md`、`docs/project-context-spec.md` 为准。

源码版本、构建产物、GitHub 发布、已安装版本和线上实际运行版本是不同状态。不得因版本号更高或安装器已生成就声称已安装、已部署或已真实验收；运行实例应以隔离 `GET /` 或用户明确授权的现场检查为准。

## 开工检查与证据

开始修改前：

1. 阅读本文件、`README.md`、`CHANGELOG.md`、`global.json` 和与任务直接相关的设计/研究文档。
2. 检查 `git branch --show-current`、`git rev-parse HEAD`、`git remote -v`、upstream、`git status` 和必要时的 `git worktree list`。
3. 定位现有实现、调用链、测试和数据边界；不以需求推测替代代码证据。
4. 识别工作区中用户或其他会话已有的未提交文件，予以保留，不覆盖、不混入当前任务提交。
5. 复杂需求、外部协议、不熟悉的 SDK/API 或一次失败尝试后，优先查官方文档、官方仓库、Issue 和上游源码，不在无新证据时反复试错。

当前目录不是 Git 仓库时，不自动 `git init`，不猜测远端或创建 GitHub 仓库，报告并等待用户决定。

## 核心宿主与配置

- `GatewayHost.CreateHost()` 是唯一网关 host 构建点。Server 独立入口、桌面内嵌 host、测试和 smoke 必须共用该路径；新增端点、middleware、hosted service 和 DI 注册接入此处，并复用现有 `Map*Endpoint()` 模式。
- 启动阶段必须防止重复创建网关 host。桌面壳和独立 Server 不应同时绑定默认端口或同一数据根。
- `GatewayRuntimeConfiguration` 是持久化配置的只读运行快照。保存后 App 写数据目录下的 `reload.requested` 信号文件，`GatewayReloadWatcher` 以去重锁轮询并调用 `ReloadAsync()`；信号只跨进程传递“有变化”，不得写入配置正文或密钥。
- 新增设置必须完整接入以下链路：SQLite `app_settings` 键/默认值、读取与校验、运行期属性、保存、热重载、UI 回显、错误恢复和测试。只改 UI 或只改启动读取会导致运行态与重启后行为不一致。
- `GatewayCatalog.GetEnabledModels()` 决定下游可见模型：显式 Direct/竞争池映射加已启用供应商模型。天然暴露 ID 首选 `供应商名称/模型名称`；冲突时稳定追加 `[供应商 ID/模型 ID]`。既有 ID 的兼容查找不得无故破坏。
- Direct 模型始终绑定单一 `ProviderModel`。禁止隐式自动 Failover、Round Robin、最低延迟或最低成本路由；只有用户显式配置的竞争池可执行池内竞争或保底。
- Provider、ProviderModel、ExposedModel 的持久化身份与展示名分离。公开模型改名时要保留稳定身份和兼容解析；不能依赖可变显示名承担路由身份。
- Codex 模型目录使用 `CodexModelIdAlias` 生成目录 slug。持久化模型应优先使用 `llmgw_id_*` 稳定 slug，目录发现、子代理配置、配置迁移和运行时解析必须共用同一转换；旧公开名只在目录中唯一命中时兼容，歧义或缺失映射不得猜测。
- OAuth 目录和推理的客户端版本、`Version`、`User-Agent` 必须与官方兼容要求一致并同步验证。模型列表来自账号实际目录，不硬编码可见模型或绕过账号权限；更新客户端门槛后，用户通常需要重新获取/导入模型并同步 Codex 目录。

## 下游协议与竞争池

- 下游协议包括 `/v1/chat/completions`、`/v1/responses`、`/v1/models`、`/v1/models/codex`、Anthropic `/v1/messages` 和 Streamable HTTP `/mcp`。协议转换必须区分原生透传、等义兼容转换与明确拒绝，不得静默丢弃结构化输出、thinking 签名、工具历史、缓存控制或其他不可等义表达的语义。
- Chat、Responses 和 Anthropic 之间有明确的无损边界。无法等义映射的参数返回带具体 parameter 的结构化错误；未知能力默认允许进入上游，只拒绝显式 `Unsupported`，错误必须点名能力。
- 竞争池是稳定逻辑 route。执行按显式竞争组和保底组进行，首个有意义输出决定 winner；已经向下游交付的流式输出不得被另一个候选替换。落选候选的内容、usage、reasoning、工具状态和 opaque state 不得污染会话或账本。
- `RaceCandidateTransport` / `RaceExecutionService` 必须识别标准与紧凑 SSE `data:`、`[DONE]`、`choices[].finish_reason` 和 Responses 的 `response.completed` / `response.done` / `response.failed` / `response.incomplete`。可信终态已完整写出后，可正常结束排空，不因之后的 producer/EOF/清理异常改写成功。
- 可信完成事件写出前，传输错误记为 502；客户端主动关闭且未完成记为 499 语义；上游超时记 504。不可把“已有文字”或单纯 EOF 当作成功，也不可在交付成功后被清理异常覆盖为失败。
- `ResponsesDeliveryTracker` 只观察实际写出到下游的字节，只有完整 `response.completed` 或非流式的 completed 状态才是完成证据；未终止 SSE、输出文本中出现 "completed"、`[DONE]` 或 `response.completed` 字符串本身不能伪造完成。
- Responses 流若终帧 `response.output` 为空、截断或缺少条目，回放快照以同流 `response.output_item.done` 的顺序为补充来源；终态和 replay 条目应尽快持久化，以便紧接的工具续轮或下一请求能查到。

## Responses 历史、回放与缓存

- Responses 历史必须保留来源路由和认证分区。第一方 opaque reasoning、`encrypted_content`、原生压缩摘要和需要来源校验的原生附件只能回到同源 route；第三方 route 只接收可读语义历史。
- 会话语义历史 append-only；跨 route 不承诺共享上游缓存键。`prompt_cache_key`、retention、options、breakpoint 和工具/缓存配置仅在协议等义时保留，不得无提示地改值、删除或串用。
- 连续请求在同一 Local API Key 分区、同 provider/model/endpoint/protocol/OAuth 账号 route 时，应保留客户端增量请求和 `previous_response_id` 结构；当路由变化或上游无状态时才展开为可移植语义历史。稳定会话标识按 `CodexSessionAffinity` 读取，同一请求的传输重试复用同一会话亲和性，不按每轮生成新 GUID。
- `ResponsesConversationReplayStore` 是进程内有界缓存。保持单条、总量、条目数、链长和 TTL 的限制，不把缓存溢出或淘汰解释为客户端历史丢失；大媒体历史可能命中缓存限制，只有 `previous_response_id` 的后续请求应明确失败，携带完整历史仍可继续。
- 回放来源无法验证、认证分区不符、工具归属冲突或状态被篡改时 fail closed，不伪造 reasoning、工具调用、密文或来源证明。旧快照可重新预热，不阻塞新历史。
- 仅对明确不参与跨供应商语义回放的 replay-only 项在原生校验前丢弃，例如当前策略允许的 `web_search_call`、`local_shell_call`、`local_shell_call_output` 和 `item_reference`。真正需要原生续跑的 `shell_call`、`agent_message` 等不能因携带 opaque 字段而放宽。
- 同一工具调用允许一个调用匹配多个同类型、位于调用之后的有序结果，并允许中间穿插其他历史项；调用重复、结果缺失、类型错配或结果早于调用仍 fail closed。保留所有输入项的顺序和内容，不合并成虚构的单结果。
- 非空但已无法等义重放的第三方工具历史应返回带输入索引、类型和结构原因的结构化错误。不要在未知结构下伪造 `call_id`、借用邻近 ID、把空页面事件改成普通文本，或仅按模型名打补丁。
- 第一方远端压缩可将网关摘要包装为原生压缩项，第三方 route 只可读取可转换摘要；无法读取的第一方加密摘要明确拒绝，不能用占位文字丢掉历史。有限 compact 超时最低 300 秒，显式不限时保持不限时。

## 请求大小、重试与截止时间

- Responses 请求体有多阶段字节预算：认证后的 Codex 原生路径上限为 64 MiB；普通客户端、第三方和竞争池路径为 20 MiB。预算覆盖 Content-Length 预检、压缩/解压读取、序列化上游体和路由准备，不得只修入口一处。
- 本地请求体或序列化体超限统一返回 HTTP 413 `request_too_large`，details 应包含有界元数据如 `limit_bytes`、`observed_bytes_lower_bound`、`failure_phase`、`retry_after_compaction=false`。不得把本地字节限制伪报为模型 `context_length_exceeded`；真实上游上下文超限保留原协议语义。
- 上游响应超出既有网关限制时返回明确的 `upstream_response_too_large`，不能截断后伪装为完整成功。
- 重试必须限定在安全阶段和单请求预算内。Codex 传输重试仅覆盖响应头到达前可识别的 `ResponseEnded` 等情形，当前最多 3 次发送并有界退避；401 刷新与传输重试共用预算；流式已向下游交付后不得重放。竞争池候选不能因一个候选重试扰动池竞争。
- Antigravity OAuth、Codex OAuth、CommandCode 的有限超时最低 300 秒；普通请求仍遵循供应商自己的请求限制。不要用缩小上下文窗口或伪造 token 限制规避超时问题。
- 成功响应正文、错误语义、模型改写、usage 捕获和诊断记录是不同关注点。修改协议链路时检查持久化 replay、usage/attempt、详细日志、压缩、标题等旁路不会改变主响应。

## 数据、凭据与隐私

- SQLite 数据库位于用户本地数据目录。数据库结构只通过 EF Migrations 演进，禁止在生产代码回退到 `EnsureCreated`。SQLite 不支持直接 DROP COLUMN，删列必须按现有迁移先例重建表并保留迁移验证。
- Provider API Key、OAuth refresh token、`client_secret` 和需要恢复的敏感设置使用现有 `WindowsDpapiSecretProtector` / DPAPI CurrentUser 保护与 `dpapi:v1:` 密文前缀，禁止明文落库。密钥解密后只在提供服务所需的进程内存和调用期间存在。
- Local API Key 使用 `sk-local-` 前缀和 SHA-256 哈希鉴权；固定时间比较保持。为展示/复制而保存的原始 Key 只能使用当前 Windows 用户 DPAPI 密文，明文只在 App 明确操作期间进入内存。
- Codex Client Token 仅在 `Codex.AcceptClientToken` 启用时接受，并只处理回环请求。Bearer token 必须未过期、通过 `chatgpt-account-id` 与 token claim 一致性预检，再与本机 Codex `auth.json` 中的当前 access token/account ID 精确匹配（默认 `%USERPROFILE%\.codex\auth.json`，遵循 `CODEX_HOME`），或与网关已登记且可用、未过期的 Codex OAuth access token 精确匹配。JWT claims、账号昵称或任意表头不能单独授权；`auth.json` 必须只读，不得自动刷新、导出或迁移系统凭据库。
- 凭据只能发往对应供应商、账号、端点和来源分区。竞争池、子代理、跨路由回放、余额接口和模型目录必须保留 OAuth/API Key 分区；不得因为候选切换把一个账号的凭据或 opaque state 交给另一账号。
- `.env`、Token、Cookie、证书、私钥、数据库、用户数据、原始请求/响应正文和日志凭据不得提交。模板使用 `.example` 后缀；已跟踪敏感文件需先解除跟踪并保留本地文件。
- 诊断只保存有界元数据和安全错误码，不保存 Prompt、回答、工具参数/结果、媒体、opaque/encrypted state、Authorization、Cookie、API Key、OAuth token 或完整配置数据库。上游错误正文可能回显敏感信息，持久化错误摘要必须使用固定说明或脱敏字段。
- 诊断模式、`DetailedRequestLogging` 和 usage ledger 职责独立。不得以开启诊断自动打开正文日志，也不得把诊断或详细日志复制进长期 usage 数据；日志均应有容量、保留期限和清理策略。
- WebDAV 同步使用端到端加密的 vault、不可变 commit/object 和条件写入。`head` 发布必须使用强 ETag 的 `If-Match`，首次创建可使用 `If-None-Match: *`；拒绝弱 ETag、无条件 PUT，并在提交前探测本地 revision 变化。遇到数据冲突时不得自行选择一端覆盖，必须停止本轮应用/发布并持久化可重放的三方冲突记录及用户决定。
- WebDAV 同步快照只包含 `SyncScopeOptions` 允许的数据。远端对象按 SHA-256 内容寻址并校验长度、哈希、图像签名和目标路径；同步附件单文件不超过 8 MiB、单条目总计不超过 20 MiB。远端项目不得携带本机物理路径、OAuth 账号、设备 DPAPI 密钥或本机 usage 账本；`SyncApiKeys` 关闭时不得发布、覆盖或清除任一设备的本地密钥。

## 用量、成本与诊断语义

- 使用统计通过 `SqliteUsageLedger` 分别记录逻辑请求 `logical_requests` 与实际上游尝试 `upstream_attempts`；聚合逻辑位于 Core 的 `UsageAggregator` / `UsageSummaryAccumulator`。
- 未知 token、价格、成本或缓存值保持 `null`，绝不能伪造为 0。部分已知成本按可计算维度累计并作为有界值表达；所有维度都未知时才返回全部未知。`prompt_tokens` / `input_tokens` 包含缓存读写子集，输入价只按非缓存余量计费。
- 缓存命中率按具有配对已知值的样本计算，不能让未知缓存样本稀释或扩大分母；同时暴露测量覆盖率和样本数。跨供应商、首次预热、缓存过期、合法压缩后的首轮不命中不等于网关缺陷。
- 未实际发送上游的本地拒绝不得记成上游 attempt。只有真实发出的调用记录 attempt 状态、duration、token、cost 和 winner；流式 TTFT/速度样本只在观察到相应有意义输出时记录。
- 诊断终态优先级与用户可见结果一致：已写出可信完成事件后，后续 EOF/断连/清理异常不改写成功；完成前客户端取消记 499，传输/协议失败记 502，上游超时记 504。不得通过诊断记录反向改变主请求结果。
- 流式响应损坏、缺失终态或使用尾部异常时，若已有可信完成帧可保留完成和已解析 usage；未完成输出不得标记成功。

## MCP、项目上下文与本地资产

- MCP Server 以 Streamable HTTP 挂载 `/mcp`；工具类位于 `Server/Mcp/`，必须是可被 `WithTools<T>()` 注册的实例类，并接入 `GatewayHost` 的现有 DI。
- MCP 鉴权和作用域由现有 middleware / `ProjectContextMcpAccessFilter` 负责。项目上下文使用 `sk-project-` 专用凭据；持有该凭据的客户端在 `tools/list` 和 `tools/call` 中只能访问项目上下文工具，不得发现或调用宿主私有识图、联网搜索、灵感库等工具。
- Project Context 使用 `project_context_*` 表族，项目、工作区、工作流、会话、不可变 checkpoint、文档 revision、proposal、credential、event cursor 和记忆分别持久化。工作区路径必须通过 `ProjectPathPolicy` 安全解析，不得接受绝对路径或 `..` 越界，不得跟随重解析点，也不得让解析结果离开绑定根目录。`.git`、`.env`、证书/密钥等敏感内容必须在文档读取、枚举和 MCP 暴露的调用层显式排除；`ProjectPathPolicy` 本身只负责根目录边界和链接安全。
- 项目文档分页读取，内容变化返回明确 hash/revision 冲突；checkpoint append 与 proposal create 使用幂等键，重复请求不能悄悄写出两份不同事实。游标单调，事件与文档变更顺序可审计。
- 项目长期记忆默认项目内共享，workspace 过滤只收窄范围并保留明确项目共享项。只保存稳定决定、约束、事实和偏好，不保存凭据或临时日志。Embedding 由网关指定模型调用并计入 usage；不可用或维度不匹配时保留内容、回退关键词检索，并在结果中返回实际 `searchMode`/warning。
- 记忆内容、标签数/长度、向量维度、候选数、返回数和文档页大小必须遵守 `ProjectContextConstants` 现有上限，超限明确拒绝，不静默截断。`project_memory_forget` 是项目内归档，不能越项目删除。
- MCP 媒体能力复用现有能力门、大小/URL/本地路径限制、内联转换和账本逻辑。识图/视频日志只记录输入类型、MIME、大小和脱敏状态，不记录 data URL、base64、prompt 或完整路径/URL。
- ACP 工具面在官方 ACL/挂起/恢复行为未被真实验证前保持 fail closed。隐藏回调仅允许回环地址和专用桥 token，不能用公开 Local API Key 替代；生产 ACP 适配器不得因有 stdio 测试桥就宣称工具隔离已验收。
- 灵感、项目文件、技能、To Do、余额和搜索是本地管理资产，不是普通网关协议。它们的管理接口默认只接受回环地址与合法 Local API Key；远端引用、HTML/Markdown 或外部 URL 必须按现有安全渲染/下载白名单处理，不自动加载远程媒体或执行脚本。

## WinUI 与状态一致性

- WinUI 控件只在 UI 线程创建和更新。`ContentDialog` 同一时刻只允许一个；处理器调用 `ConfigureAwait(false)` 后又访问控件会在 WinRT 上触发 `RPC_E_WRONG_THREAD`。需要新建对话框时先等待已打开对话框关闭。
- `x:Bind` 默认 OneTime。需要动态更新时必须提供通知源；列表显式绑定 `ItemsSource`；实现 `INotifyPropertyChanged` 的卡片沿用现有普通构造模式和属性通知约定。
- `ItemsControl` / `ListView` 的项事件处理期间不得全量重建集合；卡片 `ToggleSwitch.Toggled` 应延迟一帧、校验事件源 `Tag`/当前数据项一致，并在状态相同时跳过写库。虚拟化容器会回收，不能长期缓存视觉节点或依赖其存活。
- 防止重复提交和晚到覆盖：长任务操作应有进行中状态或互斥；读取带回 revision/token 时丢弃旧结果；保存失败恢复原显示值，保存成功但目录同步失败应保留设置并提示重试。实体身份和数据快照在命令点击时重新解析，避免浮层创建后的路径/模型变化。
- 异步 UI 代码不得让 `async void` 异常逃逸到进程；页面卸载时处理待保存状态并记录，不用阻塞弹窗掩盖清理失败。动态控件、拖拽、焦点、键盘回退和窄窗口布局需有对应 smoke 或宿主测试。
- WinUI 代码中日期/时间模板不要带 XAML 的 `{}` 转义前缀；C# 设置 `DateTimeFormatter` 时使用 `"{year.full}"` 等原始模板。修改 XAML、PRI、图标、主题或 Symbol 时使用有效枚举与真实资源。
- 分支与测试宿主不得覆盖正在运行实例的默认输出、`gateway.db`、Codex 配置或用户数据。需要真实配置时先停服务并复制数据库到隔离目录，使用独立监听端口和显式测试凭据。

## Codex 集成与 OAuth

- Codex 集成的目录同步、连接/恢复、上下文窗口、模型顺序、子代理和 hot reload 是同一配置面。修改共享 `CodexConnectionPanel` 时必须保留既有保存路径、无障碍回退、还原锚点和重启提示；拖拽/卡片操作不能替代键盘可用路径。
- Codex 子代理模型必须解析到已同步目录中的实际 slug。网关管理配置与离线原生配置的读取/写入保持解耦；`FollowMain`、原生锚点和用户手改状态不得互相覆盖。缺失、只存在于旧目录或歧义 slug 时拒绝保存，不猜一个近似模型。
- 连接态模型选择使用网关目录的稳定 slug；应用配置前检查网关集成有效且模型仍在本地 catalog。刷新目录可迁移本网关管理的旧公开名，但不能接管用户未授权或手工编辑的 `[agents]` 设置。
- Codex OAuth 浏览器 PKCE 的 canonical 回调必须为 `http://localhost:1455/auth/callback` 或官方允许的 `http://localhost:1457/auth/callback` 回退；授权和 token exchange 使用同一 redirect URI。监听只绑定回环地址，不能改随机端口、`127.0.0.1` 主机或旧路径来“绕开”注册错误。
- OAuth 回调先验 `state`，token 响应校验错误和账号主体；刷新令牌使用现有 DPAPI protector。高级自定义 OAuth/Responses 参数默认使用内置配置，只有用户显式关闭内置默认并保存后才启用覆盖，旧遗留手填值不能劫持正常登录。
- ChatGPT/Codex 模型目录的 SIWC 授权与 Responses 推理凭据保持分离。目录 token 只发往目录端点，推理 token 只发往登记推理端点；账号目录的模型发现成功不证明该模型真实推理、额度或工具能力已验收。
- Codex 额度保护是请求前拦截：启用时按最新有效 5 小时/周窗口和阈值比较，低于阈值返回明确 quota protection 错误，恰好阈值/以上放行；未知快照不伪造为耗尽。不可借此改写模型 catalog 或绕过账号权限。

## 构建、测试与验证

所有命令在仓库根目录执行。常用完整验证：

```powershell
$env:MSBUILDDISABLENODEREUSE = '1'
$env:DOTNET_CLI_USE_MSBUILD_SERVER = '0'
dotnet restore LLMGateway.slnx -p:EnableMsixTooling=false
dotnet build LLMGateway.slnx -c Release -p:EnableMsixTooling=false --no-restore --no-incremental -m:1 -nodeReuse:false
dotnet test tests/LLMGateway.Tests -c Release --no-build --no-restore -m:1
pwsh -File eng/Validate-Project.ps1
```

- 先运行最接近改动的定向测试，再按风险扩大至全量 Release 测试。协议、路由、回放、账本、迁移、认证和共享 UI 变化通常需要全量。
- 受限沙箱可能无法完成 MSBuild 节点通信、PRI 临时文件移动、回环监听或 VSTest testhost 连接。此时在允许的宿主环境重跑同一命令，并明确区分环境阻塞与源码回归。
- 全量测试失败必须与当前 `HEAD` 基线逐项比对失败清单；不能只看通过总数。既有警告要列出并说明来源，新警告/新错误不得混作既有问题。
- 新增/修改协议行为至少覆盖请求实际发送内容、错误码与 status、usage/attempt、回放或 cache 参数、成功/失败终态，以及不应泄漏的凭据/正文。UI 规则测试不能替代真实 WinUI smoke，smoke 也不能替代安装版和真实客户端验收。
- 启动冒烟使用隔离数据目录和独立端口：`GET /` 返回当前源码版本，未授权 `/v1/models` 与 `/mcp` 返回 401，授权 `/v1/models` 可用；不得用开发探针直接访问正在运行的 8317/3080，除非用户明确进行现场验收。
- 发布计划应区分“单元/集成测试通过”“Release build 成功”“版本门禁通过”“双架构安装器通过”“安装器实际运行/安装”“真实 Codex 或上游端到端通过”。最终必须诚实列出哪些层已证明、哪些未验证。

## 构建脚本与实现陷阱

- 不要删除 App publish 的 WinUI XAML/PRI 复制目标，`PublishTrimmed` 必须保持 `false`，self-contained 运行时库修正目标必须保留。这些目标避免未打包 WinUI 的 `0xc000027b` 启动崩溃和错误 .NET 运行时覆盖。
- 正式发布不使用 `bin/Release` 下的 framework-dependent apphost，也不把 loose publish 目录当交付物。`eng/Build-Installer.ps1` 负责 self-contained staging、版本、XBF/PRI、运行时、资源和 PE 架构门禁；`eng/Publish-App.ps1` 只是兼容入口。
- `eng/Build-Installer.ps1` 只构建安装器，不自动运行/安装/启动 setup。构建默认输出 `Release/LLMGateway-Setup-<version>-<arch>.exe`；`-Output` 只接受仓库 `Release/` 下的 `.exe`。`artifacts/installer-staging` 是可再生临时区，不能在仍有构建/测试或证据需要时清空。
- 发布路径、staging 路径和 Recycle/清理目标必须拒绝重解析点并验证位于预期根目录。脚本在 `finally` 重新解析精确 stage 路径后只删本次唯一目录。
- 不要移除现有无代理配置。后台/沙箱环境的继承代理可能改写本地或官方上游请求；只对明确需要用户代理或代理兼容的 client 使用 `UseProxy=true`，修改网络策略时说明覆盖范围。
- HTTP 客户端使用有界响应、明确 Timeout/截止时间和取消令牌；重试只在幂等或有明确安全证据的阶段。收到响应头或已向客户端交付后，不重放整个请求。

## Git、版本与交付

- `main` 是集成和发布线。开发使用 `codex/<主题>` 分支或已登记的隔离 worktree，不直接在 `main` 开发。禁止 `git reset --hard`、`git clean -fd`、强制 rebase、`filter-repo`、force push 或其他历史重写。
- 开工前检查分支、HEAD、remote/upstream、index 和未提交改动。不得覆盖、混入或替其他会话提交已有修改；只暂存当前任务文件，提交前检查 `git diff --cached`、`git diff` 和敏感/大数据文件。
- 实际完成并验证的项目修改默认同步完成版本、测试/build 验证、commit 和当前分支 push。只读分析、方案设计、纯文档/规则/脚本维护和明确禁止交付的任务除外。
- 版本源是根目录 `Directory.Build.props`；App manifest/发布元数据必须同步，`eng/Validate-Project.ps1` 必须通过。小修复递增补丁版本；跨模块功能、协议或架构变更递增次版本；纯文档和开发规则维护不构成产品版本更新。
- 任务分支合并前对齐最新 `main` 并重新验证。冲突、远端分叉、鉴权失败、保护分支、版本规则或产物归属不明确时保留本地工作，不猜测、不强推、不删不确定文件。
- 推送只到已有 upstream；没有 upstream 时仅使用已确认的 `origin` 并设置 tracking。不擅自推送 `main`。推送后核对本地 HEAD、upstream 和远端 SHA。
- 产品发布必须在 GitHub 仓库 `WindZero14122/llm-gateway` 创建或更新对应版本的公开 Release，上传 x64 与 arm64 全部安装器和更新说明，并核对 tag target、资产文件名、大小、SHA-256 和页面可访问性。Release 说明包含主要变更、兼容性、验证层级和已知限制。
- 不再上传安装器到 OpenList。GitHub Release 失败时保留本地产物，报告草稿/标签/已上传资产的实际状态和阻塞原因，不把“已创建标签”或“曾上传部分资产”当作发布完成。
- 正式产品更新必须交付原生 self-contained x64 与 ARM64 安装器，命名 `Release/LLMGateway-Setup-<version>-<arch>.exe`。ARM64 必须是原生 ARM64 二进制，不能以 x64 模拟结果替代；两架构都通过版本、运行时、XBF/PRI、资源和 PE 架构门禁后保留当前及上一版本。

## 安装器与产物规则

- 所有安装包适配简体中文，固定复用仓库内 `installer/ChineseSimplified.isl` 及 MIT 许可证/来源文件；更新语言文件时同步保留 `ChineseSimplified.LICENSE.txt` 和 `ChineseSimplified.SOURCE.md` 的 attribution。
- 安装器保持稳定 AppId，使后续版本可原地更新现有安装；默认按当前用户安装到用户可选的目录，注册 Windows 卸载项。不要为了测试或“更干净”任意更换 AppId。
- 安装完成页提供默认勾选的“启动 Gateway”，用户可取消；`[Run]` 必须保留 `nowait postinstall skipifsilent`，所以静默安装不会启动。语言、唯一语言声明、AppId、启动项和用户选择目录语义由构建门禁检查。
- `Release/`、`artifacts/`、`bin/`、`obj/`、`publish/`、`.worktrees/`、`work-temp/`、`.dsh-collab/`、隔离目录和用户运行数据不提交。`Release/` 本地产物不是 Git 历史的一部分。
- 可再生的安装器与发布压缩包最多保留当前版本和上一版本，且必须按完整版本/架构组理解，不是按任意单文件计数。当前版本已验证、提交、推送并确认新产物存在后才清理更早版本；优先使用 `eng/Prune-Installers.ps1` 预览，再在确认对应远端 commit 后用 `-Apply`。
- 候选安装器、验证证据、TRX、测试数据库、未完成 worktree 和仍有真实未提交修改的目录不属于过期产物。清理前验证精确绝对路径、大小、版本、归属和 Git 状态；不确定时保留并报告。
- 本地删除不应跨 shell 组合路径枚举与删除。使用 PowerShell 原生 `Remove-Item` / `Move-Item` 或脚本已有安全实现；递归移动/删除前验证解析后的目标仍在预期根内。

## 变更设计硬约束

- 不在无证据时用模型名称、供应商显示名或某个一次现场 trace 做全局规则。优先抽象稳定的协议项、结构化形状、路由身份和认证分区，并给未知结构明确错误或 safe fallback。
- 不把“允许未知能力”改成“默认拒绝未知能力”；不能因缺少目录元数据就拒绝合法上游推理，也不能因可回放就忽略显式能力 Unsupported。
- 不引入共享可变全局状态绕过 DI/运行时配置；缓存和暂存必须按认证/路由/供应商分区，有上限和清理。并发重载、重复保存和晚到回调需幂等。
- 不通过静默截断、占位文本、伪造 ID、伪造成本 0、伪造完成或丢弃 opaque state 换取表面成功。无法等义处理时明确报错，并给出可操作错误码。
- 不擅自重构无关模块、改数据 schema、替换协议库或改变已确认产品语义。新增抽象只在消除真实复杂/重复或匹配现有模式时使用。
- 修改共享文件前先识别栈式/并行 PR 和 worktree 的 base；不能仅因版本号更高就认为新分支包含旧修复。移植功能前确认目标基线是否已有该行为。
- 提交前排除密钥、Token、证书、数据库、用户数据、正文、日志、来源不明大文件和生成产物；不把无关格式改动、重排或本机配置混入提交。

## 完成标准

- 定向测试与风险匹配的全量 Release 测试通过；若失败，和当前 HEAD 基线逐项比对，不把既有失败误当回归或新失败误当既有。
- Release build 成功，区分错误与既有警告；产品修改通过 `eng/Validate-Project.ps1`，安装器通过发布脚本门禁。
- 数据库修改由迁移验证，不依赖 `EnsureCreated`；凭据、正文、物理路径和分区边界检查通过。
- 协议/回放变更覆盖请求发送、错误、usage、终态和跨路由/认证边界；UI 变更覆盖规则测试、UI smoke、窄/宽/主题或在可执行范围内注明未验收部分。
- `git diff` / `git diff --cached` 检查通过，只包含当前任务文件；本地 HEAD、upstream 和远端 SHA 一致。
- 最终汇报包含：分支、版本、commit SHA 与标题、定向/全量测试、build、版本门禁、安装器或 Release、与方案偏差、未验证项和阻塞。任务未完成或验证失败时不标记完成，不把半成品提交成完成版本。

## 文档归属

- `AGENTS.md`：长期工作流程、架构边界、安全硬约束、验证门禁和交付规则。
- `README.md`：面向用户的能力、接入、构建和运行说明；当前源码简介随产品状态维护。
- `CHANGELOG.md`：面向版本的产品行为、兼容性、测试/构建/发布结果和已知限制。
- `docs/history/AGENTS-change-history.md`：旧 `AGENTS.md` 的历史版本记录与实现沿革；不继续追加新的常规发布记录。
- `docs/history/agents-legacy-20261114.md`：整理前规范全文归档；不得用它覆盖现行规则。
- `docs/`：主题设计、供应商研究、协议边界、验收记录与排障证据。一次性 trace、发布 SHA、PR 状态和失败重试细节写这里或 `CHANGELOG.md`，不写进本文件。

新增长期规则前先确认它跨版本、可复用且由代码/已验证行为支撑。临时环境限制、待办、未完成实验和单次验证结果不得升级为永久项目约束。
