# LLM Gateway 项目架构与行为基线

本文记录 LLM Gateway 当前的项目定位、运行宿主、协议边界、数据与安全分区、UI 状态约束和架构变更要求。它面向修改代码的开发者与编码 Agent，描述“系统现在是什么样”和“哪些行为不能破坏”。

本文是长期架构基线，不记录版本发布记录、测试数字、PR 状态或单次排障经过。版本信息见 `CHANGELOG.md`；构建、版本和发布操作见 `docs/build-and-release.md`；工作流程和通用工程规范见根目录 `AGENTS.md`。

## 项目定位

LLM Gateway 是 Windows 原生本地 LLM 供应商聚合与 OpenAI 兼容网关。管理 UI、WinUI 3 桌面壳和 Kestrel 网关在同一进程中运行；默认下游基址为 `http://127.0.0.1:8317/v1`，通过 Local API Key 统一访问显式 Direct 映射和显式竞争池。

- 技术栈：.NET 10、C#、WinUI 3、Windows App SDK 2.3（当前生产引用 WinUI 2.3.0、Foundation 2.3.5、InteractiveExperiences 2.1.3、Runtime 2.3.1）、ASP.NET Core Kestrel、EF Core、SQLite。
- 分层：`App`、`Server`、`Core`、`Infrastructure`、`Providers`、`tools` 和独立 smoke/test 项目。
- 目标框架：`net10.0-windows10.0.26100.0`；SDK 版本与 roll-forward 由根目录 `global.json` 固定。
- 桌面交付：unpackaged、self-contained、单入口 All-in-One 程序，正式交付不使用 loose publish。
- 设计基线：`设计指标.md`；模型目录、存储、诊断和项目上下文分别以 `docs/model-architecture.md`、`docs/storage-layout.md`、`docs/diagnostics.md`、`docs/project-context-spec.md` 为准。

源码版本、构建产物、GitHub 发布、已安装版本和线上实际运行版本是不同状态。不得因版本号更高或安装器已生成就声称已安装、已部署或已真实验收；运行实例应以隔离 `GET /` 或用户明确授权的现场检查为准。

## 核心宿主与配置

- `GatewayHost.CreateHost()` 是唯一网关 host 构建点。Server 独立入口、桌面内嵌 host、测试和 smoke 必须共用该路径；新增端点、middleware、hosted service 和 DI 注册接入此处，并复用现有 `Map*Endpoint()` 模式。
- 启动阶段必须防止重复创建网关 host。桌面壳和独立 Server 不应同时绑定默认端口或同一数据根。
- Windows 桌面入口（含静默托盘入口）注入 Codex OAuth 额度重置通知；独立 Server 不启用。桌面通知开关保存在 `app_settings` 的 `CodexQuotaResetNotifications.Enabled`，缺省开启；保存后直接更新桌面通知状态，无需重载网关。后台按当前启用账号及其身份分区读取已有额度快照，不获取 token、不请求上游、不写入新数据。只报告运行中观察到的重置时段，同一轮合并通知，不在启动或重新打开开关时补发，通知不含账号标识。
- `GatewayRuntimeConfiguration` 是持久化配置的只读运行快照。保存后 App 写数据目录下的 `reload.requested` 信号文件，`GatewayReloadWatcher` 以去重锁轮询并调用 `ReloadAsync()`；信号只跨进程传递“有变化”，不得写入配置正文或密钥。
- 运行期配置按单一不可变快照发布，并为每次发布分配递增 revision。仓储在一致性数据库读取中加载供应商、模型、凭据、路由、搜索配置和相关设置；运行时完成构建与关联完整性校验后，在数据库配置指纹仍匹配的串行化门内原子发布。HTTP 请求入口固定捕获一个快照，目录、路由与配置读取在该请求结束前共用相同 revision。
- Provider API Key 的撤销、禁用、端点改绑和密钥轮换须在每次实际上游 HTTP 发送前从仓储重新核验，包括传输重试与 401 凭据切换；无法验证的旧凭据不发送。该检查不改变显式 Direct 映射和 Race 池候选/胜出规则。
- 新增设置必须完整接入以下链路：SQLite `app_settings` 键/默认值、读取与校验、运行期属性、保存、热重载、UI 回显、错误恢复和测试。只改 UI 或只改启动读取会导致运行态与重启后行为不一致。
- `GatewayCatalog.GetEnabledModels()` 决定下游可见模型：显式 Direct/竞争池映射加已启用供应商模型。天然暴露 ID 首选 `供应商名称/模型名称`；冲突时稳定追加 `[供应商 ID/模型 ID]`。既有 ID 的兼容查找不得无故破坏。
- Direct 模型始终绑定单一 `ProviderModel`。禁止隐式自动 Failover、Round Robin、最低延迟或最低成本路由；只有用户显式配置的竞争池可执行池内竞争或保底。
- Provider、ProviderModel、ExposedModel 的持久化身份与展示名分离。公开模型改名时要保留稳定身份和兼容解析；不能依赖可变显示名承担路由身份。
- Codex 模型目录使用 `CodexModelIdAlias` 生成目录 slug。持久化模型应优先使用 `llmgw_id_*` 稳定 slug，目录发现、子代理配置、配置迁移和运行时解析必须共用同一转换；旧公开名只在目录中唯一命中时兼容，歧义或缺失映射不得猜测。

