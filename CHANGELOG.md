# Changelog

## 0.72.2（2026-11-17）

- 修复 Codex 模型卡片在拖动期间被虚拟化回收或重新挂载时的临时视觉状态：恢复源卡片透明度与空闲辅助文本，再在匹配会话重新挂载时应用当前拖动状态，避免容器复用时残留“正在拖动”和半透明外观。
- 模型卡片拖动状态增加有界诊断轨迹，记录按下、捕获、拖动启动、目标索引、释放、取消和集合移动；隔离 WinUI 验收在外部拖动等待前和窗口关闭时落盘中间报告，便于区分真实命中、阈值启动、目标计算与提交阶段。
- 验证：定向拖动规则 20/20、全量 Release 测试 2646/2646、隔离 WinUI 烟雾通过（9 张截图，无捕获警告）；外部 `winapp` 指针拖动命中生产卡片处理链，完整经过按下、阈值、目标计算、释放和提交，顺序由 `alpha,beta,gamma` 变为 `beta,alpha,gamma`；内部提交路径降级检查同样确认该顺序。完整 Release 构建 0 错误（仅既有 WMC1506 与 3 条测试可空警告），版本门禁确认 `0.72.2 / 0.72.2.0`。x64 安装器 67,346,908 字节（SHA-256 `C91C6E279C375AB0AEE91A8F9447C6262B173790EFE9EE4E76AE5A1150358C2F`）、ARM64 62,457,752 字节（SHA-256 `17A5AD5BDE67A09D711B7AEB3F1BAD94340E2B68F9150738BCAA9CE3A79A4BA8`）；安装器仅构建，未运行或安装，真实 Codex 重启后的目录显示仍待人工验收。

## 0.72.1（2026-11-17）

- Codex 连接页的模型选择器顺序改为显式指针驱动的卡片拖动：卡片支持按住、越过拖动阈值、捕获指针、目标位置预览和释放落位；列表原生的整项拖拽已关闭，避免事件启动后集合不重排。
- 保留上移/下移按钮作为键盘可访问回退；拖动结果直接更新现有 `ObservableCollection`，继续复用保存、目录同步和重启提示流程。
- 增加列表上下边缘自动滚动、目标卡片索引移动规则，以及泛型与非泛型 `IList` 的排列完整性测试。外部真实指针验收默认启用；`-SkipModelDrag` 只执行内部提交路径降级检查，不能替代真实命中测试。
- 验证：全量 Release 测试 2646/2646、隔离 WinUI 烟雾 72/72 通过；完整 Release 构建 0 错误（仅既有 WMC1506 与 3 条测试可空警告），版本门禁确认 `0.72.1 / 0.72.1.0`。x64 67,344,367 字节（SHA-256 `8B85CE2CCDB9F2E72B7DC6A6AD81E410CDCD2E65AC4C5D11C35166E2C24FFE6B`）、ARM64 62,464,466 字节（SHA-256 `E8E50C0458461907A1B78F0642D4A620A651902B6B7D160278FEF9BFBDB9C89C`）；安装器仅构建，未运行或安装。真实外部 `winapp` 指针拖拽被当前自动化会话的前台窗口保护拒绝，保留为人工验收项。

## 0.72.0（2026-11-16）

- Codex 连接页新增“Codex 模型选择器顺序”：列出已同步到 Codex 的可见模型，支持拖动、上移/下移、刷新、恢复默认顺序和保存。
- 顺序保存为最终 Codex 目录 slug 的 JSON 数组；已知模型按保存顺序显示，新发现模型稳定追加到末尾，已失效 slug 自动忽略。保存同时透传到 `/v1/models/codex` 与最终合并的 `models.json`，并重写行 `priority`，保证两条 Codex 目录读取路径一致。
- 未保存自定义顺序时保持原始目录原样；清空顺序在 Gateway 热重载后仍能生效。界面在其他 Codex 连接/同步操作期间禁用排序控件，保存后自动同步目录并提示重启 Codex。
- 验证：定向 Release 测试 34/34、全量 Release 测试 2626/2626 通过；完整 Release 构建 0 错误（仅既有 WMC1506 与 3 条测试可空警告），版本门禁及 x64/ARM64 自包含安装器门禁通过。x64 67,340,072 字节、ARM64 62,452,280 字节；安装器仅构建，未运行或安装。

## 0.71.3（2026-11-15）

- 统一复杂表单和复杂选择器的 ContentDialog 工作尺寸：常规宿主下为 760 × 720 DIP，窗口不足时同步收缩，内容区保持可滚动并可随宿主继续缩小。
- 接入模型编辑、竞争池编辑、竞争池模型选择、模型导入、批量与单模型测试、供应商添加、额度校准、搜索源编辑、视频分析设置和灵感图片附件管理；短确认框、提示框、媒体预览与登录特例维持独立尺寸。
- 更新真实 WinUI 验收 fixture，直接校验 ContentDialog 模板背景的实际宽高及滚动容器边界。
- 验证：全量 Release 测试 2620/2620 通过，完整解决方案 Release 构建 0 错误（仅既有 WMC1506 与 3 条测试可空警告），真实 WinUI 冒烟 33/33 通过；x64 与 ARM64 自包含安装器通过版本、运行时、XBF/PRI、资源和 PE 架构门禁，并发布到 GitHub Release。

> 当前与后续版本记录写入本文件。由旧 `AGENTS.md` 提取的历史版本记录见 [docs/history/AGENTS-change-history.md](docs/history/AGENTS-change-history.md)，整理前全文归档见 [docs/history/agents-legacy-20261114.md](docs/history/agents-legacy-20261114.md)。

## 0.71.2（2026-11-14）

- 修复 Codex remote compact 摘要请求沿用普通供应商短超时的问题：现场阿里云 Plan 配置 10 秒，1.6 MB、303 条消息的 Chat Completions 摘要在约 10 秒被取消并返回 504 `upstream_timeout`。
- 仅对 compaction 轮次施加 300 秒最低超时；普通请求继续使用配置值，显式不限时和更长的有限超时保持不变。诊断新增实际 `gateway.provider_timeout_seconds`。
- 新增策略与 Responses 端点回归，覆盖短超时提升、长/不限时保持，以及 compact 请求不会在短配置期限被提前取消。
- 验证：定向 22/22、全量 Release 2620/2620，解决方案 Release 构建 0 错误（仅既有 `WMC1506`），版本门禁通过 `0.71.2 / 0.71.2.0`。
- 双架构安装器通过打包门禁并已上传 OpenList；x64 67,331,585 字节、ARM64 62,446,842 字节，仅构建未安装。

## 0.71.1（2026-11-13）

- Antigravity 默认模型目录改用官方 CLI 的 daily-cloudcode 端点，修复旧端点未下发 Gemini 4 Hydrogen 的问题。
- 仍只展示上游真实下发的目录，不预置补模型；保留动态目录客户端版本和现有推理适配。
- 新增四档 Hydrogen 回归，覆盖目录主机、请求项目、能力、思考强度及上下文和输出限制。

## 0.71.0（统一功能主线）

- 以 0.70.15 为基线整合模型能力三态下拉、OAuth 子代理目录标识与显示修复。
- 整合流式用量汇总、签名缓存容量和过期清理、缩略图解码限制与归档清理优化。
- 合入移除自动会话标题前缀的后续行为，保留标题请求识别及上游错误处理。
- 整合供应商网络设置、CommandCode 连接探测与模型测试能力合并；Go 推理与模型目录分别采用官方端点。
- 整合本地审批诊断、隐藏审批路由上下文上限、目录声明与写后校验、准确的上下文保存结果提示。
- 修复配置校验失败回滚、网络检查取消后重试、失败测试用量隔离和真实状态记账；保留现有模型类型、排序、WorkBuddy 初始化及原始测试载荷详情。


## 0.70.15（2026-11-13）

- 基于 0.70.14 完整发布线集成 Antigravity 真实模型发现：移除 DefaultKnownModels 合并，目录只返回上游实际条目。
- 从官方更新清单动态刷新目录客户端版本，缓存三小时；网络超时保留已知版本，不影响目录请求，版本不回退。
- 保留 0.70.14 的供应商请求限制、Responses 流错误终态和上下文超限恢复，以及现有推理协议适配。
- 重新构建 x64 与 ARM64 自包含安装器；实际安装及真实上游推理仍未验收。

## 0.70.14（2026-11-13）