- Basalt 供应商只连接网关启动并验证的本地进程。托管配置默认使用独立回环端口，局部进程管理不开放给推理 API，配置、凭据和关联路由不参与 WebDAV 同步。见 [Basalt 托管](basalt-managed-provider.md)。

## 下游协议与竞争池

- 模型自定义连接在模型记录上独立保存上游协议、规范化地址和 DPAPI 密文凭据。运行时保持原模型 ID，用独立出站标识和凭据 ID 隔离验权、重试和续聊状态；每次派发前重读已保存模型、所属供应商和凭据绑定。撤销或绑定失效后拒绝发送，不回退到 OAuth、ACP、固定套餐或供应商级 Key。模型自定义连接不进入 WebDAV 同步快照。固定套餐模型启用自定义连接后不再使用该模型的原生入口。

- 百炼与小米 MiMo 专用模型协议只在模型显式配置后使用。可在供应商已配置的任意 HTTPS origin（回环可用 HTTP）上派生该协议的标准操作路径，不按品牌域名过滤，不跟随重定向，不接收请求时提供的上游地址。派发仍要求当前供应商绑定且可验证的 API Key；不会将 OAuth、ACP 或 Token Plan 专用认证作为通用 Bearer 凭据使用。原生语音、图像、向量、重排和视频保留各自报文；视频任务查询仍绑定提交时的本地 Key、供应商、模型、端点和上游凭据。

- 普通 API Key 供应商可通过显式模型级协议接入 `/v1/images/generations`、`/v1/audio/speech`、`/v1/audio/transcriptions`、`/v1/videos`、`/v1/embeddings` 和 `/v1/rerank`。只接受对应模型类型及目录中已启用的 Direct 调用 ID，不接受竞争池或旧兼容别名；百炼旧适配保留原有端点限制。只在已配置的上游 origin 派生对应路径，不跟随跳转，不使用上下游同一个 Key，不保存请求素材或响应。媒体非流式；视频查询和取回必须匹配原 Local API Key、模型、供应商端点和上游凭据，任务表进程内有界，重启后不恢复。

- 判断 / 决策模型使用独立的 `POST /v1/systemone` 下游入口，模型级 `ProtocolOverride` 决定上游协议：`SystemOne` 使用通过契约校验的端点并保持原生请求；`OpenAiDecisions` 使用同一供应商的 Base URL 派生 `/decisions`，把结构化 `state/questions` 转成 OpenAI Decisions choice 问题。两者都只支持非流式 Direct，使用供应商凭据分区，不能作为对话或竞争池候选。灵感优先级用稳定 ProviderModel ID 调用同一执行服务；OpenAI Decisions 不支持的 System One `noul` / `score` 题型必须明确拒绝，不静默降级。