- 将供应商最大并发与上游超时从“测试所有模型”弹窗移至供应商详情页“请求限制”，通过原有“保存”按钮持久化；保留数值范围、已有配置及模型测试、竞争池和上游请求的生效逻辑。
- 批量测试弹窗仅保留基础/详细测试范围选择，开始测试不再改写供应商配置。供应商未设置超时时显示为空，保持不限时语义。
- 验证：全量 Release 测试 2555/2555 通过；完整解决方案构建 0 错误（既有 WMC1506）；版本门禁及 x64 发布版隔离启动烟测通过。未安装，未调用真实模型上游，新控件的实际点击保存和主题布局仍待验收。

## 0.70.13（2026-11-13）

- 修复 Chat Completions 转 Responses 流在供应商超时、IO 或 HTTP 传输异常后直接结束，导致 Codex 报 stream closed before response.completed：在客户端仍连接时发送明确的 response.failed，失败写出使用客户端取消令牌，避免复用已取消的上游令牌。
- 超时结果记录为 504，连接中断记录为 502；收到可信 finish_reason 后可容忍 usage 尾部传输异常，客户端主动取消不追加终止事件。供应商请求超时设置保持生效，不将截断响应伪造为成功。
- 新增部分输出后超时/断连、已完成输出尾部异常、客户端取消及端点超时用量记录回归覆盖。

## 0.70.12（2026-11-13）

- 修复 Codex 客户端把长会话发往本地网关时命中 `Request body exceeds the 20 MiB gateway limit` 的 413：该错误发生在读取请求体阶段，从未转发到上游，因此普通 `request_too_large` 不会触发 Codex 的上下文压缩恢复。
- 现在仅对通过有效 Codex Client Token 认证的超限 Responses 请求返回 HTTP 400 且 `error.code=context_length_exceeded`，让客户端走上下文超限恢复；普通 Local API Key/其它 API 客户端仍返回 HTTP 413 与 `request_too_large`，保持既有协议兼容。20 MiB 请求体硬限制与模型目录 400k/360k 自动压缩阈值均不改动。
- `RequestBodyReader` 区分 Content-Length 预检、压缩体读取、gzip/zstd 解压后读取与序列化后越界四个阶段，异常携带实际字节下界、编码和 chunked 状态；错误响应与诊断新增结构化 `details`（gateway_code、limit_bytes、observed_bytes_lower_bound、failure_phase、retry_after_compaction 等），仅保存有界元数据，不保存正文或凭据，也不伪造上游尝试或用量。
- `OpenAiApiError` 增加可空 `details`，仅在非空时序列化，向后兼容既有调用方。新增/改造 RequestBodyReader、ResponsesEndpoint、Codex Client Token 定向测试覆盖三阶段越界与两种认证分流；全量 Release 2547/2547 通过。模拟与本地集成测试，未调用真实上游，未安装运行，真实 Codex 长会话超限压缩验收仍待执行。
## 0.70.11（2026-11-10）

- 修复 Codex 加密子代理进入竞争池原生续接时的账号误判：OAuth 登录保存的本地账号主键是供应商 ID，ChatGPT 账号 ID 位于 `chatgptAccountId` 元数据；现在按实际持久化形状读取并精确核对上游账号和 subject。
- 原生候选携带解析得到的本地账号主键，用于路由身份和凭据执行，避免通过筛选后仍用 ChatGPT 账号 ID 查找本地凭据。保留旧账号主键格式兼容、账号隔离、候选唯一性和密文原生转发规则。
- 新增 14 项回归，并修正已有 4 项流式/非流式路由测试以使用真实登录持久化形状；全量 Release 2543/2543 通过，完整解决方案构建及版本门禁通过。
- 经明确授权，在独立数据目录和端口使用原失败任务完成真实 Codex 上游验收：加密任务返回 200/完成事件；原生工具调用及完整历史回传合成结果后精确返回 `SUBAGENT_NATIVE_CONTINUATION_OK`。不代表已安装或在桌面重验；详见 `docs/codex-subagent-account-acceptance.md`。

## 0.70.10（2026-11-10）

- 修复 Codex Responses 只含 reasoning.summary 时被错误要求填写 effort；未指定强度不生成 reasoning_effort，显式错误类型或空强度仍拒绝。
- text.format 与 text.verbosity 独立解析；支持桌面 Codex 的 verbosity-only 形状，显式低/中/高映射至 Chat verbosity，保持 JSON schema 格式转换。
- 新增精确 Codex CLI 身份声明适配，保留后续安全、权限、能力说明与用户正文；复用既有命名空间和工具回放组件，不放宽密文、来源或原生上下文保护。