- 下游协议包括 `/v1/chat/completions`、`/v1/responses`、`/v1/models`、`/v1/models/codex`、Anthropic `/v1/messages` 和 Streamable HTTP `/mcp`。协议转换必须区分原生透传、等义兼容转换与明确拒绝，不得静默丢弃结构化输出、thinking 签名、工具历史、缓存控制或其他不可等义表达的语义。
- Chat、Responses 和 Anthropic 之间有明确的无损边界。无法等义映射的参数返回带具体 parameter 的结构化错误；未知能力默认允许进入上游，只拒绝显式 `Unsupported`，错误必须点名能力。
- 竞争池是稳定逻辑 route。执行按显式竞争组和保底组进行，首个有意义输出决定 winner；已经向下游交付的流式输出不得被另一个候选替换。落选候选的内容、usage、reasoning、工具状态和 opaque state 不得污染会话或账本。
- `RaceCandidateTransport` / `RaceExecutionService` 必须识别标准与紧凑 SSE `data:`、`[DONE]`、`choices[].finish_reason` 和 Responses 的 `response.completed` / `response.done` / `response.failed` / `response.incomplete`。可信终态已完整写出后，可正常结束排空，不因之后的 producer/EOF/清理异常改写成功。
- 可信完成事件写出前，传输错误记为 502；客户端主动关闭且未完成记为 499 语义；上游超时记 504。不可把“已有文字”或单纯 EOF 当作成功，也不可在交付成功后被清理异常覆盖为失败。
- `ResponsesDeliveryTracker` 只观察实际写出到下游的字节，只有完整 `response.completed` 或非流式的 completed 状态才是完成证据；未终止 SSE、输出文本中出现 `"completed"`、`[DONE]` 或 `response.completed` 字符串本身不能伪造完成。
- Responses 流若终帧 `response.output` 为空、截断或缺少条目，回放快照以同流 `response.output_item.done` 的顺序为补充来源；终态和 replay 条目应尽快持久化，以便紧接的工具续轮或下一请求能查到。

## Responses 历史、回放与缓存

- Responses 历史必须保留来源路由和认证分区。第一方 opaque reasoning、`encrypted_content`、原生压缩摘要和需要来源校验的原生附件只能回到同源 route；第三方 route 只接收可读语义历史。
- 会话语义历史 append-only；跨 route 不承诺共享上游缓存键。`prompt_cache_key`、retention、options、breakpoint 和工具/缓存配置仅在协议等义时保留，不得无提示地改值、删除或串用。
- 连续请求在同一 Local API Key 分区、同 provider/model/endpoint/protocol/OAuth 账号 route 时，应保留客户端增量请求和 `previous_response_id` 结构；当路由变化或上游无状态时才展开为可移植语义历史。稳定会话标识按 `CodexSessionAffinity` 读取，同一请求的传输重试复用同一会话亲和性，不按每轮生成新 GUID。
- `ResponsesConversationReplayStore` 是进程内有界缓存。保持单条、总量、条目数、链长和 TTL 的限制，不把缓存溢出或淘汰解释为客户端历史丢失；大媒体历史可能命中缓存限制，只有 `previous_response_id` 的后续请求应明确失败，携带完整历史仍可继续。
- 回放来源无法验证、认证分区不符、工具归属冲突或状态被篡改时 fail closed，不伪造 reasoning、工具调用、密文或来源证明。旧快照可重新预热，不阻塞新历史。
- 仅对明确不参与跨供应商语义回放的 replay-only 项在原生校验前丢弃，例如当前策略允许的 `web_search_call`、`local_shell_call`、`local_shell_call_output` 和 `item_reference`。真正需要原生续跑的 `shell_call`、`agent_message` 等不能因携带 opaque 字段而放宽。
- 同一工具调用允许一个调用匹配多个同类型、位于调用之后的有序结果，并允许中间穿插其他历史项。若第三方/无状态/跨路线全量历史在严格顺序、前一轮已闭环配对的前提下复用相同 `call_id`（或存在碰撞的工具项 `id`），可在保留输入顺序、语义内容、客户端可移植历史不变且不改写前置 opaque `reasoning`（`encrypted_content`）绑定项及原生 `previous_response_id` 快路径的前提下，在上游副本中确定性消歧第 2 轮起的 `call_id` 与碰撞工具项 `id`；重叠未闭环调用、结果缺失、类型错配、结果早于调用、同分区的路线归属冲突以及重启后无缓存原生推理的重复调用仍 fail closed。保留所有输入项的顺序和内容，不合并成虚构的单结果。
- 非空但已无法等义重放的第三方工具历史应返回带输入索引、类型和结构原因的结构化错误。不要在未知结构下伪造 `call_id`、借用邻近 ID、把空页面事件改成普通文本，或仅按模型名打补丁。
- 第一方远端压缩可将网关摘要包装为原生压缩项，第三方 route 只可读取可转换摘要；无法读取的第一方加密摘要明确拒绝，不能用占位文字丢掉历史。有限 compact 超时最低 300 秒，显式不限时保持不限时。
- 网关代做的 Codex 压缩使用四节交接摘要（目标与约束、进度与决定、精确上下文、后续步骤），以可选字段保存在 `lgw4`，并在后续轮次首条回放消息中统一包装为 `<context_summary>`。旧 `lgw4` 从已有字段兼容渲染；`lgw1`–`lgw3` 保持原回放格式。摘要须保留事实与证据边界，不能把模型报告伪装成配对工具结果。