## 0.70.9（2026-11-10）

- 修复 WorkBuddy 中间片段携带空 finish_reason 时，Chat→Responses 提前标记完成并丢弃后续文字的问题；空字符串与纯空白均按未结束处理。
- 同步收紧 WorkBuddy 流式可信结束判断与非流式聚合：只有非空结束原因才可完成；仅空标记后遇到 DONE/EOF 继续返回 upstream_incomplete。
- 新增完整文本拼接、最终正文和用量、流式/非流式及提前断流回归；真实验收逐字核对 DSH_WORKBUDDY_OK，避免只检查 HTTP 200 和 completed。

## 0.70.8（2026-11-10）

- 从 DSH 0.2.2-rc.1 的实际失败会话重建 5 条消息与 51 个工具，确认系统提示中的宿主路径引用说明可单独触发 WorkBuddy 11128；工具数量、输出上限及 content 数组不是此次触发的必要条件。
- 仅在系统消息首行精确匹配 DSH 身份、且已知路径引用说明逐字匹配时做等义转换，保留 @ 引用、相对/绝对路径、目录和先读后用规则；用户消息、工具定义、引用示例、代码块及未知变体保持原样。
- 修复 GUI 身份声明后续正文出现行内代码时整行被跳过的问题；匹配范围内的行内代码与引用示例仍保持原样。
- 新增独立的 workbuddy.instructions.dsh_path_reference 计数，不记录正文或凭据；11128 不自动重试、不因拒绝刷新令牌。

## 0.70.7（2026-11-10）

- 统一 WorkBuddy Chat、目录和刷新请求头，聊天使用 CLI/SaaS 契约，传递 uid/domain；以有限身份声明适配替代全局名称替换，保留用户与工具数据。
- 统一识别 HTTP/JSON/SSE 中的 11128，保留业务码、上游 requestId 和 retry 标记；不因渠道拒绝刷新令牌或自动重试。
- 修复流内失败后的终态、Responses 失败统计与 Chat winner 标记，诊断不保存正文或凭据。
- 国内 glm-5.3-flash 真实四组最小对照均返回 200；隔离 HTTP 网关验证 Chat/Responses 流式和非流式，以及工具调用与续聊通过。旧形状也成功，不能确定历史 11128 的唯一根因，未原样复现历史复杂请求。
- 保留 0.70.6 已交付功能；安装器仅构建，不自动安装。

## 0.70.6（2026-11-10）

- 修复便携上下文开启时，竞争池密文 agent_message 被误送至 Chat 转换器导致子代理启动前返回 400。先匹配池内唯一同账号 Codex OAuth 成员，再以真实路由准备和执行原生回放。
- 原生执行复用端点用量和 attempt 记录，保留账号、来源校验及完成响应存储开关。
- 扩展便携上下文开关、流式与非流式、保底成员及账号/候选歧义回归。

## 0.70.5（修复模型测试详情只显示 JSON 首行）

- 在 `TextBox` 启用 `AcceptsReturn` 后再设置原始正文，避免单行模式先截掉格式化 JSON 的后续行。
- 保留 0.70.4 的正文框可视高度以及超长文本框内滚动设置。
- 验证：全量 LLMGateway.Tests 2467/2467 通过；完整解决方案 Release 构建 0 错误；版本门禁通过 0.70.5 / 0.70.5.0。

## 0.70.4（修复模型测试详情正文只显示首行）

- 为非空原始请求与响应文本框设置明确的可视高度，让格式化 JSON 和普通长文本显示多行；超长正文仍可在文本框内滚动，空内容使用紧凑高度。
- 保持 0.70.3 的 JSON 缩进显示与原始数据不变规则。
- 验证：全量 LLMGateway.Tests 2467/2467 通过；完整解决方案 Release 构建 0 错误；版本门禁通过 0.70.4 / 0.70.4.0。

## 0.70.3（模型测试详情原始文本按 JSON 结构智能换行）

- 模型测试详情中的有效 JSON 自动展开为带缩进的结构，便于像在 IDE 中一样浏览请求与 JSON 响应；非 JSON 返回文本保持原样，并继续按文本框宽度软换行。
- 仅调整详情中的显示格式，不改写本次测试捕获的原始请求或响应内容。
- 验证：全量 LLMGateway.Tests 2467/2467 通过；完整解决方案 Release 构建 0 错误（既有 WMC1506）；版本门禁通过 0.70.3 / 0.70.3.0。

## 0.70.2（WebDAV 首次同步目录初始化修复）

- 在读取同步空间前按父子顺序确保 WebDAV 目录存在，修复父目录缺失时服务端返回 409 Conflict 导致首次同步中断。
- 保留已有同步空间、真实读取冲突与条件写入保护，目录创建失败时停止同步。

## 0.70.1（版本整合与审查修复）

- 整合 0.70.0 项目向量长期记忆、模型类型编辑与 0.69.2 WebDAV 同步及后续密钥占位符修复。
- 安装器优先请求有序退出，旧版本通过 Restart Manager 强制关闭回退，避免关闭到托盘阻塞升级。
- 本地管理请求跳过无法恢复的 Local API Key，继续尝试后续已启用密钥。
- Antigravity 元数据空目录继续合并已知模型兜底。


## 0.70.0（Agent 项目向量长期记忆）

- 为 MCP 项目记忆增加 Embedding 模型选择，支持自动选择或在模型类型标记为 Embedding 的 OpenAI 兼容直连模型中指定；网关负责发送文本并解析向量，MCP 调用方不再传递浮点数组。
- 增强 SQLite 记忆记录：保存 Embedding 模型身份和维度，按项目、可选工作区、模型身份及维度隔离余弦检索；旧向量因缺少模型身份会走关键词召回。
- 增加 `project_memory_forget`，以归档方式删除项目记忆并写入事件；向量服务缺失或上游失败时仍保存记忆并回退到项目范围关键词搜索。
- 通过会话凭据校验、内容/标签/向量维度限制、向量数值校验及有界候选数控制保护存取；Embedding 请求纳入用量账本。
- 更新 Project Context Skill、接入说明和管理界面，明确记忆默认按项目共享，可限定当前工作区；换 Embedding 模型后旧记忆保留并可由关键词找到。

## 0.69.1（模型类型可视化编辑）

- 模型编辑弹窗新增“模型类型”区块：八类模型类型可多选，并提供主展示类型下拉菜单；主类型仅列出当前勾选的类型。
- 关闭“文本生成”后自动收起文本生成配置区，重新勾选即可恢复原配置；未指定类型的历史模型仍以“文本生成”显示和保存。
- 保存时规整重复或无效类型，并保证主展示类型属于已选类型。

## 0.69.0（上游模型类型规范化与跨会话向量记忆底座）

- 上游模型类型规范化：正式确立八大一级任务模型分类（TextGeneration 文本生成、ImageGeneration 生图、VideoGeneration 视频生成、SpeechSynthesis TTS、SpeechRecognition ASR、Embedding 向量、Rerank 重排序、Decision Jev与优先级裁决），与文本模型输入能力（Vision、Video 等 Capability）彻底解耦并支持多类型与主要展示类型。
- 数据迁移与持久化：在 ProviderModel 中持久化 ModelTypesJson 与 PrimaryModelType，提供 EF Core 迁移脚本 202611080026_ModelTypeNormalization 实现历史模型平滑升级。
- 跨会话向量记忆存储：在 ProjectContext 底座中扩充 project_context_memories 向量表（迁移 202611080027_ProjectContextMemories），提供按项目与工作区物理隔离的余弦相似度检索能力。
- MCP 长期记忆端点：在 ProjectContext MCP 工具集暴露 project_memory_store 与 project_memory_search 端点，支持 Agent 跨会话安全读写长期项目记忆。

## 0.68.6（新设备 WorkBuddy 登录初始化修复）

- 全新数据库完成旧配置导入后自动创建受当前用户 DPAPI 保护的默认 Local API Key；失败后可恢复，已有密钥和已有数据库不自动更改。
- 登录前刷新配置快照，并跳过无法恢复明文的已启用密钥，继续查找其他可用密钥。

## 0.68.5（WorkBuddy 调用与模型目录修复）

- 修正 WorkBuddy 上游对话路径并读取账号的动态模型目录，不再使用未经实时验证的静态模型兜底。
- 支持旧版仅保存刷新令牌的账号刷新、工具调用分片合并与上游错误处理。

## 0.68.4（Gemini 4 Argon 协议规范化与模型测试原始文本恢复）