## 请求大小、重试与截止时间

- Responses 请求体有多阶段字节预算：认证后的 Codex 原生路径上限为 64 MiB；普通客户端、第三方和竞争池路径为 20 MiB。预算覆盖 Content-Length 预检、压缩/解压读取、序列化上游体和路由准备，不得只修入口一处。
- 普通 Chat 从 UTF-8 解析，兼容转换和详细正文日志按需生成字符串。压缩体边读边解压，分别记录接收体和解压体的超限阶段。普通 Responses 在排队后生成上游正文，常规原生路由直接发送 UTF-8。
- 本地请求体或序列化体超限统一返回 HTTP 413 `request_too_large`，details 应包含有界元数据如 `limit_bytes`、`observed_bytes_lower_bound`、`failure_phase`、`retry_after_compaction=false`。不得把本地字节限制伪报为模型 `context_length_exceeded`；真实上游上下文超限保留原协议语义。
- 上游响应超出既有网关限制时返回明确的 `upstream_response_too_large`，不能截断后伪装为完整成功。
- 重试必须限定在安全阶段和单请求预算内。Codex 传输重试仅覆盖响应头到达前可识别的 `ResponseEnded` 等情形，当前最多 3 次发送并有界退避；401 刷新与传输重试共用预算；流式已向下游交付后不得重放。竞争池候选不能因一个候选重试扰动池竞争。
- Antigravity OAuth、Codex OAuth、CommandCode 与商汤日日新（SenseNova）的有限超时最低 300 秒；普通请求仍遵循供应商自己的请求限制。不要用缩小上下文窗口或伪造 token 限制规避超时问题。
- 成功响应正文、错误语义、模型改写、usage 捕获和诊断记录是不同关注点。修改协议链路时检查持久化 replay、usage/attempt、详细日志、压缩、标题等旁路不会改变主响应。

## 数据、凭据与隐私