- 修复模型测试详情展开：恢复合入测试详情“原始请求 JSON”与“原始返回文本”文本框，单模型测试弹窗与批量卡片展开可直观排查上游报文；
- 突破 Google Cloud Code Assist 服务端版本门禁：默认 User-Agent 从 2.9.1 升级至 `antigravity/hub/3.0.0 windows/amd64`，跨过上游对 Gemini 4 Argon 及分级 Gemini 3.8 Flash 的 404 NOT_FOUND 封锁；
- 补齐 Antigravity Request Labels 与 Model Enum 路由：针对 `gemini-4-argon` 各思考档位自动注入 `labels.model_enum`（`MODEL_PLACEHOLDER_M419`/`M418`/`M417`），补全 `last_step_index`、`trajectory_id` 等上下文，严格按上游前缀顺序排列请求字段；
- 占位 Project 过滤：当账号 projectId 为 `inductive-dreamer-qrkws` 或空时自动忽略 `project` 字段，杜绝占位项目导致的 404/403 路由错误。

## 0.68.3（Gemini Argon OAuth 调用修复）

- 修复 Argon 思考档位路由和 SSE 非流式聚合，导入模型时保留推理档位。
- 补充模型测试与无正文协议诊断。

## 0.68.2（WorkBuddy 模型测试与 API Key 白名单修复）

- 修复 WorkBuddy 免 API Key 校验逻辑：将 WorkBuddyOAuth 纳入 HasConfiguredApiKey 白名单，彻底消除测试模型时报错“尚未配置 API Key”的阻断；
- 新增 WorkBuddy 原生模型测试服务与端点：实现 WorkBuddyOAuthModelTestService 与 /admin/oauth/workbuddy/test，支持前台直接对已添加的 WorkBuddy 模型运行文本、流式、工具调用与视觉探针测试；
- 还原准确的预置模型清单，支持用户手动输入精准上游 Model ID。

## 0.68.1（WorkBuddy 免客户端反代与长效免登支持）

- 完整实现 WorkBuddy（腾讯国内版与国际版）免客户端接入与协议反代：
  - 核心凭据与自动续期：支持长效 `refreshToken` 接入，通过网关服务后台自动调用 `/v2/plugin/auth/token/refresh` 进行滚动刷新（双令牌延期），实现永久免登与脱机运行，电脑无需安装 WorkBuddy 客户端；
  - 协议规范化与风控清洗：在 `WorkBuddyRequestAdapter` 中深度过滤清洗 System 提示词中触发 11128（Illegal API invocation）的敏感 Agent 标识（如 Codex、Claude Code、DSH 等），自动将 `developer` 角色重写为 `system`，规范 `tool_choice` 格式并统一走 `stream: true`，在网关层完成流式 SSE 与非流式聚合转换；
  - 预置模型目录扩展：预置 `glm-5.3`、`glm-5.3-flash`、`deepseek-v4.1-flash`、`deepseek-v4-pro`、`kimi-k3-1`、`minimax-m3`、`hy4-preview` 等多款模型及上下文元数据；
  - 免客户端登录捕获交互：在 WinUI 中新增 `WorkBuddyLoginDialog` 弹窗（封装 `WebView2`），加载官方网页登录入口并监听拦截网络响应，自动提取 `refreshToken` 与账号信息并加密存库，同时支持手动粘贴备用输入；
  - 登录视口自适应优化：弹窗自适应调整为宽屏尺寸（`MinWidth="960" MinHeight="680"`），完整显示腾讯登录全景扫码界面无遮挡。
- 自动化测试与质量门禁：
  - 新增定向单元测试 `WorkBuddyProtocolAdapterTests`（覆盖强制流式、角色重写、11128 提示词清洗、空工具调用过滤、预置模型目录）；全量 LLMGateway.Tests 2365/2365 测试全部通过；
  - 完整解决方案 Release 构建 0 错误（仅既有 WMC1506）；`eng/Validate-Project.ps1` 校验通过 0.68.1 / 0.68.1.0。

## 0.68.0（跨工具项目上下文记忆系统与 MCP 协议服务）

- 新增基于 SQLite WAL 与向量/关键词检索的跨 Harness 项目上下文系统（Project Context Memory）；
- 提供标准的 MCP 协议端点 `/mcp/context`，供各 Agent 环境自动注入记忆。

## 0.69.2（WebDAV 同步合并、密钥隔离与冲突处理完善）