- 技能库的绝对路径、入口所有权和迁移恢复记录属于该设备，存于 `IDataDirectoryProvider` 根下的版本化 `skills-mappings.json`，不进入 SQLite、同步、HTTP 或 IPC。自定义库的技能文件是普通目录；Codex 与 DSH 使用逐技能目录联接，Antigravity 使用个人 `skills.json` 的逐技能 `entries`（或在未迁移的整目录联接布局下兼容顶层 `exclude`）。默认共享目录模式支持用户显式确认后先写 `skills.json` 再非递归解除 `~/.gemini/config/skills` 整目录联接切换为逐技能 `entries`，并支持在空普通目录/缺失状态下安全恢复整目录联接且保留当前开关状态。`~/.gemini/antigravity/skills`、`~/.gemini/skills` 与 `~/.gemini/antigravity-cli/skills` 等独立技能根不受个人 `skills.json` 控制，检测到同名技能时只做提示。Codex 的网关开关管理单个 `SKILL.md` 路径，Codex 配置中的名称选择器另按名称作用；DSH 禁用占位只控制用户级技能根，项目级或其它同名来源仍可能生效。回退只处理有所有权证据的入口和仍匹配文件清单的迁移副本。
- SQLite 数据库位于用户本地数据目录。数据库结构只通过 EF Migrations 演进，禁止在生产代码回退到 `EnsureCreated`。SQLite 不支持直接 DROP COLUMN，删列必须按现有迁移先例重建表并保留迁移验证。
- Provider API Key、OAuth refresh token、`client_secret` 和需要恢复的敏感设置使用现有 `WindowsDpapiSecretProtector` / DPAPI CurrentUser 保护与 `dpapi:v1:` 密文前缀，禁止明文落库。密钥解密后只在提供服务所需的进程内存和调用期间存在。
- 上游 HTTP 传输按用途和既有代理策略隔离。`ProviderHttpClientResolver` 使用规范化代理设置与请求用途作为缓存键，LRU 缓存最多保留 64 个客户端；缓存淘汰先摘除旧客户端，调用方租约在响应结束后释放，因此在途推理和 SSE 流不被淘汰打断。共享 sockets handler 使用 15 分钟连接寿命、2 分钟空闲连接期限和 15 秒连接建立超时；连接在归还池后过期，后续请求可重新解析 DNS。客户端仍按目录 30 秒、模型测试 120 秒、推理无限超时；推理期限和取消继续由调用策略负责。命名上游客户端复用相同连接参数，并保留各注册点原有代理和解压配置。
- 通用 OpenAI 兼容供应商可管理多把 API Key，凭据拥有稳定 ID，并绑定供应商端点与协议。默认主备、轮询显式启用；仅明确上游 401 可在同供应商内切换一次，403、429、超时和断连不触发凭据切换。新导入凭据默认停用。
- 多 Key 集合仅留在本机配置库；WebDAV 快照和导入不得发布、覆盖或清除本地多 Key。账本记录每次实际发送使用的凭据 ID，不记录密钥。Responses 原生续聊固定成功回答所用凭据；凭据不可用时返回明确冲突，不以其他 Key 续聊。
- Local API Key 使用 `sk-local-` 前缀和 SHA-256 哈希鉴权；固定时间比较保持。为展示/复制而保存的原始 Key 只能使用当前 Windows 用户 DPAPI 密文，明文只在 App 明确操作期间进入内存。
- Codex Client Token 仅在 `Codex.AcceptClientToken` 启用时接受，并只处理回环请求。Bearer token 必须未过期、通过 `chatgpt-account-id` 与 token claim 一致性预检，再与本机 Codex `auth.json` 中的当前 access token/account ID 精确匹配（默认 `%USERPROFILE%\.codex\auth.json`，遵循 `CODEX_HOME`），或与网关已登记且可用、未过期的 Codex OAuth access token 精确匹配。JWT claims、账号昵称或任意表头不能单独授权；`auth.json` 必须只读，不得自动刷新、导出或迁移系统凭据库。
- 凭据只能发往对应供应商、账号、端点和来源分区。竞争池、子代理、跨路由回放、余额接口和模型目录必须保留 OAuth/API Key 分区；不得因为候选切换把一个账号的凭据或 opaque state 交给另一账号。
- 活跃的 OAuth 管理和供应商余额接口只接受回环 Local API Key，不接受 Codex 推理凭据。DeepSeek 工具续聊的推理缓存同时按下游鉴权身份、供应商和上游凭据分区；没有可信调用方分区的内部请求不读写此缓存。
- `.env`、Token、Cookie、证书、私钥、数据库、用户数据、原始请求/响应正文和日志凭据不得提交。模板使用 `.example` 后缀；已跟踪敏感文件需先解除跟踪并保留本地文件。
- 诊断只保存有界元数据和安全错误码，不保存 Prompt、回答、工具参数/结果、媒体、opaque/encrypted state、Authorization、Cookie、API Key、OAuth token 或完整配置数据库。上游错误正文可能回显敏感信息，持久化错误摘要必须使用固定说明或脱敏字段。
- 诊断模式、`DetailedRequestLogging` 和 usage ledger 职责独立。不得以开启诊断自动打开正文日志，也不得把诊断或详细日志复制进长期 usage 数据；日志均应有容量、保留期限和清理策略。
- WebDAV 同步使用端到端加密的 vault、不可变 commit/object 和条件写入。`head` 发布必须使用强 ETag 的 `If-Match`，首次创建可使用 `If-None-Match: *`；拒绝弱 ETag、无条件 PUT，并在提交前探测本地 revision 变化。遇到数据冲突时不得自行选择一端覆盖，必须停止本轮应用/发布并持久化可重放的三方冲突记录及用户决定。
- WebDAV 同步快照只包含 `SyncScopeOptions` 允许的数据。远端对象按 SHA-256 内容寻址并校验长度、哈希、图像签名和目标路径；同步附件单文件不超过 8 MiB、单条目总计不超过 20 MiB。远端项目不得携带本机物理路径、OAuth 账号、设备 DPAPI 密钥或本机 usage 账本；`SyncApiKeys` 关闭时不得发布、覆盖或清除任一设备的本地密钥。
- WebDAV 下载按对象类型在读取期间限制大小。当本地、远端、同步范围和冲突决定均无待处理变更时，不发布新的不可变版本；不自动删除历史版本。

### 后端日志隐私与留存

- 默认服务器日志为结构化 JSON Lines。只接收固定事件与错误类别、受限异常类型、请求指纹、HTTP 状态和耗时等元数据；不渲染日志模板、作用域、异常消息、堆栈、异常数据或上游错误正文。请求指纹用于跨默认日志与审计关联，不记录客户端提供的原始标识。审计的操作与错误类别采用显式允许列表。
- 默认日志不记录 URL、鉴权头、Cookie、API Key、OAuth Token、提示词或工具参数。用量账本仍记录计量所需的本地模型/供应商标识与指标；未知模型请求不按调用方输入建账，未知错误原因归类为通用错误码。响应转发协议不因日志策略改变。
- 默认滚动文件和详细正文文件分别保留容量限制，保留当前文件和一个轮换世代；写入时以及服务运行期间定期检查七天留存。仅清理产品已知的日志路径，不重写历史日志或配置信息。更新前已有的日志可能仍包含原始内容，应按敏感文件管理。
- 原有授权诊断与 `DetailedRequestLogging` 开关独立，默认日志不会启用正文采集。获准记录的正文仍可能包含用户内容，不应作为普通日志分享；关闭采集不会立即删除此前的文件。

### 配置热重载

- 路由配置的持久化变更和 SQLite `SavedRevision` 在同一事务提交。一次保存可推进多次版本；版本是水位，不是编辑次数。只有运行时使用的字段/设置会推进版本，访问时间、用量和额度采样不会触发重载。
- 每个运行中的内嵌或独立网关独立追踪 `AppliedRevision`。重载开始前读取目标版本，只在成功完成后推进应用水位；重载期间的新提交保持待应用，失败保留待重试，关闭宿主时取消后台轮询和正在进行的重载。不依赖或删除旧 `reload.requested` 文件。
- 桌面端在需要同步 Codex 模型目录时等待同一个网关实例确认保存水位，而不是把文件消失当作生效。普通保存无须等待重载。整库回滚或替换后须重启网关，因为递增水位只在同一数据库内有效。

## 用量、成本与诊断语义