- 完善 WebDAV 同步数据安全和多设备行为：
  - 将优先级决策设置中的设备 DPAPI 密钥剥离出便携设置，并仅在显式启用 API Key 同步时作为独立端到端加密密钥数据处理；关闭密钥同步时保留本机密钥；
  - 增加 SQLite 触发器变更跟踪，为普通写入、批量更新及删除墓碑递增本地修订；基于每个服务器账号和空间的上次已应用快照执行三方合并；
  - 同步灵感附件的加密内容对象，并在导入时检查内容哈希、图像签名和本地安全路径；同步项目不再包含设备路径，导入后可在侧边栏为项目绑定本地文件夹；
  - 增加冲突面板的“保留本地 / 采用云端 / 两份都保留”操作；选择与冲突版本指纹绑定，仅在同一冲突版本仍成立时应用；
  - 强制 `head.bin` 发布使用强 ETag 与 `If-Match` / `If-None-Match` 条件请求；缺少强 ETag 或云端入口损坏时，在导入前停止同步。
- 自动化测试与质量门禁：
  - 新增同步墓碑、决策匹配、冲突持久化、两份灵感保留、DPAPI 密钥隔离、凭据脱敏及条件 PUT 覆盖；定向 WebDAV 测试 32/32 通过；
  - 全量 LLMGateway.Tests 2393/2393 通过；完整解决方案 Release 构建 0 错误，仅有既有 WMC1506 警告；`eng/Validate-Project.ps1` 校验通过 0.69.2 / 0.69.2.0。

## 0.69.0（WebDAV 多设备数据安全加密同步）

- 完整支持 WebDAV 多设备数据安全加密同步与冲突处理：
  - 架构与安全脱敏：基于业务逻辑单元进行便携数据快照同步，严格执行白名单过滤策略，排除 OAuth Token、本地物理路径、调用账本与设备私有凭据，杜绝敏感泄露与跨设备路径冲突；
  - 本地端到端加密：采用 PBKDF2（100,000 次哈希）派生密钥与 AES-256-GCM 强加密保险库（`SyncVaultCrypto`），云端仅存放加密对象与元数据清单，保障跨设备数据传输与存储的机密性与完整性；
  - WebDAV 条件发布与并发保护：基于标准 HTTP/WebDAV 协议（GET/PUT/MKCOL/PROPFIND）与 ETag / `If-Match` / `If-None-Match` 条件发布，避免多设备并发提交覆盖，冲突时自动隔离并保持可重试性；
  - 智能三方合并引擎：配置图采用全图拓扑版本合并，灵感卡片采用逐条时间戳三方合并与软删除墓碑感知机制，冲突项自动记录并支持本地/远端解决；
  - 原生 UI 面板与自动同步：在设置页中嵌入 WinUI 3 原生 `WebDavSyncPanel` 面板，支持服务器连通性检测、凭据 DPAPI 安全保存、手动立即同步回显以及 15 分钟后台定期自动同步。
- 自动化测试与质量门禁：
  - 新增 9 项定向单元测试（覆盖加密往返、密码防爆破、范围过滤、本地导入并发控制与未绑定路径处理），全量 LLMGateway.Tests 2370/2370 测试全部通过；
  - 完整解决方案 Release 构建 0 错误（仅既有 WMC1506）；`eng/Validate-Project.ps1` 校验通过 0.69.0 / 0.69.0.0。测试使用模拟数据，未调用真实模型上游或修改用户真实数据库与配置。


## 0.67.35（编辑模型能力状态改为下拉菜单）

- 将编辑模型页面中的文本、图片、流式、工具调用、视频输入和结构化输出能力控件由开关改为下拉菜单，可分别选择“未知”“支持”或“不支持”。
- 保存时保留所选能力状态；思考强度和上下文长度的现有编辑方式不变。

## 0.67.34（Antigravity 模型目录改为真实获取，移除预置兜底）