- 使用统计通过 `SqliteUsageLedger` 分别记录逻辑请求 `logical_requests` 与实际上游尝试 `upstream_attempts`；Server 通过单实例 `QueuedUsageLedger` 的有界队列串行写入并合并事务，`RecordAsync` 在批次提交或记录明确的持久化告警后完成。临时 SQLite busy/locked 和 IO 故障会有限重试；队列满时生产者等待，宿主关闭时排空已接收记录，超时会告警未确认数量。重复 `RequestId` 保留原有覆盖语义：逻辑请求仅一条，attempt 明细整体替换。聚合逻辑位于 Core 的 `UsageAggregator` / `UsageSummaryAccumulator`。桌面统计快照由 `UsageAnalyticsAccumulator` 在一次 SQLite 流式读取中生成请求、时、日、月、供应商和模型分组，时段边界及热力图日期按系统本地时区计算，数据库筛选使用 UTC 半开区间；年度 Token 热力图仅保存按日汇总值，不另建数据库表。
- 搜索供应商的日/月/总配额状态由 `SearchQuotaManager` 在进程内维护，持久化快照只在运行时初始化时作为种子；配置热重载不得把旧快照覆盖进程内计数。路由器只返回未超硬配额且未处于熔断冷却的供应商；执行层在供应商锁内原子预占 RPM、日/月/总配额，并在真实发起上游前复核熔断代次。发起前取消或本地拒绝释放预占；每个已发起的成功、失败或取消调用独立结算，失败推进熔断、取消不增加失败数。冷却期到期仅允许一个半开探测，失败重新冷却，成功关闭熔断；竞速胜者返回前等待所有已启动候选结算及配额持久化完成。旧日期迟到结果不得回退当前日/月或熔断状态。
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
- 主窗口首页以外的折叠区块通过可通知的延迟加载状态首次导航时实例化，并在首次加载后保留视觉树，以维持表单和选择状态；Skills、Project Memory 与 Usage 则通过各自的 Frame 延迟创建页面。UsagePage 自主管理统计子视图、分页和取消过期查询，仅通过只读宿主契约读取账本与当前目录快照。
- WinUI 代码中日期/时间模板不要带 XAML 的 `{}` 转义前缀；C# 设置 `DateTimeFormatter` 时使用 `"{year.full}"` 等原始模板。修改 XAML、PRI、图标、主题或 Symbol 时使用有效枚举与真实资源。
- 外置侧栏浏览器仅在首次进入浏览器标签后创建 WebView2，共用独立的 sidebar-browser 用户数据目录；每个 UI 标签有独立 WebView 实例，最多 8 个。网页只能在页内导航 HTTP(S)，禁用 Web 消息与宿主对象，拦截外部 URI scheme，并拒绝非 HTTP(S) 子帧导航。用户可用浏览器默认页、项目主页、最多 50 条的访问历史和全局/项目收藏；不把 Cookie 等站点隐私数据写入 Gateway 配置。
- 外置侧栏进入终端页时按项目延迟启动 ConPTY + 本地 WebView2（xterm.js）交互终端，默认支持多行命令粘贴执行、ANSI 彩色、Tab 补全、`Ctrl+C` 中断及 OSC 9;9/7/133 目录与命令状态跟踪；终端程序偏好以本机 `app_settings` 键 `Sidebar.TerminalProfile` 保存（不参与 WebDAV 同步），支持自动（优先 PowerShell 7）、PowerShell 7、Windows PowerShell、CMD、Git Bash（`CHERE_INVOKING=1`）、WSL 与自定义可执行文件，子进程环境剔除 `LLMGATEWAY_*` 内部变量。各项目隔离进程、未读状态及有界内存历史；终端菜单切项目不会停止后台命令，其他页切项目只带走尚无内容的默认会话。当交互组件不可用且目标为 PowerShell 时，回退到支持 Base64 多行分帧执行的兼容文本模式（`SidebarPowerShellSession`），`Get-Content` 默认按 UTF-8 读取无 BOM 文本。终端不通过网关 API，`Ctrl+Shift+Z` 留给元素标记；Windows 终端菜单入口独立保留。
- 侧栏浏览器工具栏通过与侧栏等宽的独立 WinUI Popup 覆盖网页，浮层接收鼠标输入，WebView2 视口维持原有尺寸。原「更多」操作直接展示在浮层内的可滚动区域。
- 分支与测试宿主不得覆盖正在运行实例的默认输出、`gateway.db`、Codex 配置或用户数据。需要真实配置时先停服务并复制数据库到隔离目录，使用独立监听端口和显式测试凭据。

## Codex 集成与 OAuth

- Codex 集成的目录同步、连接/恢复、上下文窗口、模型顺序、子代理和 hot reload 是同一配置面。修改共享 `CodexConnectionPanel` 时必须保留既有保存路径、无障碍回退、还原锚点和重启提示；拖拽/卡片操作不能替代键盘可用路径。
- Codex 子代理模型必须解析到已同步目录中的实际 slug。网关管理配置与离线原生配置的读取/写入保持解耦；`FollowMain`、原生锚点和用户手改状态不得互相覆盖。缺失、只存在于旧目录或歧义 slug 时拒绝保存，不猜一个近似模型。
- 连接态模型选择使用网关目录的稳定 slug；应用配置前检查网关集成有效且模型仍在本地 catalog。刷新目录可迁移本网关管理的旧公开名，但不能接管用户未授权或手工编辑的 `[agents]` 设置。
- Codex OAuth 浏览器 PKCE 的 canonical 回调必须为 `http://localhost:1455/auth/callback` 或官方允许的 `http://localhost:1457/auth/callback` 回退；授权和 token exchange 使用同一 redirect URI。监听只绑定回环地址，不能改随机端口、`127.0.0.1` 主机或旧路径来“绕开”注册错误。
- OAuth 回调先验 `state`，token 响应校验错误和账号主体；刷新令牌使用现有 DPAPI protector。高级自定义 OAuth/Responses 参数默认使用内置配置，只有用户显式关闭内置默认并保存后才启用覆盖，旧遗留手填值不能劫持正常登录。
- ChatGPT/Codex 模型目录的 SIWC 授权与 Responses 推理凭据保持分离。目录 token 只发往目录端点，推理 token 只发往登记推理端点；账号目录的模型发现成功不证明该模型真实推理、额度或工具能力已验收。
- Codex 额度保护是请求前拦截：默认开启智能模式（`Codex.QuotaProtection.SmartEnabled`），须在主开关 `Codex.QuotaProtectionEnabled` 开启时生效；当任一未过期的 5 小时或周周期剩余重置时间小于 10 分钟时同时临时关闭两个周期的额度保护，其余时间按阈值拦截。主开关关闭时整体停用并禁用「智能额度保护」子开关（保留原偏好），侧边栏快捷开关直接控制主开关并在智能模式生效时展示实时提示。启用时先按 `(providerId, accountScopeKey)` 查询实时 usage；内存快照采用有界缓存，通常 20 秒有效，接近阈值或已触发时缩短到 5 秒，并合并同凭据的并发查询。收到 401 刷新 token 后跳过缓存重查；回放账号绑定或带 turn-state 的路由身份变化继续 fail closed。低于有效 5 小时/周阈值返回额度保护错误；usage 遇网络超时、429 或 5xx 时，可按同一账号最近 5 分钟内、窗口仍有效的快照评估并记录脱敏告警。无 live 或有效近期快照时返回明确不可用错误，不将未知额度伪装为已耗尽，也不发送推理请求。不可借此改写模型 catalog 或绕过账号权限。
- OAuth 目录和推理的客户端版本、`Version`、`User-Agent` 必须与官方兼容要求一致并同步验证。模型列表来自账号实际目录，不硬编码可见模型或绕过账号权限；更新客户端门槛后，用户通常需要重新获取/导入模型并同步 Codex 目录。

## 架构变更要求

- 不在无证据时用模型名称、供应商显示名或某个一次现场 trace 做全局规则。优先抽象稳定的协议项、结构化形状、路由身份和认证分区，并给未知结构明确错误或 safe fallback。
- 不把“允许未知能力”改成“默认拒绝未知能力”；不能因缺少目录元数据就拒绝合法上游推理，也不能因可回放就忽略显式能力 Unsupported。
- 不引入共享可变全局状态绕过 DI/运行时配置；缓存和暂存必须按认证/路由/供应商分区，有上限和清理。并发重载、重复保存和晚到回调需幂等。
- 不通过静默截断、占位文本、伪造 ID、伪造成本 0、伪造完成或丢弃 opaque state 换取表面成功。无法等义处理时明确报错，并给出可操作错误码。
- 不擅自重构无关模块、改数据 schema、替换协议库或改变已确认产品语义。新增抽象只在消除真实复杂/重复或匹配现有模式时使用。
- 修改共享文件前先识别栈式/并行 PR 和 worktree 的 base；不能仅因版本号更高就认为新分支包含旧修复。移植功能前确认目标基线是否已有该行为。
- 提交前排除密钥、Token、证书、数据库、用户数据、正文、日志、来源不明大文件和生成产物；不把无关格式改动、重排或本机配置混入提交。

## 相关文档

- 工作流程、工程规范与交付门禁：`AGENTS.md`
- 构建、版本、安装器与发布：`docs/build-and-release.md`
- 模型能力与内置模型卡：`docs/model-architecture.md`
- 本地数据目录与迁移：`docs/storage-layout.md`
- 诊断模式与隐私边界：`docs/diagnostics.md`
- 跨 Harness 项目上下文：`docs/project-context-spec.md`