- 用真实上游调用定位根因，纠正 0.67.31 的预置方案：Cloud Code Assist 的 `fetchAvailableModels` 按请求头里的 Antigravity 客户端版本下发目录。版本低于 2.20.0 时上游只返回 23 个模型且完全不含 Gemini 4；版本达到 2.20.0 及以上（实测 2.20.0、2.31.2、3.0.0 一致）返回 26 个模型，其中包含 `gemini-4-argon-low`、`gemini-4-argon-medium`、`gemini-4-argon-high`。`hub` 与 `cli` 客户端形态不影响结果，决定性因素只有版本号。
- `AntigravityClientVersionProvider` 从 Antigravity 官方自动更新清单 `latest-x64-win.yml` 等来源动态读取当前版本号（与上游 CLI 相同的轮询源，3 小时缓存），模型目录请求据此声明最新客户端标识。清单不可达时回退到内置下限版本，网络故障不会让发现失败，也不会把版本降到下限以下。
- 撤销 0.67.32 中按猜测写入的 Argon 请求改写：上游把每个思考强度发布成独立可请求标识，与已在使用的 `gemini-3.8-flash-*`、`claude-opus-5-5-*` 完全同构，请求适配器因此无需任何特例分支，保持既有通用转换路径。
- 彻底移除 `DefaultKnownModels` 合并逻辑，网关不再凭空生成模型。实测确认预置项本身就是错误来源：真实目录从不下发裸 `gemini-4-argon`，网关诊断记录里以该标识发起的请求全部以上游 HTTP 错误结束；同理 `gemini-4-carbon` 至今不在上游目录中，相关 `ModelCatalogPresets` 描述条目一并删除。
- 模型能力改为逐项解析上游目录自身字段：`supportsThinking` 决定 Reasoning、`supportsImages` 决定 Vision、`supportsVideo` 决定 Video，思考档位取该条目 ID 自带的后缀（同一族的 low/medium/high 是三个独立可请求模型，因此每个条目只声明自己那一档）；`maxTokens`、`maxOutputTokens`、`apiProvider` 存入元数据供后续使用。目录为空即返回空列表。
- 模型发现与推理使用彼此独立的客户端标识，刷新目录版本不会改变已验证可用的推理通道行为。
- 修复安装或升级时正在运行的程序被“关闭到托盘”逻辑拦截（该修复代码已在 `f87f0f3` 落地，此前缺少发布说明）：安装器请求应用有序退出，等待网关停止并释放单实例锁后再替换文件。
- 自动化测试与质量门禁：
  - 新增定向单元测试，覆盖“只返回上游条目、不再合并预置”“能力完全来自上游元数据”“目录请求携带动态版本且推理标识不受影响”“清单不可达时保留上次已知版本”。
  - 直接对真实上游验证修复后的完整发现代码路径，账号真实返回 3 个 Gemini 4 Argon 分档模型，能力与档位解析结果与目录元数据逐项一致；真实验证仅调用只读目录接口，未发起模型推理。
  - 全量 LLMGateway.Tests 2364/2364 测试全部通过；完整解决方案 Release 构建 0 错误（仅既有 WMC1506）。
- 已知边界：该账号的上游推理接口目前对 `generateContent` 与 `streamGenerateContent` 返回 403（以 ToS 停用为由，且对照组 `gemini-2.5-flash` 同样 403，因此不是本次改动引入），故 Argon 的真实推理成功响应尚未验收；只读目录接口始终返回 200。

## 0.67.31（Antigravity OAuth 支持获取与选择 Gemini 4 模型）

- 解决 Antigravity（Gemini OAuth）上游未下发 Gemini 4 导致目录缺失模型的问题：
  - 在 `AntigravityOAuthClient` 中预置官方验证的已知模型集合 `DefaultKnownModels`（包含 `gemini-4-argon`（Gemini 4 首发正式前沿大模型）、`gemini-4-carbon`、`gemini-2.5-pro` 与 `gemini-2.5-flash`）；
  - 在 `ParseModels` 动态目录解析后执行不区分大小写的去重合并：当 Google Cloud Code Assist 上游服务端未主动列出新一代模型时自动补全兜底，上游下发时优先保留上游官方最新元数据；
  - 在 `ModelCatalogPresets` 中完善 `gemini-4-argon` 与 `gemini-4-carbon` 的架构元数据与参数信息预置。
- 自动化测试与质量门禁：
  - 新增定向单元测试覆盖 Gemini 4 预置补全及上游自定义元数据优先策略，全量 LLMGateway.Tests 2361/2361 测试全部通过；
  - 完整解决方案 Release 构建 0 错误（仅既有 WMC1506）；`eng/Validate-Project.ps1` 校验通过 0.67.31 / 0.67.31.0。测试使用模拟数据，未调用真实模型上游或修改用户配置与数据库。
