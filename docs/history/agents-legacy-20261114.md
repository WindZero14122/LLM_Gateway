# AGENTS.md 历史归档（截至 2026-11-14）

> 本文件保存整理前的原 AGENTS.md 全文，用于追溯历史版本记录、旧交接说明和重复内容。长期开发规范已迁移至仓库根目录 AGENTS.md；结构化更新记录见 [AGENTS-change-history.md](AGENTS-change-history.md)。

---

## 0.71.2 Codex remote compact 短超时 504 修复

- 现场追溯码 `GW-d910e838951c4b2694332b64895dcd05` 确认：阿里云 Plan 的 `10s` 供应商超时在 portable remote compact 的约 9,993 ms 取消 1.6 MB、303 条消息 Chat Completions 摘要，最终返回 504 `upstream_timeout`。
- compact 轮次现在对有限超时使用 300 秒最低值；普通请求继续使用原配置，显式不限时与更长的有限超时保持不变。诊断新增实际 `gateway.provider_timeout_seconds`。
- 定向 22/22、全量 Release 2620/2620；完整解决方案 Release 构建 0 错误，仅既有 `WMC1506`；版本门禁通过 0.71.2 / 0.71.2.0。
- x64 安装器 67,331,585 字节、ARM64 62,446,842 字节，FileVersion 均为 0.71.2.0；仅构建未安装，已上传 OpenList 既定目录并复核文件名与大小。真实 compact 上游复测未执行。
- 独立 `codex/acp-api-0720` / 0.72.0 分支不包含本修复，不能仅凭更高版本号认定已修复。详情见 `docs/codex-remote-compact-timeout-0712.md`。

## 0.71.1 Antigravity Hydrogen 目录端点修复

- 默认 ModelCatalogEndpoint 使用官方 CLI 1.5.4 实际请求的 daily-cloudcode-pa 主机；旧 cloudcode-pa 目录对同一账号返回 26 项且没有 Hydrogen，daily 主机返回 31 项并包含四档 Hydrogen。
- 保留动态 CatalogUserAgent、推理协议、显式配置端点及真实目录解析；不增加预置模型或自动跨主机重试。
- 定向测试 189/189、全量 Release 2614/2614；新构建的真实 DiscoverModelsAsync 在动态版本启用/关闭两种路径均成功解析 Hydrogen 四档。真实推理和安装后桌面验收尚未执行；详情见 docs/antigravity-hydrogen-0711.md。
- 完整解决方案 Release 构建及 0.71.1 / 0.71.1.0 门禁通过；双架构安装器通过自包含运行时、资源与架构验证，仅构建未安装。x64 67,328,111 字节、ARM64 62,451,647 字节，已上传 OpenList 既定目录并复核文件名与大小。

## 0.71.0 统一主线

- 基线为 e6b362c / 0.70.15，整合来源与兼容边界见 docs/unified-mainline-0710.md。
- 统一保留模型能力三态编辑、OAuth 子代理 slug、项目上下文/向量记忆、WebDAV、WorkBuddy、用量流式汇总、受限签名缓存、请求限制及 Responses 故障终态。
- 移除自动标题前缀及其设置，保留标题请求识别与独立内部 OAuth 账号校验；自动审批模型保持隐藏和账号隔离。
- Antigravity 发现和安装退出使用 0.70.15 后续修复；不得恢复旧预置目录或通过运行旧 EXE 退出安装进程。
- 源工作区未提交修改保留原位，不自动删除历史分支或用户文件。

## 0.70.15 Antigravity 真实发现集成（2026-11-13）

- 基于 6454a4a / 0.70.14，保留新版全部功能与推理适配，只移植真实目录发现。禁止通过 DefaultKnownModels 等预置集合补模型。
- 目录使用官方更新清单动态版本及独立 CatalogUserAgent；推理继续保留 0.70.14 的 UserAgent 和协议适配。更新清单超时回退至已知版本。
- x64/ARM64 安装包构建后归档至既定 OpenList 目录，仅上传安装器并核对名称、大小。
- 验证：全量 2558/2558 通过；首次全量曾有一项无关 SQLite 初始化 ObjectDisposedException，复跑未复现。最终缓存调整后 Antigravity 185/185 通过。完整解决方案 Release 构建及 0.70.15 版本门禁通过。
- 最终安装器（含刷新超时审查修正）：x64 `LLMGateway-Setup-0.70.15-x64.exe` 67,262,200 字节；ARM64 `LLMGateway-Setup-0.70.15-arm64.exe` 62,395,678 字节。均由基于 0.70.14 的代码构建，版本 0.70.15.0，通过打包脚本门禁，仅构建未安装。

## 0.70.12 Codex 请求体超限可恢复分流（2026-11-13）

- 基于 5318709 / 0.70.11 的隔离分支 codex/request-too-large-recovery-07011，保留主工作树既有修改；不改动 20 MiB 请求体硬限制、400k 目录上下文与 360k auto_compact_token_limit，不通过缩小 token 阈值规避。
- `ResponsesEndpoint` 读取请求体阶段：有效 Codex Client Token 的超限请求改返回 HTTP 400 且 `error.code=context_length_exceeded`（官方 Codex 仅此码 + 400/未提供映射 ContextWindowExceeded 并触发压缩重试）；普通 Local API Key/其它客户端仍 HTTP 413 与 `request_too_large`，保持协议兼容。
- `RequestBodyReader`/`RequestBodyTooLargeException` 区分 content_length、request_body、decompressed_body、serialized_body 四个越界阶段，携带 limit_bytes、observed_bytes_lower_bound、content_encoding、chunked；`OpenAiApiError` 增加可空 details（仅非空序列化，向后兼容）。诊断写 request_body.* 有界元数据，不保存正文/凭据，不伪造上游 attempt 或 usage。
- 全量 Release 2547/2547 通过，测试编译存在既有 CS8602；沙箱内 restore/build 需 `-nodeReuse:false -maxcpucount:1`（并行 MSBuild 节点在受限 profile 下静默失败），dotnet test 需在沙箱外运行（vstest 回环连接）。模拟/本地集成测试，未调用真实上游、未安装、真实 Codex 长会话超限压缩验收待执行。
## 0.70.11 Codex 加密子代理账号来源匹配（2026-11-10）

- 基于 4df6eb3 / 0.70.10，修复 `CodexAccountResolver.ResolveExactAsync` 混淆 ChatGPT 账号 ID 与 provider-keyed 本地 OAuth 主键导致的本地 409；核对 `MetadataJson.chatgptAccountId` 和 subject，保留旧主键兼容及失败关闭。
- `RaceResponsesRelay` 将解析得到的本地账号主键用于路由身份和执行器；不改密文、不转第三方、不绕过成员和来源校验。
- 新增 14 项回归，已有 4 项路由测试改用真实账号持久化形状；全量 Release 2543/2543，解决方案构建和 0.70.11 版本门禁通过，只有既有 WMC1506 和测试编译 CS8602 警告。
- 独立数据/端口完成授权的真实原任务密文调用、原生工具调用和完整历史工具结果续答（固定合成结果），精确返回 `SUBAGENT_NATIVE_CONTINUATION_OK`。未安装、未替换运行中网关或修改原有配置。原生上游要求 stream=true，并拒绝 previous_response_id；这两项服务契约没有在本次修改中扩展。
- x64/ARM64 安装器均为 0.70.11.0，通过自包含运行时、XBF/PRI、资源和 PE 架构门禁；大小分别为 67,304,513 / 62,409,506 字节。OpenList 查询与两份安装器上传返回工具错误，远端归档未确认，保留本工作树 artifacts 内产物。验收详情见 `docs/codex-subagent-account-acceptance.md`。

## 0.70.10 Codex 下游使用 WorkBuddy（2026-11-10）

- 实际 CLI 0.157.1 请求复现 summary-only reasoning 的本地 422，修复 effort 可选；text.format 与 verbosity 分开处理，补齐桌面 verbosity-only 参数。
- 精确适配 CLI 完整身份声明前缀，保留其余安全规则和用户/工具数据；来源、密文和原生 blocker 不变。
- 新增 16 项回归，全量 Release 2529/2529 通过；独立 home/目录/HTTP 网关的真实 CLI 精确正文、原生 get_goal 和回传续答成功；桌面形状的流式/非流式正文对照成功。
- 未修改现有 Codex 配置或切换主会话。桌面真实会话、长上下文压缩和子代理真实上游验收待执行；详情见 docs/codex-workbuddy-acceptance.md。
## 0.70.9 WorkBuddy 空结束原因导致 Responses 丢文本（2026-11-10）

- 真实 SSE 证实 WorkBuddy 中间片段 finish_reason=""；公共转换器误判结束丢弃后续文本。收紧公共转换器和 WorkBuddy 流式/非流式共三处判断，仅非空白结束原因可完成。
- 新增 10 项回归，全量 Release 2513/2513 通过；空结束原因后 DONE/EOF 按不完整失败，正常终态和尾部用量保持。
- 独立 HTTP 网关保留完整 DSH 消息和 51 工具，实际模型 Chat/Responses 四组流式/非流式逐字返回 DSH_WORKBUDDY_OK；工具调用与结果续聊通过。旧的只看 HTTP/完成标记验收已被正文断言替代。
- 本机安装与 DSH 桌面复验待执行；不把隔离验证当作安装恢复。详情见 docs/workbuddy-channel-fix-status.md。
## 0.70.8 DSH 完整系统提示与 WorkBuddy 11128（2026-11-10）

- 现场 0.70.7 GW-2d38decd2afc40c597bac97face62365 为上游 400/11128。由 DSH 0.2.2-rc.1 只读会话重建 5 消息、51 工具，定位到系统提示中宿主路径引用说明单独可触发拒绝；51 工具配简短消息可成功。
- 用户确认扩大方案后，仅对带原始 DSH 身份首行、且路径说明整行精确匹配的系统文本做等义转换，保留 @ 路径、先读后用及权限语义。用户/工具内容、代码围栏、引用和未知变体不处理。新增 workbuddy.instructions.dsh_path_reference 诊断计数，无正文。
- 修正 GUI 身份声明后含行内代码时的漏匹配；不会重写匹配范围内的代码或引用示例。
- 新增 12 项边界回归；WorkBuddy 定向 47/47、全量 Release 2503/2503 通过，0 跳过。解决方案 Release 构建 0 错误、仅既有 WMC1506；测试编译有既有三条 CS8602。版本门禁通过 0.70.8 / 0.70.8.0。
- 独立数据/端口 HTTP 网关完成实际模型验收：完整消息与 51 工具的 Chat/Responses 流式、非流式，working_directory 强制工具调用及结果续聊均成功。验收程序提供工具结果，该项不等于 DSH 桌面执行工具。
- 对照与范围见 docs/workbuddy-channel-fix-status.md；账号副本、原始会话和重建完整请求仅存忽略的 artifacts，不提交、不归档。

## 0.70.7 WorkBuddy 请求契约与渠道拒绝处理（2026-11-10）

- 在 5b6f7c0 / 0.70.6 上保留密文竞争池原生路由修复，实施 WorkBuddy 请求头集中构造、有限身份声明适配、11128 错误分类、流终态与用量修复。
- 全量 Release 测试 2491/2491 通过，0 跳过；完整解决方案 Release 构建 0 错误，仅既有 WMC1506；版本门禁通过 0.70.7 / 0.70.7.0。
- 正常过期刷新复用 OAuthTokenCoordinator；渠道拒绝本身不刷新、不重试、不使账号失效。
- 真实最小四组对照全部 200；隔离本地 HTTP 网关的 Chat/Responses 流式、非流式、强制 echo 工具调用和工具输出续聊通过。旧请求形状也成功，未原样复现历史 51 工具请求，不能断言唯一根因。
- 账号凭据只在内存使用与隔离实例保存，未输出到工具日志或提交；运行中的网关配置未修改。
- 双架构安装器通过 FileVersion、自包含运行时、XBF/PRI、资源及 PE 架构门禁。x64：67,273,682 字节；ARM64：62,406,511 字节，均 0.70.7.0。仅构建、未安装；本地位于本工作树 artifacts。OpenList 目录查询及两份安装器上传均返回工具错误，远端归档未确认，保留本地产物。

# LLM Gateway — Agent 交接文档（AGENTS.md）

## 0.70.13 Chat Completions 转 Responses 超时终止修复（2026-11-13）

- 在 `ResponsesChatCompletionsAdapter.ForwardStreamingAsync` 中处理未收到可信 finish_reason 时的上游超时、IO 和 HTTP 传输异常；向仍连接的客户端发送 `response.failed`，并使用客户端取消令牌写出终止事件，避免上游取消导致只发创建事件后静默关闭。
- 超时返回结果与用量状态为 504，传输中断为 502；保留已收到可信完成标记后的 usage 尾部容错，以及客户端主动取消语义，不将部分输出当作完成。
- 新增 8 项回归覆盖，全量 Release 测试 2555/2555 通过，版本门禁通过 0.70.13 / 0.70.13.0。基于当前安装版本 0.70.12 的独立分支，未混入主工作区修改。未修改用户供应商超时配置；现场该供应商 10 秒总请求超时会限制慢响应，真实上游续聊仍待安装后验收。

- 双架构自包含安装器构建成功，通过版本、运行时、资源和架构门禁，仅构建未安装。OpenList 目录读取和上传均返回工具错误，归档未完成，本地产物保留。
- LLMGateway-Setup-0.70.13-arm64.exe：62400594 字节，SHA-256 16E6C31A6E88673DD0CE628017330F9090248B182BA1234188D87050CC08DDAD。
- LLMGateway-Setup-0.70.13-x64.exe：67261672 字节，SHA-256 AE443786628F04CE3EBD382823796535CD009B17A53E9EA43EF1A8F58E1E5C9D。

## 安装包发布要求

- 每次完成版本更新并生成、验证安装包后，在 GitHub 仓库 `WindZero14122/llm-gateway` 创建或更新对应版本的 GitHub Release，发布该版本全部架构的安装器以及该版本更新说明。
- 安装器必须作为 Release assets 上传；更新说明应包含主要变更、兼容性说明、验证结果和已知限制。不要将安装器提交到 Git 仓库。
- 优先使用已配置的 GitHub 连接或 `gh release` 发布。发布后核对 Release 标签、安装器文件名与大小，并确认 Release 页面可访问。
- 不再上传 OpenList 网盘。若 GitHub Release 无法创建或上传失败，保留已验证的本地产物，并在最终汇报中明确说明阻塞原因和未完成的发布项。

## 0.70.6 竞争池密文子代理原生分流修复（2026-11-10）

- 密文 agent_message 在准备池回放和 Chat 转换之前，选择池内唯一同账号 Codex OAuth 成员；延续来源与认证隔离。原生响应历史在便携开关两种状态下继续回到原生路径，完成存储遵守调用方开关。
- 原生执行 capture 交给 ResponsesEndpoint 现有 finally 记录实际供应商、模型、usage 与 attempt。
- 修复前新增的便携上下文流式/非流式回归复现 400；最终全量 Release 2473/2473 通过，CLI Release 构建与版本门禁通过。双架构桌面发布及安装器版本、运行时、资源与 PE 架构门禁通过，仅既有 WMC1506 和测试 CS8602。
- 安装器 x64：67,237,965 字节；ARM64：62,394,278 字节，FileVersion 均为 0.70.6.0，位于本工作树 artifacts。OpenList 目录查询和两架构上传均失败，远端归档未确认，保留本地产物。
- 未安装、未改用户模型配置、未调用真实模型上游；现场子代理执行与真实工具续聊仍待验收。

## 0.70.5 模型测试详情保留 JSON 多行内容（2026-11-10）

- 设置 `TextBox.AcceptsReturn` 后再赋值格式化的原始请求/响应正文，防止单行模式将其归一化为第一行。
- 保留 0.70.4 的可视高度与滚动设置；原始测试数据不修改。
- 全量 LLMGateway.Tests 2467/2467 通过；完整解决方案 Release 构建 0 错误（既有 WMC1506）；版本门禁通过 0.70.5 / 0.70.5.0。Windows Sandbox 未启用，未完成实时窗口截图复核。
- x64 安装器 `artifacts/LLMGateway-Setup-0.70.5-x64.exe`：67,249,849 字节，SHA-256 `AA62C64D7756B1CE313D8791921AC8B57B379F35D5810E65A59BC5C56183BDAF`；ARM64 安装器 `artifacts/LLMGateway-Setup-0.70.5-arm64.exe`：62,368,211 字节，SHA-256 `3D8232C8723C7F49682C88E55C492D668C29E34FACE29DB6A65E87F1D71041F9`。FileVersion 均为 0.70.5.0，通过自包含运行时、XBF/PRI、资源和 PE 架构门禁；仅构建，未运行或安装。
- OpenList `/天翼家庭盘/WindowsSoftware/LLM Gateway` 连接失败，远端归档未确认；两份本地产物保留。

## 0.70.4 模型测试详情原始正文多行显示修复（2026-11-10）

- 基于 0.70.3，为非空原始请求与响应正文设置明确的 TextBox 可视高度；空正文仍使用紧凑高度，超长内容可在框内滚动。
- 原始测试数据与 JSON 显示缩进策略保持不变。
- 全量 LLMGateway.Tests 2467/2467 通过；完整解决方案 Release 构建 0 错误（既有 WMC1506）；`eng/Validate-Project.ps1` 通过版本门禁 0.70.4 / 0.70.4.0。
- x64 安装器 `artifacts/LLMGateway-Setup-0.70.4-x64.exe`：67,243,814 字节，SHA-256 `A982716C3B2E374233C55DAFED4B2F89698A697DBD8052661D6CFB0DE2162EED`；ARM64 安装器 `artifacts/LLMGateway-Setup-0.70.4-arm64.exe`：62,367,840 字节，SHA-256 `6681CDEE8CC4AFC8CCF182BD466F01A7EEEF2894A79EA510FE8E7DDDBACFD215`。FileVersion 均为 0.70.4.0，通过自包含运行时、XBF/PRI、资源和 PE 架构门禁；仅构建，未运行或安装。
- OpenList `/天翼家庭盘/WindowsSoftware/LLM Gateway` 连接失败，远端归档未确认；两份本地产物保留。

## 0.70.3 模型测试详情原始文本按 JSON 结构智能换行（2026-11-10）

- 基于 0.70.2，模型测试详情中的有效 JSON 以缩进结构显示；普通文本或无效 JSON 保持内容原样，并由只读文本框按可用宽度软换行。
- 显示格式化不修改测试捕获的原始请求与响应数据。
- 全量 LLMGateway.Tests 2467/2467 通过；完整解决方案 Release 构建 0 错误（既有 WMC1506）；`eng/Validate-Project.ps1` 通过版本门禁 0.70.3 / 0.70.3.0。
- x64 安装器 `artifacts/LLMGateway-Setup-0.70.3-x64.exe`：67,260,957 字节；ARM64 安装器 `artifacts/LLMGateway-Setup-0.70.3-arm64.exe`：62,394,683 字节。FileVersion 均为 0.70.3.0，通过自包含运行时、XBF/PRI、资源和 PE 架构门禁；仅构建，未运行或安装。
- OpenList `/天翼家庭盘/WindowsSoftware/LLM Gateway` 连接失败，远端归档未确认；两份本地产物保留。

## 0.70.2 WebDAV 首次同步目录初始化修复（2026-11-10）

- 基于 0.70.1，在读取 vault.json 前按父子顺序确保 LLMGateway、同步空间、commits 和 objects 目录存在，避免父目录缺失导致 GET 409 而无法进入原有 404 初始化分支。真实读取冲突仍停止同步，保留 If-None-Match / If-Match 条件写入。
- 新增 4 项模拟 WebDAV 回归，覆盖首次同步、第二轮同步保留 vault、目录创建失败及真实 GET 冲突不覆盖；全量 Release 测试 2464/2464 通过，CLI Release 构建通过。双架构桌面发布与版本、运行时、资源和 PE 架构门禁通过，仅有既有 WMC1506。
- x64 安装器 artifacts/LLMGateway-Setup-0.70.2-x64.exe：67,241,151 字节；ARM64 artifacts/LLMGateway-Setup-0.70.2-arm64.exe：62,376,716 字节。FileVersion 均为 0.70.2.0；仅构建，未安装或在真实坚果云账户验收。
- OpenList 查询与安装器上传均失败，远端归档未确认，保留本工作树本地产物。

## 0.70.1 整合与审查修复（2026-11-10）

- 基于 ec96158 合并 WebDAV 4ff2a99，保留项目向量记忆、模型类型编辑、同步冲突处理及密钥占位符兼容。
- 复用新分支已具备的 Local API Key 遍历选择修复；补齐 Antigravity 元数据空目录兜底。
- 安装器原生发送退出事件并等待互斥体，避免启动不识别参数的旧 EXE；以 Restart Manager force 兼容旧版本和自定义数据根。交互安装仍由安装器提示关闭占用程序。
- Release 既有及新增目录回归 2458/2458 通过；另增加两项旧版数据库结构升级测试，分别覆盖 0.70.0 和 0.69.2，配置保留、迁移补齐和新表查询均通过。完整桌面与 CLI Release 构建及版本门禁通过。
- 双架构安装器已通过自包含运行时、XBF/PRI、PE 架构与 FileVersion 0.70.1.0 门禁；仅构建，不安装或调用真实模型。OpenList 目录查询与上传均失败，归档未确认，本地安装器保留于本工作树 artifacts。

## 0.70.0 Agent 项目向量长期记忆

- 在模型选择器增加 Agent 长期记忆 Embedding 模型选择，默认自动选择首个启用的 OpenAI 兼容直连 Embedding 模型；记忆 MCP 参数只接受文本，由网关向上游生成向量并记入用量账本。
- `project_context_memories` 记录 Embedding 模型身份、维度和归档状态；只在同一模型向量空间中计算余弦相似度。迁移 `202611090028_ProjectContextVectorMemoryIntegrity` 保留 0.69.0 的旧记录，旧记录和上游失败时按项目/可选工作区回退关键词检索。
- 增加 `project_memory_forget` 项目内归档操作、MCP 项目凭据会话校验及内容/标签/向量大小限制。Embedding 文本会发送到用户选定的兼容上游；更换模型时旧记忆保留，关键词仍可查。
- 验证：全量 Release 测试 2422/2422 通过；完整解决方案 Release 构建 0 错误，仅有既有 `WMC1506`；`eng/Validate-Project.ps1` 通过 `0.70.0 / 0.70.0.0`。x64 安装器 `artifacts/LLMGateway-Setup-0.70.0-x64.exe`（67,066,332 字节）与 ARM64 安装器 `artifacts/LLMGateway-Setup-0.70.0-arm64.exe`（62,215,619 字节）均为 `0.70.0.0`；仅构建，未安装或运行。OpenList 暂不可连接，安装器保留在本地，远端归档待连接恢复后完成。

## 0.68.4 Gemini 4 Argon 协议规范化与模型测试原始文本恢复（2026-11-08）

- x64 安装器 `artifacts/LLMGateway-Setup-0.68.4-x64.exe`：66,959,834 字节，SHA-256 `3E1E73A6AD83EE7A97B347476177411199E0D1781E3DAD5A2B39871D286DF3A8`；ARM64 `artifacts/LLMGateway-Setup-0.68.4-arm64.exe`：62,152,496 字节，SHA-256 `591DFCB4E57A7EE592959711D91FD6E604EDD3DC95B2017F9C5E0F82DCF8477D`。两份 FileVersion 均为 0.68.4.0，通过自包含运行时、XBF/PRI、资源和 PE 架构门禁，仅构建、未安装或运行。已上传至 OpenList `/天翼家庭盘/WindowsSoftware/LLM Gateway` 并核对文件名与大小一致。

- 恢复合入模型测试原始报文展示（原 7bd8bef）：
  - 在 `ModelTesting.cs` 中为 `ModelTestResult` 增加 `RawRequest` 与 `RawResponse` 字段及 `TruncatePayload` 保护；
  - 在 `ModelTestPresentation.cs` 中增加 `CreatePayloadSection` 与 `AddRawPayloadDetails`，在单模型测试弹窗与批量测试卡片展开项中显示“原始请求 JSON”与“原始返回文本”文本框；
  - 在 `MainPage.xaml.cs` 中反序列化读取并渲染原始报文详情；
  - 在 `AntigravityOAuthModelTestService`、`CodexOAuthModelTestService` 与 `ModelTestService` 中通过 `ModelTestPayloadCapture` 完整捕获发送给上游的请求包体与上游返回内容（包括 HTTP 错误报文）。
- 彻底解决 Gemini 4 Argon（及 Antigravity OAuth）调用 404 NOT_FOUND 根因：
  - 突破 Google Cloud Code Assist 服务端版本门禁：将 `AntigravityOAuthOptions` 的默认 `UserAgent` 与 `OnboardUserAgent` 从 `2.9.1` 升级至 `antigravity/hub/3.0.0 windows/amd64`，跨过服务端对新一代模型的 3.0.0+ 客户端版本封锁；
  - 补齐 Antigravity Request Labels 与 Model Enum 内部路由：在 `AntigravityRequestAdapter` 中针对 `gemini-4-argon` 各档位自动注入 `labels.model_enum`（`MODEL_PLACEHOLDER_M419`/`M418`/`M417`），补齐 `last_step_index`、`trajectory_id` 等上下文，严格按上游前缀顺序排列 `contents -> systemInstruction -> tools -> toolConfig -> labels -> generationConfig -> sessionId`；
  - 过滤占位项目 ID：当 projectId 为 `inductive-dreamer-qrkws` 或为空时，在请求 envelope 中忽略 `project` 字段，杜绝占位项目导致的 404/403 路由错误；
  - 确保 Argon 思考档位生成配置（`includeThoughts = true` 与 `thinkingLevel`）与 `maxOutputTokens = 65536` 正确注入，保持非流式转 SSE 聚合平稳解析。
- 自动化测试与质量门禁：
  - 新增定向单元测试覆盖 Argon Labels 与 model_enum 映射、占位 Project 过滤、User-Agent 3.0.0+ 版本门禁，全量 LLMGateway.Tests 2386/2386 测试全部通过；
  - 完整解决方案 Release 构建 0 错误（仅既有 WMC1506）；`eng/Validate-Project.ps1` 校验通过 0.68.4 / 0.68.4.0。

## 0.68.0 跨 Harness 项目记忆系统与 Project Context MCP 服务（2026-11-07）

- x64 安装器 `artifacts/LLMGateway-Setup-0.68.0-x64.exe`：66,900,931 字节，SHA-256 `C4F354452DD17E928B16609DC2B63AE1C41575506B85757E778F67C962F4EC41`；ARM64 `artifacts/LLMGateway-Setup-0.68.0-arm64.exe`：62,104,803 字节，SHA-256 `42B2A8DA1D9CAC3D1595B09D8AB06A8EFF470A738182EBA0A4CAE56A5519598B`。两份 FileVersion 均为 0.68.0.0，通过自包含运行时、XBF/PRI、资源和 PE 架构门禁，仅构建、未安装或运行。清单位于 `artifacts/LLMGateway-Setup-0.68.0-SHA256SUMS.txt`。

- 跨 Harness 项目记忆架构与统一上下文服务：
  - 在 `LLMGateway.Core.ProjectContext` 中定义项目（Project）、工作区（Workspace）、工作流（Workstream）、文档索引（Document）、会话（Session）、检查点（Checkpoint）与变更提案（Proposal）完备领域模型契约；
  - 提取无 UI 依赖的通用工作区路径安全策略 `ProjectPathPolicy`，严格限制路径穿越、保留敏感目录隔离并兼容现有侧边栏文件浏览服务；
  - 引入 EF Core 迁移 `202611070025_ProjectContextSchema`，在网关 SQLite 数据库建立 `project_context_*` 关系表族，支持多工作区、多工作流并行开发、不可变修订（TextRevision）哈希快照与游标事件流；
- 标准 MCP 工具与项目专属凭据隔离机制：
  - 在网关 `/mcp` 端点挂载 5 大标准项目上下文工具：`project_context_open`、`project_document_read`、`project_context_changes`、`project_checkpoint_append`、`project_change_propose`；
  - 引入 `sk-project-` 项目专属凭据机制，通过 `ProjectContextCredentialService` 颁发与验证；
  - 在 `ProjectContextMcpAccessFilter` 中实现工具可见性与调用权限动态拦截：项目凭据仅暴露并允许调用项目上下文工具，有效阻断外部 Agent 越权访问宿主私有识图、联网搜索与灵感管理工具；
- 跨 Harness 接入生态与管理 CLI 工具：
  - 交付 `tools/LLMGateway.ProjectContext.Cli` 命令行工具，支持 `init`、`status`、`workspace`、`doc`、`credential` 与 `checkpoint` 管理；
  - 预置通用 Agent Skill（`templates/skills/project-context/SKILL.md`）、`AGENTS.md` 规则注入片段及主流 Harness（Codex、OpenCode、Claude Code、Cursor）的一键接入配置模板；
  - 全面预留向下一代跨 Harness 嵌入向量记忆演进能力（基于不可变版本快照与租户分区）。
- 自动化测试与质量门禁：
  - 新增定向单元测试覆盖凭据加解密验证、文档多维匹配策略、SQLite 仓储生命周期、服务层作用域隔离、检查点幂等性及提案流转，全量 LLMGateway.Tests 2371/2371 测试全部通过；
  - 完整解决方案 Release 构建 0 错误（仅既有 WMC1506）；`eng/Validate-Project.ps1` 校验通过 0.68.0 / 0.68.0.0。
## 0.69.0 上游模型类型规范化与跨会话向量记忆存储（2026-11-08）

- x64 安装器 rtifacts/LLMGateway-Setup-0.69.0-x64.exe：67,032,456 字节；ARM64 rtifacts/LLMGateway-Setup-0.69.0-arm64.exe：62,204,508 字节。两份 FileVersion 均为 0.69.0.0，通过版本、自包含运行时、XBF/PRI、资源和 PE 架构门禁，仅构建、未安装或运行。
- 上游模型类型规范化（解耦大类与文本输入能力）：
  - 正式建立八大一级任务类型：TextGeneration、ImageGeneration、VideoGeneration、SpeechSynthesis、SpeechRecognition、Embedding、Rerank、Decision（涵盖 Jev/优先级判断）；
  - 保留原有 Capability（Vision、Video 等）作为文本模型的输入特性能力，杜绝大类概念混淆；
  - ProviderModel 持久化新增 ModelTypesJson 与 PrimaryModelType，通过 EF Core 迁移 202611080026_ModelTypeNormalization 实现历史模型平滑升级。
- 跨会话向量记忆存储（ProjectContext 扩展）：
  - 扩充数据表 project_context_memories（迁移 202611080027_ProjectContextMemories），提供按项目与工作区物理隔离的余弦相似度检索底座；
  - 在 MCP 工具暴露 project_memory_store 与 project_memory_search 端点，支持 Agent 跨会话安全读写项目向量记忆。
- 自动化测试与质量门禁：
  - 新增 ModelTypeNormalizationTests 与 ProjectContextVectorMemoryTests 定向测试；
  - 全量 LLMGateway.Tests 2409/2409 测试全部通过；完整解决方案 Release 构建 0 错误（仅既有 WMC1506）；ng/Validate-Project.ps1 校验通过 0.69.0 / 0.69.0.0。测试使用模拟数据，未调用真实模型上游或修改用户配置与数据库。

## 0.69.1 模型类型可视化编辑（2026-11-09）

- 模型编辑弹窗新增八类 ModelType 多选开关及“主展示类型”下拉菜单；主类型选项只包含当前已选类型，至少选择一种类型后才能保存。
- 未标注类型的历史模型继续以 TextGeneration 默认值显示；关闭 TextGeneration 时收起文本生成配置区，保留已有 Capability、思考强度和上下文配置。
- `ModelTypeEditorPolicy` 集中规整选中类型、处理主类型回退并提供本地化标签；新增测试覆盖主类型选择回退、类型去重和非法枚举过滤。
- 全量 LLMGateway.Tests 通过 2411/2411；WinUI x64 Release 编译通过（仅既有 WMC1506）。
## 0.69.2 WebDAV 同步合并、密钥隔离与冲突处理完善（2026-11-09）

- x64 安装器 `artifacts/LLMGateway-Setup-0.69.2-x64.exe`：66,894,538 字节；ARM64 `artifacts/LLMGateway-Setup-0.69.2-arm64.exe`：62,084,148 字节。两份 FileVersion 均为 0.69.2.0，通过自包含运行时、XBF/PRI、资源和 PE 架构门禁，仅构建、未安装或运行；本地清单位于 `artifacts/LLMGateway-Setup-0.69.2-SHA256SUMS.txt`。
- 完善 WebDAV 多设备同步与数据保护：
  - 使用 SQLite 触发器跟踪普通写入、批量更新和删除墓碑；基于设备、账号和空间上次成功提交的快照执行三方合并；
  - 同步灵感附件加密对象；校验内容哈希、图像签名和附件目标路径；远端同步项目不包含本地文件夹路径，并提供本地绑定入口；
  - 为配置、偏好、项目、灵感和 API Key 冲突提供本地/云端选择，灵感卡片支持保留两份；决策与冲突版本指纹绑定，成功发布后才确认处理完成；
  - 将优先级决策设置的设备 DPAPI 密钥从便携设置剥离；API Key 关闭同步时不发布也不覆盖本机密钥；云端入口必须带强 ETag 并使用条件写入，否则在导入前停止。
- 自动化测试与质量门禁：
  - WebDAV 定向测试 32/32、全量 LLMGateway.Tests 2393/2393 通过；
  - 完整解决方案 Release 构建 0 错误，仅有既有 WMC1506 警告；`eng/Validate-Project.ps1` 校验通过 0.69.2 / 0.69.2.0。
  - 已归档至 OpenList `/天翼家庭盘/WindowsSoftware/LLM Gateway`：x64 `LLMGateway-Setup-0.69.2-x64.exe`（66,894,538 字节）、ARM64 `LLMGateway-Setup-0.69.2-arm64.exe`（62,084,148 字节）；只上传安装器，未上传哈希清单或校验数据；远端文件名和大小已复核。
  - 未连接真实 WebDAV 服务器，尚无双设备联机验收证据。

## 0.69.0 WebDAV 多设备数据安全加密同步（2026-11-08）

- x64 安装器 `artifacts/LLMGateway-Setup-0.69.0-x64.exe`：66,864,203 字节，SHA-256 `80B0CF9B7FEE9ACE8D41922CE6D07AD6C1930468BAD7DB8CFFFF8068A9FCC621`；ARM64 `artifacts/LLMGateway-Setup-0.69.0-arm64.exe`：62,049,363 字节，SHA-256 `E69B332872A2746CD066885071B6C3496B0BF37E50127B557FF98FAB18C3912B`。两份 FileVersion 均为 0.69.0.0，通过自包含运行时、XBF/PRI、资源和 PE 架构门禁，仅构建、未安装或运行。清单位于 `artifacts/LLMGateway-Setup-0.69.0-SHA256SUMS.txt`。

- 完整支持 WebDAV 多设备数据安全加密同步与冲突处理：
  - 架构与范围脱敏：通过便携数据模型同步网关模型配置、系统偏好、项目信息及灵感卡片，通过严格白名单隔离 OAuth Token、本地账本与物理路径，杜绝跨设备密钥与路径冲突；
  - 端到端强加密：引入基于 PBKDF2 与 AES-256-GCM 的本地保险库（`SyncVaultCrypto`），云端纯密文存储，保护用户数据隐私；
  - 条件发布与并发控制：利用 WebDAV 传输（`WebDavSyncTransport`）及 ETag / `If-Match` / `If-None-Match` 条件发布，杜绝跨设备写覆盖；
  - 智能三方合并与墓碑隔离：实现 `SyncMergeEngine` 支持配置图整体合并、灵感卡片逐条时间戳三方合并与墓碑感知冲突隔离；
  - 原生 UI 控制面板：新增 `WebDavSyncPanel`，支持连通性测试、凭据 DPAPI 安全保存、手动即时同步与 15 分钟后台自动定时同步。
- 自动化测试与质量门禁：
  - 新增 9 项定向单元测试，全量 LLMGateway.Tests 2370/2370 测试全部通过；
  - CodexSubagentSmoke 42/42、CodexConnectionSmoke 61/61、DiagnosticsSmoke 21/21 自动化 UI 烟雾测试全部通过；
  - 完整解决方案 Release 构建 0 错误（仅既有 WMC1506）；`eng/Validate-Project.ps1` 校验通过 0.69.0 / 0.69.0.0。测试使用模拟数据，未调用真实模型上游或修改用户配置与数据库。

## 0.67.31 Antigravity OAuth 支持获取与选择 Gemini 4 模型（2026-11-06）

- x64 安装器 `artifacts/LLMGateway-Setup-0.67.31-x64.exe`：66,717,016 字节，SHA-256 `90C004786A2DFE36DFB20F2939D8D98D617B624AC20BC023361B16CAC689F90D`；ARM64 `artifacts/LLMGateway-Setup-0.67.31-arm64.exe`：61,928,829 字节，SHA-256 `A83A601E02191F5CCB52A83CFF6D32DEC85B0D0FB0453EDF0C09C4D83BAC509D`。两份 FileVersion 均为 0.67.31.0，通过自包含运行时、XBF/PRI、资源和 PE 架构门禁，仅构建、未安装或运行。清单位于 `artifacts/LLMGateway-Setup-0.67.31-SHA256SUMS.txt`。

- 解决 Antigravity（Gemini OAuth）上游未下发 Gemini 4 导致目录缺失模型的问题：
  - 在 `AntigravityOAuthClient` 中预置官方验证的已知模型集合 `DefaultKnownModels`（包含 `gemini-4-argon`（Gemini 4 官方首发正式模型）、`gemini-4-carbon`、`gemini-2.5-pro` 与 `gemini-2.5-flash`）；
  - 在 `ParseModels` 动态目录解析后执行不区分大小写的去重合并：当 Google Cloud Code Assist 上游服务端未主动列出新一代模型时自动补全兜底，上游下发时优先保留上游官方最新元数据；
  - 在 `ModelCatalogPresets` 中完善 `gemini-4-argon` 与 `gemini-4-carbon` 的架构元数据与参数信息预置。
- 自动化测试与质量门禁：
  - 新增定向单元测试覆盖 Gemini 4 预置补全及上游自定义元数据优先策略，全量 LLMGateway.Tests 2361/2361 测试全部通过；
  - 完整解决方案 Release 构建 0 错误（仅既有 WMC1506）；`eng/Validate-Project.ps1` 校验通过 0.67.31 / 0.67.31.0。测试使用模拟数据，未调用真实模型上游或修改用户配置与数据库。

## 0.67.30 灵感附图双击复制手势修复与卡片详情点击解耦（2026-11-05）

- x64 安装器 `artifacts/LLMGateway-Setup-0.67.30-x64.exe`：66,718,178 字节，SHA-256 `A0F466086696D66D033236CD0D49F1B095DE7731F1B53540EEE79FE26AD53477`；ARM64 `artifacts/LLMGateway-Setup-0.67.30-arm64.exe`：61,930,036 字节，SHA-256 `97433E39CB1E4D6E879F0E1ABF46B4E8F686E34560D66D852E0944ABA843EB5C`。两份 FileVersion 均为 0.67.30.0，通过自包含运行时、XBF/PRI、资源和 PE 架构门禁，仅构建、未安装或运行。清单位于 `artifacts/LLMGateway-Setup-0.67.30-SHA256SUMS.txt`。

- 彻底解耦灵感卡片点击与附图手势交互边界：
  - 在 `InspirationPage.xaml.cs` 的 `InspirationCard_Tapped` 中增加 `IsInsideAttachmentPreview` 防御拦截，当点击源位于附图预览区域或附图控制器作用树内时立即退出，彻底杜绝点击图片误触发卡片单击进入灵感详情（`BeginEditAsync`）；
  - 在 `InspirationCardPresentation` 中新增 `IsAttachmentPreviewTarget` 统一判定策略，集中收敛附图容器元素名、Tag 与控制器关联规则；
  - 在 `InspirationPage.xaml` 中为附图缩略图容器 `AttachmentPreviewGrid` 补充显式 `Background="Transparent"` 与 `IsDoubleTapEnabled="True"`，消除 Hit Testing 穿透与圆角区域漏击风险；
- 修复附图手势控制器生命周期与持久可用性：
  - 在 `AttachmentImageInteraction.cs` 的 `AttachmentGestureController` 中解耦 `OnUnloaded` 与 `Dispose`：父容器 Visibility 折叠隐藏或列表滚动离屏时仅执行 `ClearPending()` 取消悬挂定时器与未完成点击，不再解绑事件或置位销毁，使卡片切回前台后手势持续就绪；
  - 引入 `ConditionalWeakTable` 弱引用映射集中管理元素控制器绑定，提供 `IsAttached` 识别并安全处理复用替换；
  - 优化 `AttachmentPreview_Loaded` 绑定时序，移除对 `Attachments` 数据即时就绪的脆弱门禁，确保视觉元素挂载时始终初始化手势控制器，并在手势发生时动态解析实时附件目标。

- 自动化测试与质量门禁：
  - 新增 7 项定向单元测试，全量 LLMGateway.Tests 2360/2360 测试全部通过；
  - CodexSubagentSmoke 42/42、CodexConnectionSmoke 61/61 自动化 UI 烟雾测试全部通过；
  - 完整解决方案 Release 构建 0 错误（仅既有 WMC1506）；`eng/Validate-Project.ps1` 校验通过 0.67.30 / 0.67.30.0。测试使用模拟数据，未调用真实模型上游或修改用户配置与数据库。

## 0.67.29 网关连接后子代理模型指定保存与回退修复（2026-11-05）

- x64 安装器 `artifacts/LLMGateway-Setup-0.67.29-x64.exe`：66,716,914 字节，SHA-256 `7895FC22EF444AF5B6FF5C83E9C2C74CA66EA460ADD2F49B08020A0413F6464F`；ARM64 `artifacts/LLMGateway-Setup-0.67.29-arm64.exe`：61,931,613 字节，SHA-256 `92D0CA21692B96C658F6046BF9C5843FB5660237DB28B634AC18B848A3D16275`。两份 FileVersion 均为 0.67.29.0，通过自包含运行时、XBF/PRI、资源和 PE 架构门禁，仅构建、未安装或运行。清单位于 `artifacts/LLMGateway-Setup-0.67.29-SHA256SUMS.txt`。

- 网关子代理模型保存与离线配置彻底解耦：
  - 修复 `MainPage.CodexSubagents.cs` 中 `ReadCodexSubagentSelection` 在网关连接状态下因原生离线控件（`CodexNativeSubagentModelComboBox` 默认项“跟随主代理模型”）污染导致 `followsModel` 恒为 `true`、进而截断并清空所选网关子代理模型的严重缺陷；
  - 明确连接态与离线态边界：离线态由原生控件推导；连接态完全由“子代理配置模式”（`IsFollowModelMode` / `IsFollowReasoningMode`）与“网关连接Codex后子代理”下拉选择决定，原生控件仅作为离线恢复锚点；
  - 当在“网关连接Codex后子代理”下拉框选中有效模型时，自动清理旧的“不可用：xxx”条目，消除视觉噪音与误导。
- 完整支持直连供应商模型担任子代理与重启恢复：
  - 在 `CodexSubagentConfigurationCoordinator.cs` 的 `ReconcileManagedDiskState` 与 `SelectionMatchesManagedSlug` 中引入 `CodexSubagentModelCatalog.Build(snapshot)`，对齐由 `config.toml` 读取的 managedSlug 时覆盖 `snapshot.ExposedModels` 与直连 `ProviderModels`（如 Gemini 3.8 Flash 等直连模型），确保正确归属为 `Gateway` 来源并恢复元数据；
  - 完善 `CandidateMatchesPreference` 与 `LoadAsync` 中的 `gatewayBacked` 判定，使直接供应商模型能被精确定位，消除重启后误退回 Native 并追加“不可用：gpt-6-luna”的死循环。
- 自动化测试与质量门禁：
  - 新增定向单元测试 `Connected_save_and_reconcile_direct_provider_model_preserves_gateway_source` 并强化 UI 烟雾测试（原生下拉跟随主代理时自定义网关子代理正常保存不被覆盖），全量 LLMGateway.Tests 2353/2353 测试全部通过；
  - CodexSubagentSmoke 42/42、CodexConnectionSmoke 61/61 自动化 UI 烟雾测试全部通过；
  - 完整解决方案 Release 构建 0 错误（仅既有 WMC1506）；`eng/Validate-Project.ps1` 校验通过 0.67.29 / 0.67.29.0。测试使用模拟数据，未调用真实模型上游或修改用户配置与数据库。

## 0.67.28 侧边栏文件页运行 exe 彻底移除成功提示条（2026-11-05）

- x64 安装器 `artifacts/LLMGateway-Setup-0.67.28-x64.exe`：66,725,876 字节，SHA-256 `214C6F24FA2C5D3413094E95CA96289C661D20FFF09D58EC73CA3D832045190E`；ARM64 `artifacts/LLMGateway-Setup-0.67.28-arm64.exe`：61,910,672 字节，SHA-256 `6A97AFC055DF16ABCC02D806459A04405FECC675F001997722A7DF71B6497836`。两份 FileVersion 均为 0.67.28.0，通过自包含运行时、XBF/PRI、资源和 PE 架构门禁，仅构建、未安装或运行。清单位于 `artifacts/LLMGateway-Setup-0.67.28-SHA256SUMS.txt`。

- 侧边栏文件页静默运行优化：
  - 移除 `SidebarFilesPage.xaml.cs` 的 `RunExecutableEntryAsync` 中成功启动程序时弹出的 `已启动程序：{entry.Name}` 绿色状态条；
  - 整体运行交互与 Windows 原生资源管理器保持完全一致的静默无干扰体验，正常启动外部应用不展示任何多余提示条，仅在发生异常或无法启动时报告错误。
- 自动化测试与质量门禁：
  - 全量 LLMGateway.Tests 2352/2352 测试全部通过；
  - 完整解决方案 Release 构建 0 错误（仅既有 WMC1506）；`eng/Validate-Project.ps1` 校验通过 0.67.28 / 0.67.28.0。测试使用模拟数据，未调用真实模型上游或修改用户配置与数据库。

## 0.67.27 侧边栏文件页单击 exe 消除顶部状态栏气泡提示（2026-11-05）

- x64 安装器 `artifacts/LLMGateway-Setup-0.67.27-x64.exe`：66,733,796 字节，SHA-256 `FF66041B6EABBE2D6C8E2FC8F88C611FA3C994E739E7B2AE4CB1985A3F7E994B`；ARM64 `artifacts/LLMGateway-Setup-0.67.27-arm64.exe`：61,900,379 字节，SHA-256 `CB55B6B669B497A846410F1ED3B07064BDAED10AABF483BF79F028374124CC21`。两份 FileVersion 均为 0.67.27.0，通过自包含运行时、XBF/PRI、资源和 PE 架构门禁，仅构建、未安装或运行。清单位于 `artifacts/LLMGateway-Setup-0.67.27-SHA256SUMS.txt`。

- 侧边栏文件页交互静默优化：
  - 移除 `SidebarFilesPage.xaml.cs` 的 `FileTree_ItemInvoked` 中单击 `.exe` 时弹出的 `可执行程序：{Name}（双击直接运行）` 状态栏提示；
  - 单击 `.exe` 仅静默设置 `SelectedNode` 并保留在文件树视图，不打扰用户浏览体验；实际双击或回车拉起程序时才进行成功或失败的反馈。
- 自动化测试与质量门禁：
  - 全量 LLMGateway.Tests 2352/2352 测试全部通过；
  - 完整解决方案 Release 构建 0 错误（仅既有 WMC1506）；`eng/Validate-Project.ps1` 校验通过 0.67.27 / 0.67.27.0。测试使用模拟数据，未调用真实模型上游或修改用户配置与数据库。

## 0.67.26 侧边栏文件页支持直接双击运行 exe 可执行程序（2026-11-05）

- x64 安装器 `artifacts/LLMGateway-Setup-0.67.26-x64.exe`：66,734,879 字节，SHA-256 `FC49DD8F09DA481D8A0AE7F6496BAA2FD2A2C10D86A620D7DE083753E0CB5383`；ARM64 `artifacts/LLMGateway-Setup-0.67.26-arm64.exe`：61,928,506 字节，SHA-256 `7E1BF6D9F01D71787875247A1508B080D703E042428C71A07C1703B545166D1E`。两份 FileVersion 均为 0.67.26.0，通过自包含运行时、XBF/PRI、资源和 PE 架构门禁，仅构建、未安装或运行。清单位于 `artifacts/LLMGateway-Setup-0.67.26-SHA256SUMS.txt`。

- 侧边栏文件页支持直接双击运行 exe：
  - 交互解耦与单击视觉反馈：在 `SidebarFilesPage.xaml.cs` 的 `FileTree_ItemInvoked` 中识别 `ProjectFileAccessPolicy.IsExecutableFile`，单击时不再折叠文件树进入预览面板，而是选中对应节点并在状态栏提示“可执行程序：{Name}（双击直接运行）”，为双击运行留出连续操作上下文；
  - 双击与回车运行绑定：在 `FileTree` 以及条目数据模板 `Grid` 上分别绑定 `DoubleTapped` 路由事件（`FileItem_DoubleTapped` 与 `FileTree_DoubleTapped`），并在 `KeyDown` 中支持键盘 Enter 键触发，双击或回车时调用 `RunExecutableEntryAsync` 启动程序；
  - 原生安全调用封装：在 `ProjectFileShellService` 中实现 `RunExecutableAsync`，严格限定只有 `.exe` 文件允许直接拉起，利用 `ProcessStartInfo`（设置 `UseShellExecute = true` 且工作目录设为程序所在目录）启动外部程序，妥善处理 UAC 用户取消（错误代码 1223）与异常状态回显；
  - 右键菜单与预览联动：在 `ProjectFileContextMenu` 中为 `.exe` 文件将禁用的“打开”动态升级为启用的“运行”操作；在预览界面（`PreviewOpenButton`）同步适配“运行程序”支持；文件信息弹窗显示运行支持状态。
- 自动化测试与质量门禁：
  - 新增 11 项定向单元测试，全量 LLMGateway.Tests 2352/2352 测试全部通过；
  - 完整解决方案 Release 构建 0 错误（仅既有 WMC1506）；`eng/Validate-Project.ps1` 校验通过 0.67.26 / 0.67.26.0。测试使用模拟数据，未调用真实模型上游或修改用户配置与数据库。

## 0.67.25 优先级决策模型支持选择普通 LLM 与设置面板条件联动体验重构（2026-11-05）

- 优先级决策设置面板交互与条件联动重构：
  - 引擎配置条件显隐与视觉降噪：在 MainPage.xaml 中引入基于当前所选引擎的条件显隐联动逻辑（InspirationPriorityInternalPanel、InspirationPriorityOpenAiPanel、InspirationPriorityTypeSafePanel 及 InspirationPriorityNativePolicyPanel），隐藏无关引擎的输入表单与说明；
  - 移除瞬态开关交互缺陷：彻底移除反直觉的“清除 API Key”开关（ToggleSwitch），替换为直观的密钥保存状态指示徽标文本（● 已配置加密密钥 / 未配置）与紧凑的“清除密钥”操作按钮（Button），明确动作意图与持久化回显；
  - 原生策略专属性归位：将“自动应用原生决策结果”与“置信度阈值”收敛至原生 API 专属子面板，仅在选择 OpenAI Decisions 或 TypeSafe 时显现，消除在普通网关模型下的概念混淆；
  - 页面排版约束：收敛引擎配置卡片与输入控件宽度（MaxWidth="680" / MinWidth="220"），消除宽屏通栏拉伸失焦问题。
- 优先级决策模型与评审模型解耦：
  - 核心配置扩展：在 InspirationPriorityDecisionSettings 中新增 InternalModelId 可空配置项，并在反序列化与规整化（Normalize()）中保持向后兼容（留空自动回退为跟随评审模型）；
  - 设置界面适配：在“优先级决策模型”卡片中新增“网关决策模型”下拉选择菜单（InspirationPriorityInternalModelCombo），预置“跟随上方评审模型（默认）”并动态枚举网关已启用的全部可用内部模型，支持独立指定普通 LLM 担任决策模型；
  - 提示词工程约束：在 InspirationReviewPromptBuilder.BuildPriority 中强化角色系统提示，将普通语言模型改造成高确定性决策器，引导输出包含 priority（P0~P3）与可选 
eason（简要裁决理由）的标准 JSON 结构，并明确禁止 Markdown 代码围栏与冗余对话；
  - 鲁棒解析与附图降级防护：在 InspirationReviewAnswerParser 中实现 ParsePriorityLlm，自适应代码块剥离、标准 JSON 字段提取、混合文本内嵌 JSON 块匹配及文本兜底识别；在 InspirationPage.xaml.cs 中实现调度逻辑，并在选定的普通决策模型不支持视觉且遇 400 报错时自动进行纯文本降级重试。
- 自动化测试与质量门禁：
  - 新增 11 项定向单元测试，全量 LLMGateway.Tests 2341/2341 测试全部通过；
  - 完整解决方案 Release 构建 0 错误（仅既有 WMC1506）；`eng/Validate-Project.ps1` 校验通过 0.67.25 / 0.67.25.0。测试使用模拟数据，未调用真实模型上游或修改用户配置与数据库。
- x64 安装器 rtifacts/LLMGateway-Setup-0.67.25-x64.exe：66,726,766 字节，SHA-256 847A96AA8B7B2D138AFB02D18A7D0AD4969F9EE38CAC9C379CB0EA7310AFADE0；ARM64 rtifacts/LLMGateway-Setup-0.67.25-arm64.exe：61,929,617 字节，SHA-256 9228F16D76B74708994E0270E7AC231BD71A640FC84C14F40115AB0BC9C04731。两份 FileVersion 均为 0.67.25.0，通过自包含运行时、XBF/PRI、资源和 PE 架构门禁，仅构建、未安装或运行。清单位于 rtifacts/LLMGateway-Setup-0.67.25-SHA256SUMS.txt。
## 0.67.24 侧边栏成本页卡片标题置于数值上方（2026-11-04）

- 侧边栏成本页卡片布局优化：
  - 将 `SidebarCostPage.xaml` 中的 8 项指标卡片（总量、成本、缓存、命中率、输入、输出、速度、成功率）在 `StackPanel` 内的排列顺序由数值在上标题在下调整为标题在上数值在下；
  - 与主窗口指标卡片视觉层级统一，保留原有点阵布局、自适应字体、样式和 ToolTip 交互；
  - 新增 `Sidebar_cost_page_xaml_places_metric_labels_above_values` 自动化 XAML 布局校验测试。
- 自动化测试与质量门禁：
  - 新增 1 项定向单元测试，全量 LLMGateway.Tests 2330/2330 测试全部通过；
  - 完整解决方案 Release 构建 0 错误（仅既有 WMC1506）；`eng/Validate-Project.ps1` 校验通过 0.67.24 / 0.67.24.0。测试使用模拟数据，未调用真实模型上游或修改用户配置与数据库。

- x64 安装器 `artifacts/LLMGateway-Setup-0.67.24-x64.exe`：66,706,086 字节，SHA-256 `23E892E9B456DF80CA8367F5C1F607DDAEE88BC3FB3F8B412DB030F22A23950F`；ARM64 `artifacts/LLMGateway-Setup-0.67.24-arm64.exe`：61,890,480 字节，SHA-256 `D6E4B00BBA24728796C6CD4CA51CC45278DE46361D13CDAE8DA46FCA4252BC22`。两份 FileVersion 均为 0.67.24.0，通过自包含运行时、XBF/PRI、资源和 PE 架构门禁，仅构建、未安装或运行。清单位于 `artifacts/LLMGateway-Setup-0.67.24-SHA256SUMS.txt`。

## 0.67.23 原生上下文文案精简、思考强度标准排序与子代理保存修复（2026-11-04）

- 精简原生上下文容量下拉菜单文案：
  - 移除 CodexNativeContextComboBox 选项中的 (xxx tokens) 括号及其内容，统一呈现为简洁分档短标签（256k, 272k, 300k, 400k, 512k, 1024k），首项精简为“未设置”，消除界面冗余；
- 思考强度下拉菜单标准层级排序：
  - 在 UpdateNativeSubagentReasoningEffortOptions 与 UpdateSubagentReasoningEffortOptions 中引入标准分档层级排序 GetReasoningEffortTierOrder，严格按照 Low -> Medium -> High -> Xhigh -> Max 升序排列，消除底层英文字母字典序错乱；
- 彻底解耦并修复子代理模型与思考强度保存及加载机制：
  - 彻底解耦原生离线子代理配置与网关接管子代理配置的读取与判断，防止因网关默认 ollow-all 模式篡改原生模型的保存与回显；
  - 移除两套思考强度控件间的交叉赋值污染；
  - 补齐 PopulateSubagentModelComboBox 载入时原生思考强度下拉框初始化调用 UpdateNativeSubagentReasoningEffortOptions(preference.NativeReasoningEffort)；
  - 补齐 ToSelection 中 Native 模型来源丢失的 NativeReasoningEffort 传递，并在 CodexSubagentConfigEditor 中健全原生思考强度的 EffortSlot 恢复支持。
- 自动化测试与质量门禁：
  - 新增 3 项定向单元测试，全量 LLMGateway.Tests 2329/2329 测试全部通过；
  - CodexSubagentSmoke 38/38、CodexConnectionSmoke 61/61 自动化 UI 烟雾测试全部通过；
  - `eng/Validate-Project.ps1` 校验通过 0.67.23 / 0.67.23.0。测试使用模拟数据，未调用真实模型上游或修改用户配置与数据库。
- x64 安装器 `artifacts/LLMGateway-Setup-0.67.23-x64.exe`：66,694,506 字节，SHA-256 `8E59478D5FEDA0C51C51515B6F3B316CF2CA08AFF10092D65C296002262815A7`；ARM64 `artifacts/LLMGateway-Setup-0.67.23-arm64.exe`：61,902,742 字节，SHA-256 `9F5C7290BB20CD137CF46AC4DE16A58A404A76E6B3CB97EF02F03B8C49A1E402`。两份 FileVersion 均为 0.67.23.0，通过自包含运行时、XBF/PRI、资源和 PE 架构门禁，仅构建、未安装或运行。清单位于 `artifacts/LLMGateway-Setup-0.67.23-SHA256SUMS.txt`。
# 0.67.21 Codex 标题处理修复

## 0.67.22 完整工具历史跨路由恢复与来源冲突保护（2026-11-03）

- 接入 cbabadd 的完整 function/custom 工具轮次便携重放修复；异路由完整调用与结果保留，关联 reasoning 不进入目标路由或便携快照。
- 工具来源按成功响应 output、认证分区和路由进行快照分类；来源冲突在原生快速路径之前拒绝，异路由工具进入完整轮次校验。保持密文代理消息、原生 blocker、同路由 reasoning 和缓存生命周期边界。
- 新增固定拒绝原因、来源类别及便携工具计数诊断，不保存参数、输出或密文。覆盖109项合成现场结构、来源冲突及流式/非流式模拟端点。
- 验证：Release全量2326/2326通过，完整解决方案构建0错误（既有WMC1506和3条CS8602），版本门禁通过0.67.22 / 0.67.22.0；诊断脱敏追加定向49/49通过。全部使用合成输入、临时数据库和模拟上游。
- 现场 GW-8d1963520e55457e9e35860b90e707fd 为0.67.20本地 replay_prepare 409且未发上游；旧记录没有具体分支，不能断言唯一根因。未部署或调用真实模型，真实续聊仍待验收。
- 双架构自包含安装器构建通过版本、运行时、资源和架构门禁，FileVersion均0.67.22.0，仅构建、未安装。x64：66,698,693字节，SHA-256 `093420937135E3E61375D56FA11114CE78E6823CFA828CE419C77317CE2600B2`；ARM64：61,907,870字节，SHA-256 `449B4AAAFB32E504A05B4030CC9532239885CA786AEB7FA50A3D652901B8D3C0`。清单为 `artifacts/LLMGateway-Setup-0.67.22-SHA256SUMS.txt`，双架构产物已复制至主目录artifacts；未删除其他任务的历史产物。


- 基于 252c773 / 0.67.20 的隔离分支 codex/title-marker-06721；保留主工作树及其他工作树原有修改。
- 标题路由支持 gpt-6-luna 与 gpt-5.6-luna；显式映射、OAuth 身份验证保持。
- 明确标题请求且开关开启时，仅对本地额度阻断提供符合受支持 title/description schema 的回退；未知必填字段保留409。
- 标题响应不入普通 replay；输入校验保留。诊断开启时将标题处理结果写入 1 MiB 滚动 title-observations.ndjson，不保存正文、元数据原文或凭据。
- 全量 Release 测试2315/2315通过，完整解决方案构建0错误（既有WMC1506），版本门禁通过。
- 实际成功标题未添加 G: 的精确现场断点尚未复现；安装和真实 Codex 自动标题验收仍待执行，不能将模拟测试等同于现场修复确认。

# LLM Gateway — Agent 交接文档（AGENTS.md）

## 0.67.19 拖动排序实时让位（2026-11-03）

- 导航、供应商、供应商模型、竞争池及竞争/保底组成员拖动时实时让位，支持取消与边缘滚动；系统关闭动画时直接显示目标位置。
- 供应商排序以事务只更新排序字段和内置卡片顺序设置；模型排序以事务校验完整列表并只更新排序字段，不重新写入凭据。
- 0.67.18 已由另一隔离分支使用，本分支使用 0.67.19 避免不同构建共用版本号；本分支未集成该分支的 Responses 代码。
- 全量 Release 测试 2301/2301，通过完整解决方案 Release 构建和版本门禁；构建存在既有 WMC1506，测试编译存在既有 CS8602。模拟数据完成导航、供应商、供应商模型、竞争池、竞争组及保底组鼠标拖动；录像确认导航、模型和竞争组按住期间实时让位，验证 Escape、跨组拒绝、竞争池边缘滚动与持久化恢复。x64 发布版在独立数据目录和临时端口通过启动烟测；未调用真实模型上游。
- 自包含安装器仅构建，未安装：x64 `artifacts/LLMGateway-Setup-0.67.19-x64.exe` 66,683,159 字节，SHA-256 `668FC988597BAD31834A825B3D1E3415084B4DF24FA962CBCDBC06C5FB4157C8`；ARM64 `artifacts/LLMGateway-Setup-0.67.19-arm64.exe` 61,922,029 字节，SHA-256 `A80A7FEC41B3BD90915483B58CCE952D9A4C602898505CA7DD37E5048DFEA595`。两者 FileVersion 均为 0.67.19.0，发布资源和架构门禁通过；校验清单为 `artifacts/LLMGateway-Setup-0.67.19-SHA256SUMS.txt`。
- 追加隔离界面验证：从提交 `e5e55e1` 另建测试副本，使用独立数据目录和端口，以 `ApplicationTheme.Light` 强制整个测试应用浅色，并在测试副本中强制走关闭动画分支；供应商卡片让位与保存成功，录像帧经目视检查。生产二进制未修改、未更改系统主题或动画设置；这证明分支行为，不等同于实际切换系统动画设置。随后仅在测试副本清单中设置 DPI-unaware，UIA 报告 96 DPI、scale 1，模拟条件下拖放和保存通过；该测试不等同于在另一台显示器上以生产 PerMonitorV2 配置测试。机器实际测试显示器为 192 DPI、scale 2。Windows Sandbox 未启用，真实高对比度和其他物理 DPI 仍未验证。


## 0.67.20 直接拖动卡片排序（2026-11-03）

- 移除供应商、供应商模型、竞争池和成员卡片的拖动手柄，卡片表面支持直接拖动排序；按钮等交互控件和嵌套成员卡片独立处理。
- 拖动超过阈值后接管指针，保留普通点击、实时让位和松开保存。
- Release 全量测试 2301/2301，解决方案构建和版本门禁通过；模拟数据上验证供应商与竞争组排序、普通点击及竞争池拖动触发。双架构安装器已构建并通过发布校验，未安装。

## 0.67.17 灵感卡片在审按钮常规状态外观与原生质感统一（2026-11-03）

- 解决常规状态下灵感卡片“在审”按钮外观发虚问题：
  - 根因消除：彻底移除常规状态（未在审）下硬编码的灰泥色实心背景（NeutralBackground = Brush(64, 68, 74)）与暗淡灰白文字（NeutralForeground = Brush(220, 224, 230)），避免暗色卡片上产生边缘模糊、对比度低下及覆盖系统 VisualState 交互反馈的视觉缺陷；
  - 视图双态化解耦：在 InspirationPage.xaml 中将“在审”按钮解耦为常规状态（未在审）与高亮状态（在审中）双态按钮，通过 InspirationCardViewModel 的 ReviewingInactiveVisibility 与 ReviewingActiveVisibility 进行互斥显隐；
  - 常规未在审状态完全回归 WinUI 3 原生默认按钮样式（DefaultButtonStyle），与相邻的“复制”和“归档”按钮实现 100% 像素级质感统一（通透半透明控件背景、高对比度白色文字、1px 细微反光轮廓线及悬停/按压动态响应，天然适应浅色/深色主题）；
  - 激活在审状态保留鲜明醒目的强调蓝背景（ReviewingBorder = Brush(58, 132, 255)）与纯白文字胶囊高亮，保持强辨识度；事件处理与数据持久化逻辑完全复用。
- 自动化测试与质量门禁：
  - 新增 InspirationCardPresentationTests（2 项测试），全量 LLMGateway.Tests 2292/2292 测试全部通过；
  - 完整解决方案 Release 构建 0 错误（仅既有 WMC1506）；`eng/Validate-Project.ps1` 校验通过 0.67.17 / 0.67.17.0。测试使用模拟数据，未调用真实模型上游或修改用户真实数据库与配置。
- x64 安装器 rtifacts/LLMGateway-Setup-0.67.17-x64.exe：66,659,477 字节，SHA-256 42D01390C8D4A82814D006A549B7BEF932C68AFF2DB42378EA1E054789801C5C；ARM64 rtifacts/LLMGateway-Setup-0.67.17-arm64.exe：61,885,930 字节，SHA-256 32ED43F5C719815DFB39103A63601CB88B2ADB717A999B1F0CCBDC2E81AFE6C4。两份 FileVersion 均为 0.67.17.0，通过自包含运行时、XBF/PRI、资源和 PE 架构门禁，仅构建、未安装或运行。清单位于 rtifacts/LLMGateway-Setup-0.67.17-SHA256SUMS.txt。
## 0.67.16 侧边栏 Antigravity 供应商额度参考移除组内模型文字（2026-11-03）

- 侧边栏成本视图 Antigravity 额度参考卡片精简：
  - 移除侧边栏成本页 Antigravity 供应商额度参考中的“组内模型：...”文字行，消除紧凑侧栏中不必要的垂直堆叠，使额度圆环紧随模型组标题呈现；
  - 在通用视图组件 `OAuthQuotaReferenceView` 中引入 `ShowGroupDescription` 属性与 `Apply(..., bool? showGroupDescription = null)` 机制，默认保持 `true`；
  - 在侧边栏宿主卡片 `SidebarCostQuotaCard` 中将 `ShowGroupDescription` 设为 `false`，实现侧边栏隐藏而主程序供应商设置页（`MainPage`）保留完整模型组成员信息的解耦设计。
- 自动化测试与质量门禁：
  - 全量 LLMGateway.Tests 2290/2290 测试全部通过；
  - 完整解决方案 Release 构建 0 错误（仅既有 WMC1506）；`eng/Validate-Project.ps1` 校验通过 0.67.16 / 0.67.16.0。测试使用模拟数据，未调用真实模型上游或修改用户配置与数据库。
- x64 安装器 `artifacts/LLMGateway-Setup-0.67.16-x64.exe`：66,688,753 字节，SHA-256 `A95522C0B9DA329BC41D146959E7801D0AF18DEAB55B87BA6D63908688179F76`；ARM64 `artifacts/LLMGateway-Setup-0.67.16-arm64.exe`：61,875,820 字节，SHA-256 `2329CE0EDCE3ECDED8D4FBAC559FC32883281D5870D4B47C6118F8E8D98FB985`。两份 FileVersion 均为 0.67.16.0，通过自包含运行时、XBF/PRI、资源和 PE 架构门禁，仅构建、未安装或运行。清单位于 `artifacts/LLMGateway-Setup-0.67.16-SHA256SUMS.txt`。

## 0.67.15（明文代理消息跨路由重放修复）

- 明文 agent_message 不再登记或匹配原生来源身份，避免相同消息 ID 跨第一方模型时误报 native_item_source_mismatch；继续验证消息格式。
- 响应输出中的明文代理消息复用现有便携文本转换，保留正文和收发者标注；密文仍由原有 blocker 拒绝跨路由重放。
- 保留密文代理消息、原生工具、reasoning 和认证分区的现有来源保护；无需配置或数据库迁移。
- 新增 93 项历史中 input[23] 明文消息的请求/响应来源及 previous_response_id 回归覆盖。全量 Release 测试 2290/2290 通过；完整解决方案 Release 构建 0 错误（既有 WMC1506 与 3 条 CS8602）；版本门禁通过 0.67.15 / 0.67.15.0。未调用真实模型、未修改用户数据库或部署应用。


## 0.67.14 外置侧边栏尺寸与位置设置整合至主窗口设置页（2026-11-02）

- 侧边栏弹出菜单精简化与解耦：
  - 移除侧边栏右上角项目弹出菜单（`ProjectPickerPopup`）中临时放置的“调整侧边栏尺寸”按钮，消除了与“打开主窗口”按钮在缺省 `Grid.Row` 时引起的物理重叠与视觉遮挡，恢复侧边栏菜单纯粹的项目管理与主窗口导航体验；
  - 在 `InspirationWindow.xaml.cs` 中保留并提炼公共接口 `ApplyCustomDimensionsAsync(int widthDip, int heightDip)`，由外部通过应用层统一调度，解耦界面交互与窗口行为。
- 主窗口设置页新增外置侧边栏尺寸与位置配置：
  - 在主程序“设置”->“窗口与启动”卡片内新增“外置侧边栏尺寸与位置记忆”专属分区；
  - 提供一键应用快捷预设（紧凑 380×600、标准 520×760、扩展 680×820）以及宽度/高度精确数值微调框（`NumberBox`，按 DPI 缩放换算物理像素）；
  - 通过 `App.xaml.cs` 中的 `TryResizeInspirationWindowAsync` 与 SQLite `Inspiration.WindowBounds` 联动，实现已打开的侧边栏窗口实时无缝平滑重置尺寸，并同步持久化；未打开时下一次启动直接继承生效。
- 自动化测试与质量门禁：
  - 全量 LLMGateway.Tests 2286/2286 测试全部通过；
  - 完整解决方案 Release 构建 0 错误（仅既有 WMC1506）；`eng/Validate-Project.ps1` 校验通过 0.67.14 / 0.67.14.0。测试使用模拟数据，未调用真实模型上游或修改用户配置与数据库。
- x64 安装器 `artifacts/LLMGateway-Setup-0.67.14-x64.exe`：66,693,665 字节，SHA-256 `A6C4F1FC58C6355CEFBE4D6E7B9BFF5524BFCA42C8779883C802738E847392D4`；ARM64 `artifacts/LLMGateway-Setup-0.67.14-arm64.exe`：61,878,918 字节，SHA-256 `4C1387DC7BC392BA8A646588AFCFD23AFEE254A01B34EC4DFF630F9249514E04`。两份 FileVersion 均为 0.67.14.0，通过自包含运行时、XBF/PRI、资源和 PE 架构门禁，仅构建、未安装或运行。清单位于 `artifacts/LLMGateway-Setup-0.67.14-SHA256SUMS.txt`。
## 0.67.13 灵感归档时间倒序、侧边栏尺寸与位置记忆及自定义、OAuth 刷新相对时间（2026-11-02）

- 灵感归档页面排序：
  - 在 `InspirationCardSortPolicy` 中新增 `SortArchived`，将已归档灵感卡片依据 `ArchivedAtUtc ?? CreatedAtUtc` 进行降序排列（若归档时间一致则回退至 `CreatedAtUtc` 降序和 `Id` 序），确保最新归档项呈现在归档列表最上方，最早归档项位于最下方；
  - `InspirationPage.xaml.cs` 中 `_archivedCards` 的数据同步无缝切换为 `SortArchived`，保持与未归档活跃灵感卡片各自独立的排序职责与状态呈现。
- 侧边栏尺寸与位置记忆及自定义尺寸支持：
  - 自动记忆增强：在 `InspirationWindow.xaml.cs` 中引入 500ms 延迟的 `_boundsDebounceTimer` 防抖计时器，监听 `AppWindow.Changed`（位置或尺寸变更）事件，平滑落库至 `Inspiration.WindowBounds`，使运行时任意调整后的窗口位置与尺寸均能可靠记忆，不再仅依赖窗体关闭时持久化；
  - 支持用户显式自定义尺寸：在侧边栏右上角菜单中新增“调整侧边栏尺寸”选项（`CustomizeWindowSizeButton_Click`），提供带输入验证的宽度与高度微调输入框（`NumberBox`，支持 DPI Scale 自适应）以及紧凑 (380×600)、标准 (520×760)、扩展 (680×820) 快捷预设，点击应用后实时重设窗口大小并保存配置。
- OAuth 供应商刷新时间相对时间显示：
  - 在 `ProviderQuotaText` 中实现健壮的时间差相对格式化算法 `RelativeTime` 与 `UpdatedAtRelative`（包含刚刚、xx秒前、xx分钟前、xx小时前、xx天前以及超过30天后回退至 yyyy-MM-dd 日期）；
  - 在主程序 OAuth 供应商详情页（`MainPage.xaml` 与 `MainPage.xaml.cs`）以及侧边栏额度卡片（`OAuthQuotaReferenceView.xaml.cs`）中将具体日期时间显示升级为“（更新于 xx前）”，同时在标题 TextBlock 上悬停展示完整绝对时间 ToolTip，且随激活状态下的时钟与刷新计时器周期自然流转。
- 自动化测试与质量门禁：
  - 新增归档时间倒序单元测试 `Card_sort_archived_orders_by_newest_archived_timestamp` 与相对时间跨度全覆盖测试 `Relative_time_formats_various_ranges_accurately`，全量 LLMGateway.Tests 2286/2286 测试全部通过；
  - 完整 Release 构建 0 错误（仅既有 WMC1506）；`eng/Validate-Project.ps1` 校验通过 0.67.13 / 0.67.13.0。测试使用模拟数据，未调用真实模型上游或修改用户配置与数据库。
- x64 安装器 `artifacts/LLMGateway-Setup-0.67.13-x64.exe`：66,702,128 字节，SHA-256 `D73DEC0AEFCE155BE4DBCA050DF535EA4CEB2EDA98BEAC34BCA9F60F3FF2B724`；ARM64 `artifacts/LLMGateway-Setup-0.67.13-arm64.exe`：61,896,758 字节，SHA-256 `6263215875A17D45C6BC1124564A7BCE377DD972438BE75661A83ADA43D4BCB3`。两份 FileVersion 均为 0.67.13.0，通过自包含运行时、XBF/PRI、资源和 PE 架构门禁，仅构建、未安装或运行。清单位于 `artifacts/LLMGateway-Setup-0.67.13-SHA256SUMS.txt`。
## 0.67.12 网关开机自启动支持静默到托盘运行（2026-11-01）

- 新增开机自启动静默运行功能选项：
  - 核心逻辑抽象与参数支持：新增 `AutoStartManager`（位于 `src/LLMGateway.App/AutoStartManager.cs`），集中处理 Windows 开机自启动注册表项读写格式化及命令行参数判断；支持在写入 HKCU Run 键时附加 `--silent` 参数（格式形如 `"LLMGateway.exe" --silent`），并兼容 `-silent` 与 `/silent` 大小写不敏感识别；
  - 启动生命周期管理：在 `App.xaml.cs` 中，启动时若检测到入参包含静默标志，不主动调用 `_window.Activate()` 抢焦弹窗，而是完成窗口基础设施、托盘图标（`CreateTrayIcon`）及内嵌网关服务（`StartGatewayAsync`）初始化后直接调度 `HideToTray()`，使程序安静常驻在 Windows 系统托盘；若用户后续手动双击应用、第二实例拉起或双击托盘图标，均平滑唤醒并前台呈现主窗口；
  - 视图配置与联动体验：在主页“设置”->“窗口与启动”卡片中，在“开机自动启动”下方新增子选项“开机时静默启动到托盘”（`AutoStartSilentSwitch`）；未开启自启动时该开关禁用；开启自启动时支持独立勾选，配置持久化至 SQLite `app_settings` 表中的 `AutoStartSilent` 项，并与注册表 Run 键实时联动。
- 自动化测试与质量门禁：
  - 新增 `AutoStartManagerTests`（13 项测试），覆盖参数解析、命令行格式化及各种边界情况；
  - 全量 LLMGateway.Tests 2274/2274 测试全部通过；
  - 完整解决方案 Release 构建 0 错误（仅既有 WMC1506）；`eng/Validate-Project.ps1` 校验通过 0.67.12 / 0.67.12.0。测试使用模拟数据，未调用真实模型上游或修改用户真实数据库与配置。
- x64 安装器 `artifacts/LLMGateway-Setup-0.67.12-x64.exe`：66,654,387 字节，SHA-256 `EEC2A6615BDA1162B8B703BB5DF4FABF9FD0FB3ACF89659EB44DDF7CB137AEB2`；ARM64 `artifacts/LLMGateway-Setup-0.67.12-arm64.exe`：61,869,488 字节，SHA-256 `78AF5BC27C79E5D48F0ADA208E45879501A59C72A9559C1BD2EB3E9C2E6F2F61`。两份 FileVersion 均为 0.67.12.0，通过自包含运行时、XBF/PRI、资源和 PE 架构门禁，仅构建、未安装或运行。清单位于 `artifacts/LLMGateway-Setup-0.67.12-SHA256SUMS.txt`。

## 0.67.11 灵感合并后对应灵感自动进入在审状态（2026-11-01）

- 优化灵感合并流程：当用户勾选多条灵感并在需求合并视图中由模型成功生成合并后的需求提示词后，自动将被合并的目标灵感置为“在审”（IsReviewing = true）状态并静默刷新列表：
  - 核心接口扩展：在 `IInspirationRepository` 和 `SqliteInspirationRepository` 中新增高效、原子的批量状态更新方法 `SetReviewingBatchAsync(workspaceId, ids, isReviewing)`，通过单次数据库写操作批量流式更新指定未归档记录的 `IsReviewing` 与 `UpdatedAtUtc`，并保证操作幂等性（已有在审状态项与归档项安全跳过）；
  - 视图协同与状态呈现：在 `InspirationPage.xaml.cs` 的 `GenerateMergePromptAsync` 成功产出合并 Markdown 后，自动执行批量标记并重新加载灵感列表；当用户返回主视图时，被合并灵感将依照 `InspirationCardSortPolicy` 立即自动置顶并渲染在审高亮边框与徽标，右下角状态栏亦补充“对应灵感已进入在审状态”明确反馈；
  - 容错保护：标记在审过程采用非侵入式包裹，数据库状态同步异常不会阻断合并提示词的展示与复制操作。
- 自动化测试与质量门禁：
  - 定向单元测试与全量 LLMGateway.Tests 2261/2261 全量测试通过；
  - 完整解决方案 Release 构建 0 错误（仅既有 WMC1506）；`eng/Validate-Project.ps1` 校验通过 0.67.11 / 0.67.11.0。测试使用模拟数据，未调用真实模型上游或修改用户配置与数据库。
- x64 安装器 `artifacts/LLMGateway-Setup-0.67.11-x64.exe`：66,655,139 字节，SHA-256 `F27D1486518A76A522E8AEF9F418F1C73741E3CC1201457643B90B38FC025528`；ARM64 `artifacts/LLMGateway-Setup-0.67.11-arm64.exe`：61,877,372 字节，SHA-256 `34E36CF5BED1B460D1439A88EC85EF44CD517E46EC06D5678699C39730744D86`。两份 FileVersion 均为 0.67.11.0，通过自包含运行时、XBF/PRI、资源和 PE 架构门禁，仅构建、未安装或运行。清单位于 `artifacts/LLMGateway-Setup-0.67.11-SHA256SUMS.txt`。

## 0.67.10 侧边栏灵感页顶端卡片刷新与重置滚动视口优化（2026-11-01）

- 修复侧边栏灵感主视图与归档视图在内容加载或刷新后，顶端显示的卡片被 WinUI 3 原生滚动锚定推进导致视觉首项错位为第二张卡片的问题：
  - 新增 EnsureListViewScrollToTop 视口智能复位保障机制；在列表数据源同步完成时，若用户位于顶端浏览区（视口垂直偏移量小于 36 像素）或触发了显式重置标志，自动调度至低优先级渲染队列并平滑复位 ScrollViewer.ChangeView 与 ListView.ScrollIntoView 到第 0 项卡片；
  - 在灵感新建保存（SaveCurrentAsync）、切换工作区（SwitchWorkspaceAsync）、从编辑器返回（ReturnFromEditorAsync）及从归档返回列表（NavigateToPrimaryPageAsync）等显式用户操作时，主动标记 _shouldScrollToTopAfterLoad，确保新增或切入的主视图顶端卡片始终完整展现在列表最顶部。
- 自动化测试与质量门禁：
  - 定向单元测试与全量 LLMGateway.Tests 2260/2260 测试全部通过；
  - 完整解决方案 Release 构建 0 错误（仅既有 WMC1506）；`eng/Validate-Project.ps1` 校验通过 0.67.10 / 0.67.10.0。测试使用模拟数据，未调用真实模型上游或修改用户真实数据库与配置。
- x64 安装器 rtifacts/LLMGateway-Setup-0.67.10-x64.exe：66,660,865 字节，SHA-256 3B4C51FC8FB642B01716B78E180506804FA384168081718B7EB0776954131135；ARM64 rtifacts/LLMGateway-Setup-0.67.10-arm64.exe：61,870,961 字节，SHA-256 E1AE0F97D2808EB655CBAEA7373276F9B3EC085CEF0151B795D632E7E87C3DF5。两份 FileVersion 均为 0.67.10.0，通过自包含运行时、XBF/PRI、资源和 PE 架构门禁，仅构建、未安装或运行。清单位于 rtifacts/LLMGateway-Setup-0.67.10-SHA256SUMS.txt。

## 0.67.9（Codex连接子代理模型选择器与模型上下文分类分档优化）

- 分类优化连接页面中关于 Codex 子代理模型选择器和模型上下文的设定：
  1. 未连接 Codex 时（原生离线模式）：
     - 子代理模型选择器仅允许选择第一方模型（或跟随主代理），配置直接写入 Codex 原生 `config.toml` 的 `[agents].default_subagent_model`，确保脱离网关时 Codex 子代理依然能独立正常运行；
     - 独立提供原生子代理思考强度下拉选择控件（`default_subagent_reasoning_effort`）；
     - 模型上下文编辑弃用数值输入框，改用标准化下拉选择菜单，按 256k, 272k, 300k, 400k, 512k, 1024k 六档分档，未连接时直接写入 `model_context_window`，其作用范围由 Codex 原生机制同时覆盖主代理和子代理模型。
  2. 网关连接 Codex 时（网关接管模式）：
     - 子代理模型选择器允许使用网关向下游暴露的所有模型（包括网关暴露直连、竞争池、第一方以及跟随主代理）；
     - 统一上下文长度编辑同样使用 256k, 272k, 300k, 400k, 512k, 1024k 下拉菜单分档；当开启统一上下文长度时，网关在模型目录中向 Codex 声明的所有主代理与子代理模型均统一应用该档位；当未开启统一上下文长度时，主代理和子代理模型按照网关内各模型配置标记的上下文长度分别向 Codex 声明。
- 架构与持久化：
  - 更新 `ModelContextWindowTiers` 与 `CodexContextWindowSettings`，收敛标准分档为 `256k, 272k, 300k, 400k, 512k, 1024k`，默认档位更新为 400k，同时对历史/自定义非标准上下文保留弹性显示兼容；
  - 在 `CodexSubagentOptions`、`CodexSubagentTarget` 及 restore 元数据中持久化 `NativeReasoningEffort` 与 `NativeModelSlug`，实现离线配置直接写入与接管状态下的完整状态保留与恢复。
- 自动化测试与质量门禁：
  - 定向单元测试与全量 LLMGateway.Tests 2260/2260 全量测试通过；
  - CodexConnectionSmoke 61/61、CodexSubagentSmoke 38/38 自动化 WinUI UI 烟雾测试全部通过，8 张响应式与多主题真机视觉截图无裁剪、无重叠；
  - 完整解决方案 Release 构建 0 错误（仅既有 WMC1506）；`eng/Validate-Project.ps1` 校验通过 0.67.9 / 0.67.9.0。测试使用合成输入与模拟数据，未调用真实模型上游或修改用户配置、数据库。
- x64 安装器 `artifacts/LLMGateway-Setup-0.67.9-x64.exe`：66,648,183 字节，SHA-256 `EE72EC6CDCE2D4D2E919B1BA21E6601AB128CB7E8E7EE97D3B5EA4448B83A003`；ARM64 `artifacts/LLMGateway-Setup-0.67.9-arm64.exe`：61,835,726 字节，SHA-256 `BEA8AC538C71A46D17466744779E30BBF3B02B9D3BC33456FD45D08CE2CD7074`。两份 FileVersion 均为 0.67.9.0，通过自包含运行时、XBF/PRI、资源和 PE 架构门禁，仅构建、未安装或运行。清单位于 `artifacts/LLMGateway-Setup-0.67.9-SHA256SUMS.txt`。

## 0.67.8 子代理模型选择双下拉框与展示名称简化（2026-11-01）

- 简化连接页面中子代理模型选择下拉菜单列表项模型名称重复啰唆的问题，统一按“供应商/模型名称”格式展示（第一方模型展示为 `OpenAI/{DisplayName}`，普通直连为 `{Provider.Name}/{Model.DisplayName}`，暴露直连为 `{Provider.Name}/{Row.DisplayName}`，暴露竞争池为 `竞争池/{Row.DisplayName}`，消除 `Flash (Flash)` 或 `GPT-6.1-Sol (OpenAI 账号/GPT-6.1-Sol)` 等冗余括号重复）。
- 拆分子代理模型选择控件为两个独立下拉框：
  1. `CodexNativeSubagentModelComboBox`（Codex 原生子代理设置），仅允许选择第一方模型或跟随主代理模型，对应未连接时的离线原生配置与断开恢复基准；
  2. `CodexSubagentModelComboBox`（网关连接Codex后子代理），提供网关连接后应用的子代理模型配置（包含网关暴露模型、直连模型、竞争池与跟随主代理）。
- 在 `CodexSubagentOptions`、`CodexSubagentTarget` 与 restore 元数据中持久化 `NativeModelSlug`，实现连接与断开/恢复时双向平滑保留原生子代理偏好。
- 在 `CodexIntegrationManager` 文件原子替换中加入短暂文件占用退避重试，提升 Windows 防病毒/索引服务干扰下的保存鲁棒性。
- 定向单元测试 4/4；Release 全量 2258/2258；CodexSubagentSmoke UI 烟雾测试 38/38 全部通过；完整解决方案 Release build 0 错误，仅既有 WMC1506；`eng/Validate-Project.ps1` 通过 0.67.8 / 0.67.8.0。测试只使用合成输入与模拟数据，未调用真实模型上游或修改用户配置、数据库。
- x64 安装器：`artifacts/LLMGateway-Setup-0.67.8-x64.exe`，66,661,754 字节，SHA-256 `CCE4FC13398F5088CB49343EA145AE50706268EF9BE904C95E1C1326525B1F9A`。ARM64：`artifacts/LLMGateway-Setup-0.67.8-arm64.exe`，61,853,146 字节，SHA-256 `3A9F90137D961FAB1099991B630EFA62FCCD7D94E42A56A83534475EE2D20CC2`。FileVersion 均为 0.67.8.0，通过自包含运行时、XBF/PRI、资源和 PE 架构门禁；仅构建，未安装或运行。清单为 `artifacts/LLMGateway-Setup-0.67.8-SHA256SUMS.txt`。

## 0.67.7 第一方密文代理消息重放（2026-11-01）

- 修正第一方 Responses 混合历史重建中，工具 reasoning 需要恢复时把同一请求的密文 `agent_message` 一起判为不可移植并返回 409 的问题。仅当现有原生路由资格成立且原生项来源验证通过，才将当前请求中的完整密文代理消息按语义输入位置附加到上游副本。
- 密文不进入便携快照或语义 replay entry；entry 继续携带不可移植 blocker，`IsPortable=false`。工具 reasoning 继续使用现有 reasoning 附件、成功响应 `output` 中的工具调用来源和完整工具轮次校验。已知异路由原生项、缺失/过期历史、跨路由 blocker、第三方或竞争池密文仍拒绝。预先扫描原生项身份，防止 reasoning 恢复提前退出时漏过来源冲突检查。
- 诊断只增加 `replay.native_agent_message_count` 计数，不记录正文、密文或参数。无数据库、API、配置迁移。
- 追溯码 `GW-9467d29bc81449a2bfbd550adef205bd` 对应网关 0.67.4 直接 CodexOAuth / gpt-6.1-sol，87 项输入中有 4 条 `agent_message` 和 1 个加密内容块；在 `replay_prepare` 的 `input[86].type` 返回 409，未发送上游。现场没有保存具体 reasoning 内容和 replay 缓存状态，故不能断言单一触发分支。
- 定向 Responses replay 测试 16/16；Release 全量 2256/2256；完整解决方案 Release build 0 错误，仅既有 WMC1506；`eng/Validate-Project.ps1` 通过 0.67.7 / 0.67.7.0。测试只使用合成输入和内存 replay store，未调用真实模型上游或修改用户配置、数据库。
- 源码修复提交为 `efe0236`（`fix(codex): preserve encrypted agent messages on native replay (0.67.7)`）。
- x64 安装器：`artifacts/LLMGateway-Setup-0.67.7-x64.exe`，66,648,717 字节，SHA-256 `3387E824E2EF151400F4EA884C9EB1000DCCDF841FB64512EC5BDA2E97823218`。ARM64：`artifacts/LLMGateway-Setup-0.67.7-arm64.exe`，61,866,839 字节，SHA-256 `282B8C64FD181622E5A9D0EC53A061FAE82829B0B5027666FDCD735E508DDEBC`。FileVersion 均为 0.67.7.0，通过自包含运行时、XBF/PRI、资源和 PE 架构门禁；仅构建，未安装或运行。清单为 `artifacts/LLMGateway-Setup-0.67.7-SHA256SUMS.txt`。
- 0.67.7 已推送到 `origin/main` 且双架构产物已核验后，将 0.67.5 x64（66,630,852 字节，SHA-256 `55C71184101CFDC88D9EA23D2CAFBC24B9BC052CB1340F5DA2802A11D61D5FA6`）与 ARM64（61,869,765 字节，SHA-256 `7F2314FC26C9E011A60FD5C79FCD0B2DE98380B27F5326AE6A4C9F89DB05DC26`）安装器移入回收站。当前只保留 0.67.6 与 0.67.7 双架构 EXE；旧 SHA-256 清单继续保留。

## 0.67.6 Responses 工具调用来源校验（2026-11-01）

- 修正 Responses 累计历史的来源误归属：工具调用来源只从成功完成上游响应的 `output` 提取，不能由请求中的历史 `input` 建立。函数与自定义工具调用来源单独保存在 replay entry sidecar；历史折叠时继承并计入容量限制，压缩重置后的新 entry 不继承旧来源。
- 已知其他路由实际生成的相同工具调用仍阻止不安全的第一方 reasoning 恢复；缓存没有来源冲突且请求本身含完整工具轮次时，保留已有重启后自包含恢复。没有数据库、API 或用户配置迁移。
- 追溯码 `GW-67b39da7d2554e0b808093456f0b21ee` 的现场记录证明 0.67.4 请求在 `replay_prepare` 返回 409 且未发送上游，输入有 10 对自定义工具和 4 对函数调用，但没有记录具体拒绝分支。因此这次修复针对代码中确认的来源误归属缺陷；不能单凭现场诊断断定它是该次请求的唯一触发分支。
- 定向 Responses replay 测试 40/40；Release 全量 2254/2254；完整解决方案 Release build 0 错误，仅既有 WMC1506；版本门禁通过 0.67.6 / 0.67.6.0。测试使用模拟响应和内存 replay store，未调用真实上游或修改用户配置、数据库。
- x64 安装器：`artifacts/LLMGateway-Setup-0.67.6-x64.exe`，66,633,557 字节，SHA-256 `4BC2CA8BD8FF471BE93D8583937E5AC542B04DF75C25A0C1C9A56582186C7342`。ARM64：`artifacts/LLMGateway-Setup-0.67.6-arm64.exe`，61,860,165 字节，SHA-256 `1164E0C65FA60B0FDCB48D55E4446E5C3AAAA857019A5FF065EEB7E177EF6096`。FileVersion 均为 0.67.6.0，通过运行时、XBF/PRI、资源和 PE 架构门禁；仅构建，未安装或运行。清单为 `artifacts/LLMGateway-Setup-0.67.6-SHA256SUMS.txt`。
- 源码提交 `d823caa` 已 fast-forward 集成并推送到 `origin/main`。推送后核对并将 `LLMGateway-Setup-0.67.4-x64.exe`（66,638,201 字节，SHA-256 `3518535D9AD745AE97942A65F139CE3AF2B2D68C4987574A2E85AD872ED5E9C5`）与 `LLMGateway-Setup-0.67.4-arm64.exe`（61,842,283 字节，SHA-256 `5E26B69FEDDFFC66BE819A8D5AD8B675D26329BF8BB4807AB5F601AC995AD188`）移入回收站。当前 artifacts 保留 0.67.5 与 0.67.6 双架构安装器；旧校验清单和构建日志保留。

## 0.67.5 长检查点容量与安全重放（2026-11-01）

- `lgw2` 与模型摘要保留 128 KiB UTF-8 JSON 上限；合并生成的 `lgw3` 使用 1 MiB 上限。编码、解码、重放 marker 提取与下一轮合并按前缀版本执行对应预算。
- JSON encoder 对 Unicode 使用安全 allowlist，减少 CJK 转义造成的无谓体积；JSON 特殊字符仍按编码规则转义。
- 超限时不裁剪检查点，直连与竞争池统一返回 `compaction_checkpoint_too_large`；诊断字段只包含失败阶段、总字节数和事实数组的条数/字节数。
- recent context 根据每条内容最后出现的位置排序去重后再保留最近 16 条。
- 验证：定向回归 96/96，Release 全量 2252/2252；完整解决方案 Release build 0 错误，仅既有 WMC1506；`eng/Validate-Project.ps1` 通过 0.67.5 / 0.67.5.0。测试使用模拟上游和临时数据，未调用真实模型上游、未修改用户配置或数据库。
- x64 安装器：`artifacts/LLMGateway-Setup-0.67.5-x64.exe`，66,630,852 字节，SHA-256 `55C71184101CFDC88D9EA23D2CAFBC24B9BC052CB1340F5DA2802A11D61D5FA6`。ARM64：`artifacts/LLMGateway-Setup-0.67.5-arm64.exe`，61,869,765 字节，SHA-256 `7F2314FC26C9E011A60FD5C79FCD0B2DE98380B27F5326AE6A4C9F89DB05DC26`。FileVersion 均为 0.67.5.0，通过自包含运行时、XBF/PRI、资源和 PE 架构门禁，仅构建，未安装或运行。
- SHA-256 清单：`artifacts/LLMGateway-Setup-0.67.5-SHA256SUMS.txt`。双架构安装器已复制到主目录 artifacts。
- 源码提交 `1211f43` 已 fast-forward 合入 main。main 集成复验 Release 全量 2252/2252、完整解决方案 build 0 错误（仅既有 WMC1506）、版本门禁通过；SHA256SUMS 与两份主目录安装器再次核验一致。
- 0.67.5 已推送至 `origin/main`，远端指针核验一致。确认推送后将 `artifacts/LLMGateway-Setup-0.67.3-x64.exe`（66,603,685 字节，SHA-256 `C04ACFA3F67E1FE4DC0F9CE29196EA8E24EA6A0773D857CA56959AAF92C03FA4`）与 `artifacts/LLMGateway-Setup-0.67.3-arm64.exe`（61,851,802 字节，SHA-256 `063C475F42F4F800034657740E08A2C08D031F1FF4BAFBCE1CC1217B9AE0B3DA`）移入回收站。当前只保留 0.67.4 与 0.67.5 双架构 EXE；历史 0.67.3 SHA-256 文本清单保留。

## 0.67.4 长摘要、检查点续聊与额度错误诊断（2026-10-31）

- 检查点不再另设单条事实 4096 字符限制；模型结构化事实、合并后的原文、legacy_summary 与 lgw2/lgw3 重放统一保留整份 JSON 128 KiB UTF-8 上限，角色和状态仍最多 32 字符且不代表授权或真实执行。此次取代 0.67.3 的逐条文本上限，解决长纯文字摘要注入单条事实时仍被拒绝的问题。
- 长 lgw3 成功压缩响应可被 replay store 识别并保存；下一轮展开其上下文，合成 ID 不允许上游原生续接。
- CommandCode 请求头前缺少更深证据的 SecureConnectionError 可恢复一次，明确认证/协议失败仍拒绝，原有瞬时 socket 规则与总发送预算保留，证书校验照常执行。
- Codex 额度保护提供结构化错误码与脱敏诊断，保留409、阈值和拦截行为。GW-3a1b... 的特征高度吻合此本地分支，但事故记录没有保存当时的配额快照，不能断言精确阈值或额度。
- 开发在 codex/compact-recovery-final-0674；保留原有脏工作树 work-temp/checkpoint-tls-recovery-0674，不将其未提交状态覆盖或提交。最终验证、集成与安装器结果见本版交付记录。
- 隔离Release全量2243/2243；完整解决方案构建0错误，仅既有WMC1506；0.67.4 / 0.67.4.0版本门禁通过。长文本/续聊/TLS定向67/67，额度回归随全量通过。

- `d3bce9e` 已快进合入main；主目录复验Release2243/2243、完整解决方案构建0错误和0.67.4 / 0.67.4.0版本门禁通过。构建仅有既有WMC1506，测试编译仍有3条既有CS8602。

- 双架构自包含安装器均通过版本、运行时、XBF/PRI、资源和PE架构门禁，FileVersion为0.67.4.0；仅构建，未安装或运行。
- x64：artifacts/LLMGateway-Setup-0.67.4-x64.exe，66638201字节，SHA-256 `3518535D9AD745AE97942A65F139CE3AF2B2D68C4987574A2E85AD872ED5E9C5`。
- arm64：artifacts/LLMGateway-Setup-0.67.4-arm64.exe，61842283字节，SHA-256 `5E26B69FEDDFFC66BE819A8D5AD8B675D26329BF8BB4807AB5F601AC995AD188`。
- 哈希清单：artifacts/LLMGateway-Setup-0.67.4-SHA256SUMS.txt；上一版本保留0.67.3。x64构建的一个分析器临时目录因文件占用未自动清理，已保留；不影响安装器验证。

## 0.67.3 长任务续压与 TLS 恢复修复（2026-10-31）

- 修复已持久化长用户原文在下一轮远程压缩时重新触发 4 KiB 单条事实限制的问题：模型摘要的 `lgw2` 仍严格限制每条事实 4096 字符；只有受控合并路径生成的 `lgw3` 允许 `user/verbatim` 长原文在整份 128 KiB 上限内保存，本轮模型自行报告的超长事实仍拒绝。最近四条 wire 用户消息继续逐字保存，V3 replay 文本不会重新计作真实用户原文。
- CommandCode 请求头返回前的瞬时 TLS 握手套接字重置、超时、网络重置或 TryAgain 可沿用总发送预算补发一次；证书或认证失败、取消、已取得 HTTP 状态及返回头后的正文失败不重试。
- 定向回归 57/57；main Release 全量 2238/2238，完整构建 0 错误，版本门禁通过 0.67.3 / 0.67.3.0。两个现场追溯码对应 `SecureConnectionError` 与上游成功后的本地检查点拒绝，测试仅使用模拟传输和临时数据。
- x64 / ARM64 自包含安装器均通过版本、自包含运行时、XBF/PRI、资源与 PE 架构门禁，FileVersion 均为 0.67.3.0；仅构建，未安装或运行。x64 SHA-256 `C04ACFA3F67E1FE4DC0F9CE29196EA8E24EA6A0773D857CA56959AAF92C03FA4`，ARM64 `063C475F42F4F800034657740E08A2C08D031F1FF4BAFBCE1CC1217B9AE0B3DA`。

## 0.67.2 长任务检查点事实数量限制修复（2026-10-31）

- 修复远程压缩合并检查点每类事实超过 64 条时返回 502 的问题：移除每数组条数硬上限，保留单条 4096 字符、来源/状态 32 字符和整份 JSON 128 KiB 上限；模型摘要与 replay marker 解析前也检查 UTF-8 字节上限。
- 定向回归 33/33，Release 全量 2229/2229；完整解决方案 Release 构建 0 错误，仅既有 WMC1506。版本门禁通过 0.67.2 / 0.67.2.0。
- x64 自包含安装器 66618237 字节，SHA-256 6C03472910B72C4912D8D396FFB825EE6F4569802C7E36E457AAEA1EBBA2C3B0；ARM64 为 61846007 字节，SHA-256 84FD350D848C49198D259A041D0A92D11DF7ACDC611D96F9F740491C1D186806。哈希清单 artifacts/LLMGateway-Setup-0.67.2-SHA256SUMS.txt。安装器仅构建，未安装或运行，未调用真实模型上游。

## 0.67.1 OpenCode Go free 请求头（2026-10-30）

- 源码 58f5af5 已快进合入 main；只对 Go 的 -free 上游模型或 big-pickle 使用兼容 UA 与稳定 ses_ 标识。会话映射按供应商/端点隔离，不缓存认证或重放状态；未按凭据分区，轮换密钥保留亲和性。内存 10000 条、闲置 24 小时过期，重启后重建。
- 隔离与 main Release 全量均 2227/2227；完整解决方案 Release 构建零错误，仅既有 WMC1506；版本门禁通过 0.67.1 / 0.67.1.0。未调用真实模型上游或修改真实配置。
- x64 / ARM64 自包含安装器均通过版本、资源、运行库和 PE 架构门禁；仅构建未安装。x64：artifacts/LLMGateway-Setup-0.67.1-x64.exe，66640646 字节，SHA-256 17E6B8EC4FF1949B5F7CE2115E571DC5A4D890A844E86C9B3D6762DDEFE62656。
- ARM64：artifacts/LLMGateway-Setup-0.67.1-arm64.exe，61830297 字节，SHA-256 705F385AF8127ED36B9444CE4DC39F9E7536A0D0352FC4D926E30EFCBCA4C8B6。哈希清单 artifacts/LLMGateway-Setup-0.67.1-SHA256SUMS.txt。真实 free 文本、工具、流式和压缩调用待部署验收。

## 0.67.0 元宝搜索内置供应商（2026-10-30）

- 搜索中转新增 `SearchProviderKind.Yuanbao` 和 `YuanbaoSearchAdapter`，默认调用 `https://api.wsa.cloud.tencent.com/SearchPro`，使用现有加密 API Key 配置保存服务 API KEY 并通过 Bearer 鉴权。映射查询、Freshness、Site 与 `Response.Pages`；因极速版不接受 `Cnt`，结果数在本地截断并继续应用包含 / 排除域名过滤。无数据库 schema 迁移。
- 源码提交 `f10abaf`（`feat(search): add Tencent Yuanbao provider`）已从 `codex/yuanbao-search` 快进合入 `main`。
- 定向回归 3/3；main Release 全量 2202/2202；`eng/Validate-Project.ps1` 通过 0.67.0 / 0.67.0.0；完整解决方案 Release 构建 0 错误，仅既有 WMC1506，测试仍有 3 条既有 CS8602。测试使用模拟响应，未使用真实元宝密钥或调用真实上游。
- x64 与 ARM64 自包含安装器通过版本、XBF/PRI、资源、运行时和 PE 架构校验，FileVersion 均为 0.67.0.0；仅构建，未安装或运行。
- x64：`artifacts/LLMGateway-Setup-0.67.0-x64.exe`，66659506 字节，SHA-256 `423567413CD5722F80DCC03E50AF942ADB0E9ED1EC634630297282669FE323ED`。
- ARM64：`artifacts/LLMGateway-Setup-0.67.0-arm64.exe`，61854554 字节，SHA-256 `F4E970767587F93ADBA8F21168802BEF4B3D02257562B23412008941F5AEE782`。
- 哈希清单：`artifacts/LLMGateway-Setup-0.67.0-SHA256SUMS.txt`。真实元宝 API 连通性仍待使用配置好的密钥部署验收。

## 0.66.0 长任务便携上下文检查点（2026-10-30）

- `lgw2` 分层记录约束、决策、完成/待办、证据与近期原文，继续读取 `lgw1`。多轮合并保留来源标注；标注不证明用户授权或实际执行。近期上下文为16条滚动窗口；其余事实数组不设固定条数上限，单事实4096字符、JSON128KiB，超限拒绝创建而非静默裁剪。0.66.0 最初实现的每类64条限制已在 0.67.2 移除。
- 统一拒绝未完成摘要；合成检查点与竞争池响应显式禁用上游原生ID续接。活动依赖组续期，完整冷链淘汰；长链可无损折叠，opaque barrier不折叠，native附件保留来源路由/认证分区。
- 输入字节数仅诊断，不等于token；仅明确不可能的实际输出预算拒绝。不自动跨供应商调用、不持久化正文；旧原生密文不可移植、重启恢复和真实上游缓存/召回质量仍有边界。
- 源码 cfc69cf / 0c764dd 已快进合入 main；隔离与 main Release 全量均为2199/2199，完整解决方案构建0错误（既有WMC1506/3条CS8602），0.66.0/0.66.0.0门禁通过。测试仅临时fixture和模拟上游，未改真实配置/数据，安装器仅生成。

- 双架构安装器仅构建，均通过版本、自包含运行时、XBF/PRI、资源与 PE 架构门禁，FileVersion 0.66.0.0；未安装或运行。
- LLMGateway-Setup-0.66.0-x64.exe：66603914 字节，SHA-256 0D580754705F9DE5F2C14C31787E0E4C9497CBD5B0D4EEFDBAB6992B1A6CD32C。
- LLMGateway-Setup-0.66.0-arm64.exe：61828397 字节，SHA-256 CF255F83BBEECD787B02ABA08D8A0FD7BAC3BA59CFD7DC0A29862F94B4BC3723。
- 哈希清单 artifacts/LLMGateway-Setup-0.66.0-SHA256SUMS.txt；上一版本保留0.65.0。真实模型召回/缓存及ARM64硬件启动仍待部署验收。

## 0.65.0 存储与性能优化（2026-10-30）

- 新安装使用程序目录 data；旧数据保持原根，离线迁移工具位于 tools/Migrate-DataDirectory.ps1，显式绝对 LLMGATEWAY_DATA_DIRECTORY 优先。双根歧义、损坏标记拒绝启动。独立显式根使用 profile mutex。
- 运行/MCP/详细请求/审计日志滚动限额，测试及打包暂存位于 artifacts；首页统计共享读取，Responses 减少复制，缓存定期过期清理及 DeepSeek 字节预算。
- 组件化 WinUI 依赖移除未用 ONNX/DirectML，保持双架构自包含与禁用裁剪。
- 隔离 Release 全量2172/2172、完整build零错误；x64独立profile主窗口/临时DB/TCP验证通过；迁移临时SQLite fixture通过。未运行安装器、迁移现场数据、调用真实模型上游或删除历史C盘目录。

- 主目录 main 集成复验：Release 全量 2172/2172、完整解决方案构建 0 错误，版本门禁通过。源码提交 605b1f5 已快进合入 main。
- 双架构自包含安装器通过版本、运行库、XBF/PRI、资源和 PE 架构门禁；FileVersion 均为 0.65.0.0，仅构建，未运行安装器。
- x64：artifacts/LLMGateway-Setup-0.65.0-x64.exe，66594550 字节，SHA-256 A4CD21473606AEAE7E2C4082E5A549F51CB0C88C8960E62603E0C346FB1A9EF4。
- arm64：artifacts/LLMGateway-Setup-0.65.0-arm64.exe，61799155 字节，SHA-256 232404B0794B4D2313C8BC17539FAEFFEC065A57A1F220671FDF4119F63F5CFF。
- 哈希清单：artifacts/LLMGateway-Setup-0.65.0-SHA256SUMS.txt。现场数据与安装保持原样；ARM64 未在对应硬件启动，同负载内存对照及真实迁移仍待部署验收。

## 0.63.7（Codex 消息 ID 兼容）

- 修复 GW-f47873358adb45f8a9e169d820cb72ce 对应第一方消息 ID 前缀错误：仅在 Codex 发送副本，将完整 message 的非空非法字符串 ID 稳定映射为 msg_ 加 SHA-256 前 32 位十六进制。合法 msg 前缀、缺失与损坏 ID、工具 call_id 和原生 opaque 项保持原有规则；system 角色与 ID 同时规范化。
- Chat 转 Responses 的新消息生成独立 msg_ ID，流式 added / delta / done / 最终 output 复用同一 ID，覆盖上游 response ID 变化及 reasoning-only fallback。
- 无数据库迁移或配置变化。诊断未保存正文，不能确定具体 item_UUID 的最初生成来源。测试使用模拟上游，原会话仍需部署验收。

- 验证：隔离分支 Release 全量 2149/2149；定向回归 87/87；完整解决方案构建 0 错误，仅既有 WMC1506；版本门禁 0.63.7 / 0.63.7.0 通过。

- 主目录集成复验：Release 全量复跑 2149/2149、完整解决方案构建 0 错误、版本门禁通过。首轮全量出现一次 SqliteUsageLedgerTests 的 SQLite 已释放对象异常，相关测试组复跑 13/13，随后全量通过。修复提交 539a134 已快进合入 main。

- 双架构自包含安装器通过版本、运行时、XBF/PRI、资源和 PE 架构门禁，FileVersion 均为 0.63.7.0，仅构建，未安装或运行。
- x64：`artifacts/LLMGateway-Setup-0.63.7-x64.exe`，82790362 字节，SHA-256 `6FE8DC29165789277FD0E8779190B2B7E7A0599B67E8625111D59044BA2143E4`。
- arm64：`artifacts/LLMGateway-Setup-0.63.7-arm64.exe`，77913252 字节，SHA-256 `83704333CF4A2D805AA6CEDACA20B1E944D1824A37BFCCD47811D71F3E09ED5A`。
- 哈希清单：`artifacts/LLMGateway-Setup-0.63.7-SHA256SUMS.txt`；上一版本为 0.63.6。

## 默认交付流程（用户常驻指令，2026-10-27）

- 每次实际完成并验证项目更新后，默认自动完成版本更新、测试与构建、Git 提交、合并到主分支 `main`、生成 x64 / ARM64 自包含安装器，以及提交和 GitHub 推送。不能以“独立分支已推送、尚未合并或打包”作为默认交付终点；这些步骤已获用户持续授权，无需每次重复询问。
- 开始前检查分支、HEAD、remote / upstream 和工作区；先隔离开发并验证，再合并当前任务对应的提交，不顺带合并其他独立分支。合并后核对集成结果，运行适用验证，并使用仓库 `eng/Build-Installer.ps1` 生成安装器、通过版本与发布门禁，记录安装包路径、大小和 SHA-256。
- 源码、版本与交付文档按实际结果提交并推送，最后核对本地与远端 SHA。默认只生成安装器；运行安装器、覆盖现场安装或修改真实用户配置需要用户明确要求。
- 方案设计、Agent 方案设计、只读分析、没有最终项目修改，或用户明确要求不合并 / 不打包 / 不提交 / 不推送时，按对应任务边界执行。验证失败、合并冲突、脏工作区、远端分叉或权限问题无法安全处理时，保留工作并报告阻塞，不覆盖用户修改、不强推、不把半成品标记为完成。
- 可再生构建包、安装器和发布压缩包最多保留当前版本与上一个版本；只有当前产物验证、提交、推送并确认存在后，才按准确路径和归属清理更早产物。Git 历史与来源不明的文件不在清理范围内。

## v0.63.6 Codex 自动标题原生路由与流式兼容（2026-10-29）

- 当前 Codex 自动标题使用隐藏模型 `gpt-5.6-luna`。0.61.5 的隐式第一方路由提交 `fe5dd14` 未进入当前 `main`，导致 0.63.5 在公开目录缺少该模型时提前返回 404；本版仅在明确 `thread_title`、精确隐藏模型且无显式公开映射时，选择唯一启用的 Codex OAuth provider 与该 provider 固定账号，普通请求仍为 404，显式映射优先。
- 自动标题流可只在 `response.output_item.done` 提供完整标题、终结 `response.output` 为空；本版以成功终结后的唯一 assistant 消息为来源。SSE 按 `item_id` / `output_index` / `content_index` 精确定位，只重序列化被改写 block，保留其他 `id`、`retry`、注释、CRLF 与 `[DONE]`；标题请求头与正文元数据同时兼容，冲突时拒绝。
- 标题与路由定向 34/34；隔离工作树与主目录 `main` 的 Release 全量均为 2143/2143；完整解决方案 Release 构建 0 错误，仅既有 WMC1506 和 3 条既有测试 CS8602；`Validate-Project.ps1` 与 `Validate-CodexTitleFeature.ps1` 通过 0.63.6 / 0.63.6.0。测试只使用临时配置与模拟上游，未修改真实用户配置或数据库。
- 修复提交 `e812366` 已快进合入 `main`；双架构自包含安装器通过版本、运行时、XBF/PRI、资源和 PE 架构门禁，仅构建，未安装或运行。真实 Codex 新会话仍须安装后验收。
- x64：`artifacts/LLMGateway-Setup-0.63.6-x64.exe`，82826184 字节，SHA-256 `DBE324C984F5AC5B3BCB336BF01574F80643156B84116EB353FA92EBA342F515`；ARM64：`artifacts/LLMGateway-Setup-0.63.6-arm64.exe`，77931322 字节，SHA-256 `1ABE8971EF63CA32938CAFD719D3BA1ABF34F1B031631E50302F39C42B93FD28`。哈希清单为 `artifacts/LLMGateway-Setup-0.63.6-SHA256SUMS.txt`；上一版本为 0.63.5。

## v0.63.5 Codex 模型切换摘要重放与输出密文请求兼容（2026-10-28）

- 对应截图追溯码 `GW-915c2b4d632342d4bdc54b88bdb387a5`（第一方 replay_prepare 409）与 `GW-6793ed01638a43418f6aab7069d740fc`（切换 Flash 后 include 400）。两次均未发送上游；诊断不包含正文，具体密文形态与 include 值由代码复现及官方上游实现佐证，不能称为现场原始请求已完整还原。
- 只有文字摘要、`encrypted_content` 缺失 / null / 空字符串的 reasoning 不再建立原生工具锚点，完整输入副本移除摘要并保留全部工具调用与结果。真正密文、损坏非字符串值继续受来源路由、认证分区和工具轮次校验约束。
- Chat include 白名单增加 Codex 上游的 `output.encrypted_content`；只在转换副本忽略输出恢复请求，原生 Responses 透传不变，未知 / 损坏项继续拒绝。无数据库迁移、无配置格式变化。
- 隔离分支定向回归 100/100，Release 全量 2124/2124，完整解决方案 Release 构建 0 错误，仅既有 WMC1506；版本门禁 0.63.5 / 0.63.5.0 通过。旧逻辑新增摘要回归 10 项失败，修复后通过；端点测试覆盖模拟上游下的流式 / 非流式与 127 对工具历史。未改真实用户配置或数据库、未调用真实模型上游；原会话部署验收仍待完成。调查见 `docs/research/codex-summary-replay-include-2026-10-28.md`。
- 修复提交 `6e01f67` 已快进合入 `main`；主目录复验 Release 全量 2124/2124，完整解决方案构建 0 错误，仅既有 WMC1506；版本门禁通过。使用 `eng/Build-Installer.ps1` 生成两份自包含安装器，FileVersion 均为 `0.63.5.0`，通过运行时、XBF/PRI、资源和 PE 架构门禁，仅构建、未安装或运行。
- x64：`artifacts/LLMGateway-Setup-0.63.5-x64.exe`，82792330 字节，SHA-256 `78C43754C57751D792EF25658280A1F3CEE9D0E2E72731AAC52653AA914E8BCA`；ARM64：`artifacts/LLMGateway-Setup-0.63.5-arm64.exe`，77904676 字节，SHA-256 `F5E7F2E7719021BFA03BF84F14B2E0C4656A0808BBF8BC973EA11F4BAED0C1D2`。哈希清单为 `artifacts/LLMGateway-Setup-0.63.5-SHA256SUMS.txt`；上一版本为 0.63.4。0.63.3 两份旧安装器已按既有路径、大小与哈希核验，须在新版本推送并核对远端后移入回收站。

## v0.63.4 Codex 思考配置重放与压缩错误恢复（2026-10-28）

- `GW-68a3381dd68b4445a8232fec6d5cf4e4` 的 `input[300]` 为切换思考强度后追加的合法 `configuration_update`；原生第一方请求和便携快照保留控制项，第三方实际发送副本将最后一次更新映射为根 `reasoning.effort`。同路由 delta 续聊继承历史更新且当前更新优先；压缩成功重置后不沿用旧更新。未知或损坏控制项仍明确拒绝，诊断只记录白名单类型。
- `GW-911b4945b6344786af4d6db30d652f58` 实际为 CommandCode 压缩上游 HTTP 500，旧端点将其掩盖为无摘要 502；现保留原始 HTTP 错误、头和正文。仅成功但无有效摘要才返回 `compaction_summary_unavailable`，不写空成功检查点。
- CommandCode 精确 DeepSeek V4.1 Flash 的压缩请求，对 HTTP 500/502/503/504 最多补发一次，受 `AllowRetry`、取消与原有总五次发送预算约束；同一 prepared 请求不改历史，其他模型和普通请求不增加重试。上游无幂等保证，补发仍可能重复计费。
- 隔离分支 Release 全量 2105/2105；完整解决方案 Release 构建 0 错误，仅既有 WMC1506；0.63.4 / 0.63.4.0 版本门禁通过。无数据库迁移，未修改真实配置，测试只使用模拟上游与临时数据库，原会话与真实上游仍需部署后验收。调查记录见 `docs/research/codex-configuration-update-compaction-2026-10-28.md`。
- 修复提交 `0fa9a29` 已快进合入 `main`，主目录 Release 复验 2105/2105、完整解决方案构建 0 错误，仅既有 WMC1506；版本门禁通过。使用 `eng/Build-Installer.ps1` 生成 x64 / ARM64 自包含安装器，两份 FileVersion 均为 `0.63.4.0`，通过运行时、XBF/PRI、资源和 PE 架构门禁，仅构建、未安装或运行。
- x64：`artifacts/LLMGateway-Setup-0.63.4-x64.exe`，82781013 字节，SHA-256 `53E438DDEEAE054CA4B42B19904411F4CE90D54A348219728EEF6810150AE912`；ARM64：`artifacts/LLMGateway-Setup-0.63.4-arm64.exe`，77891614 字节，SHA-256 `7DBFD11B903689F08FD2EA431703A3EC116AC9A0C85BA3AA2DB4052E97983A20`。哈希清单为 `artifacts/LLMGateway-Setup-0.63.4-SHA256SUMS.txt`，上一版 0.63.3 安装器已按既有哈希核验并保留于主目录 artifacts。

## v0.63.3 Codex 子代理自动保存与压缩阈值回归（2026-10-28）

- 原生上下文：连接页只写 `model_context_window`，不再提供 compact 阈值输入；Codex 继续按模型目录/default 的 90% 规则自动压缩。读取旧管理块时只清理网关管理的活动 compact 行，恢复锚点保留；未连接用户自写的 compact 值不处理。
- 子代理自动保存：模式/模型/思考强度变化经 600ms 合并保存，忙碌或已运行时排队；失败显示内联重试按钮，不弹阻塞框。页面卸载前等待待提交保存，超时只记录而不把异常抛回 async-void UI 线程。
- 模型解析：显式公开模型优先 stable exposed ID；普通直连要求 provider model ID 且候选必须为隐式直连；旧版双 public-ID 仅用于兼容迁移。修复多条公开模型共享上游导致的歧义，同时保持删除 stable ID 的唯一性保护。
- 验证：定向回归 58/58；Release 全量 2073/2073；完整解决方案 Release 构建 0 错误，仅既有 WMC1506 与 NuGet 索引不可达提示。连接页 WinUI Smoke 61/61（8 张亮暗/宽窄截图无采集告警）、子代理 Smoke 38/38；使用临时 profile、SQLite 与模拟上游，未修改真实 Codex 配置/数据库、未调用真实上游。
- 交付：版本门禁 0.63.3 / 0.63.3.0 通过。x64 安装器 `artifacts/LLMGateway-Setup-0.63.3-x64.exe` 为 82807283 字节，SHA-256 `3C92C139E4B6A37FA2979B4B02B37477EDCDC9F115CBD6F7E249266B5702429F`；ARM64 安装器 `artifacts/LLMGateway-Setup-0.63.3-arm64.exe` 为 77902164 字节，SHA-256 `FBEB536932F35BB73B5284933F825EA998481CCB20EA1C51A9B88FA7F33C5D0C`。两份 FileVersion 均为 0.63.3.0，通过自包含运行时、XBF/PRI、资源和 PE 架构门禁；哈希清单为 `artifacts/LLMGateway-Setup-0.63.3-SHA256SUMS.txt`。安装器仅构建，未安装或运行。

## v0.63.2 Codex 配置、子代理与密文代理恢复（2026-10-28）

- 原生上下文：Codex 连接页可编辑根配置 `model_context_window` / `model_auto_compact_token_limit`，离线亦可写；连接状态把它们与 provider、catalog、model 一同纳入管理块恢复元数据。旧管理块外的唯一上下文值会升级为恢复锚点并保留原始行；“恢复原配置”现会同时恢复模型和两项容量值。重复键、非法整数、压缩阈值高于窗口或值被外部改写时拒绝写入。
- 独立子代理：Codex 原生支持 `[agents].default_subagent_model` / `default_subagent_reasoning_effort`，不支持独立“加速”。三种模式：两项都省略=全部追随、省略模型=模型追随而思考自定义、写模型与思考=全自定义；模型也可省略思考而采用模型默认。未连接时只允许第一方模型并直接写 `config.toml`；连接后候选同时包含第一方、普通直连上游、竞争池，排除停用行和无效池成员。
- 状态与持久化：连接后保存会持久化 stable exposed ID、public ID、思考强度、`Enabled` 与时间戳。恢复原配置只把所有管理项还原并保留子代理偏好，下次连接复用。删除已选公开模型时按 exposed ID 定位并显示“不可用”，不会因多个公开项共享上游模型而回退到另一行。文件已写但 SQLite 失败保持 `PreferenceSavePending`，阻止旧偏好自动覆盖。
- 密文代理恢复：竞争池遇到原生 `agent_message.content.encrypted_content` 时，仅扫描当前池启用成员，并要求 `CodexOAuth`、已认证 account/subject 精确匹配、候选唯一。唯一命中时原始密文写回原生 Responses 且只发送一次；0/多于 1 候选稳定 409 `opaque_agent_message_requires_native_route`。凭据解析/解密失败稳定 503 `provider_credential_missing`；上游解密失败不换候选、不重试第三方、不剥离密文。错误与诊断不保存正文、密文、工具参数或 opaque payload。
- 追溯码：本次实现的触发样本为 `GW-61946ccc957a48d1bd001f8d94708251`、`GW-bcbe398082204467b81157b6832ca17e`、`GW-1a7fe44cfc654f57b113f319cb2d9b0f`、`GW-943a7afecec14958bec3cc9c3a0b85e8`；上游凭据/解密失败样本为 `GW-a7571f246a274d3e94f8d5ab533952a6`、`GW-c441b04ca5574e82a37a485c7fe26e7b`。开发期间评审代理继续触发现场旧 0.63.x 限制：`GW-4366444c955e49d0ace2e041e7082720`、`GW-dd199fa5e90d428d81dd482996e16226`、`GW-d217b4627a314359b17ace0fd1ea3d5a`、`GW-332f975831544bd199f0b763ee2bd8e8`、`GW-af050ba2063541849d45e2e7d8539892`、`GW-62f338240af54baeac3cf8e375bf7b7b`、`GW-718baabcf0d14f48839d76a8e316ba41`；部署本版本前后续真实任务仍待验收。
- 验证：隔离功能分支 Release 全量 2052/2052；主基线复验 Release 全量 2069/2069（沙箱内唯一失败仍是既有 OAuth loopback `HttpListener` 句柄限制，受控环境全通过）；完整解决方案 Release 构建 0 错误，仅既有 WMC1506；连接页 WinUI Smoke 60/60（8 张亮暗/宽窄截图无采集告警）、子代理 Smoke 30/30。使用临时 profile、SQLite 与模拟上游，未修改真实 Codex 配置/数据库、未调用真实上游。
- 交付：版本门禁 0.63.2 / 0.63.2.0 通过。x64 安装器 `artifacts/LLMGateway-Setup-0.63.2-x64.exe` 为 82788921 字节，SHA-256 `A333C9AB06E4480B4337FA09F517B72FEC20FADA2C66C24FA9642209289FFF88`；ARM64 安装器 `artifacts/LLMGateway-Setup-0.63.2-arm64.exe` 为 77907448 字节，SHA-256 `74DF80FAFC392D9EFF5D4CA4B1BB0411A56F5D7958C10BD1D038FE1D57AAFCD5`。两份 FileVersion 均为 0.63.2.0，通过自包含运行时、XBF/PRI、资源和 PE 架构门禁；哈希清单为 `artifacts/LLMGateway-Setup-0.63.2-SHA256SUMS.txt`。安装器仅构建，未安装或运行。
## v0.63.1 CommandCode 发送失败恢复（2026-10-27）

- 追溯码 `GW-5c95c49d74964f8b9dd0e2577c7fbf84` 对应 CommandCode / DeepSeek 自动压缩请求：上下文准备成功，发送阶段 16.5 秒后 `HttpRequestException`，用量分类 `Unknown`，HTTP 502。旧诊断未保存更深原因，不能断言已还原当时网络故障。
- CommandCode 响应头前的未知发送错误最多补发一次；明确的连接中断、提前断流及可识别 socket 瞬时故障沿用 1 / 2 / 4 / 8 秒退避和总五次发送预算。取消、认证 / TLS、带 HTTP 状态的异常和已返回响应后的正文失败不补发。每次使用相同 prepared 请求；无幂等保证，仍可能重复计费。
- 诊断与用量分类统一检查内层 HTTP / Socket 枚举，不持久化异常消息。重试仍限定 CommandCode 与 `AllowRetry`；其他供应商仅获得更明确的诊断分类。无数据库迁移、无配置变化。
- 旧发送逻辑下，两条流式 / 非流式自动压缩回归均复现 502；修复后保留 277 对工具历史并恢复成功。CommandCode 定向 97/97、隔离工作树 Release 全量 2035/2035、完整解决方案构建 0 错误（仅既有 WMC1506）、版本门禁 0.63.1 / 0.63.1.0 通过。全量沙箱内仅 OAuth loopback 句柄失败，沙箱外复跑全部通过。
- 修复提交 `9b51bf9` 已快进合入 `main`，主目录复验 Release 全量 2035/2035、完整解决方案构建 0 错误（仅既有 WMC1506）、版本门禁通过。x64 / ARM64 自包含安装器均通过版本、运行时、XBF/PRI、资源和 PE 架构门禁，FileVersion 均为 0.63.1.0。
- x64：`artifacts/LLMGateway-Setup-0.63.1-x64.exe`，82721114 字节，SHA-256 `8075BF6E2F6AB12284F29B2E7A5EEC7C04C4A55174A7BC9FC5B32F304BC3A29F`；ARM64：`artifacts/LLMGateway-Setup-0.63.1-arm64.exe`，77844928 字节，SHA-256 `6B6F54476C40740A42158493A7570BB6B44B6E6E93059D358305E9C6668E88AE`。哈希清单为 `artifacts/LLMGateway-Setup-0.63.1-SHA256SUMS.txt`。
- 测试仅使用模拟上游和临时数据库，未调用真实模型上游、未修改真实用户配置或运行安装器。现场进程仍为 `D:\LLM Gateway\LLMGateway\LLMGateway.exe` 0.63.0.0，部署与原会话重试仍需安装后验收。

## v0.63.0 Codex Computer Use（2026-10-27）

- Gateway 扩展目录按工具能力显式声明 `node_repl_disabled`，竞争池复用有效成员交集；旧/损坏声明继续禁用。原生项策略与安全模板的 `node_repl_auto_review_required` 保留，不修改用户审批配置。
- Responses 转 Chat 保留工具输出截图及调用归属，等并行结果完整返回后追加图片观察。便携快照仍保存原始语义；直连在 prepared input 上校验视觉能力，覆盖历史与工具结果。额外修复竞争池 `cached_tokens=null` 导致的克隆失败，未知计数不虚构为零。
- 同步补充当前用户官方 MSIX 包 CLI 定位；真实链接代码已验证当前包路径。四组隔离真实 CLI/MCP 图片回传通过，图片实际位于 `function_call_output.output`；普通测试 MCP 不执行桌面插件模型门禁，此证据不代表第三方门禁验收。
- 真实 `@oai/sky` 在独立 WinForms fixture 完成随机码截图、输入、点击及结果文件确认。Release 全量 2018/2018，完整解决方案 Release 构建 0 错误，仅既有 WMC1506；0.63.0 / 0.63.0.0 版本门禁通过。
- 代码提交 `aa0fe10` 已快进合入 `main`，主目录完整 Release 复验 2018/2018、解决方案构建 0 错误，版本门禁通过。x64 / ARM64 自包含安装器均通过版本、运行时、XBF/PRI、资源与 PE 架构门禁，FileVersion 均为 0.63.0.0。
- x64：`artifacts/LLMGateway-Setup-0.63.0-x64.exe`，82737604 字节，SHA-256 `DF31324BB387781291DB442A5263B0107EE6B4A5F83D20B5CD37C6FA167339BA`；ARM64：`artifacts/LLMGateway-Setup-0.63.0-arm64.exe`，77849993 字节，SHA-256 `23D4AD3E4064984FE2CE5D05364A2ED58CAC6188433575A5B6704BFD6C196469`。哈希清单为 `artifacts/LLMGateway-Setup-0.63.0-SHA256SUMS.txt`。
- 安装器仅构建、未安装或运行，未改真实 Codex 配置/数据库、未调用真实模型上游；部署后需同步目录并重启 Codex，再验收第三方视觉模型完整桌面链路。说明与验证命令见 `docs/codex-computer-use.md`。

## v0.62.2 Responses 代理消息 409 修复（2026-10-27）

- 在 `main@aed04e6` 的隔离分支 `codex/agent-message-replay-0622` 修复两条 `unsupported_conversation_replay`：第一方 `agent_message` 保持原生同路由续聊，第三方明文转换为带 author / recipient 的用户消息；含密文的消息只允许来源路由，跨路由明确返回 `opaque_agent_message_not_portable`。
- 便携快照保留原始 parent 边，按响应链保存当前轮，恢复链长、单条和总量预算。41 项事故历史、父代理失败回执重发、CommandCode `input[57]` 均有回归。
- 状态码统一为格式错误 400、不可移植 409；诊断使用结构化参数和已知项类型，日志/诊断辅助路径 fail-open。无数据库迁移或配置格式变化。
- 完整 Release 测试在工作树为 1983/1983；主目录首轮出现一次 SQLite 已释放对象异常，单测与 SenseNova 整组复跑通过后，全量复跑 1983/1983。完整解决方案 Release 构建 0 错误，仅既有 WMC1506；版本门禁 0.62.2 / 0.62.2.0 通过。
- 已快进合并到 `main`。x64 / ARM64 自包含安装器均通过版本、运行时、XBF/PRI、资源与 PE 架构门禁；两份 FileVersion 均为 0.62.2.0。仅构建，未安装或运行，未调用真实上游，未修改真实配置 / 数据库。
- x64：`artifacts/LLMGateway-Setup-0.62.2-x64.exe`，82697424 字节，SHA-256 `F91ED5A80891BCD97C6AC0B4576D5F2AE8C18F56E0237CD694A40B261653A037`；ARM64：`artifacts/LLMGateway-Setup-0.62.2-arm64.exe`，77832689 字节，SHA-256 `B64D15F1D80EFE36410CD331E093EFB94CFC17D0B203D36C9008939FA61FEB8A`。哈希清单为 `artifacts/LLMGateway-Setup-0.62.2-SHA256SUMS.txt`。

## v0.62.1 主分支交付与安装器（2026-10-27）

- 按用户新增的持续授权，将子代理同步修复 `fb6f9b6` 和交付规则 `03347f2` 快进合并到 `main`；未额外整合其他独立分支。主目录 Release 全量 1915/1915，完整解决方案 Release 构建 0 错误，仅既有 WMC1506；0.62.1 / 0.62.1.0 版本门禁通过。
- x64 / ARM64 自包含安装器均通过版本、运行时、XBF/PRI、资源与 PE 架构门禁。两份发布 App / Server FileVersion 均为 0.62.1.0；PRI 中 `Controls/CodexConnectionPanel.xbf` 均为 EmbeddedData，解码后的哈希与对应编译 XBF 一致。
- x64：`artifacts/LLMGateway-Setup-0.62.1-x64.exe`，82682691 字节，SHA-256 `7E9BD48D78B7BFD0152F500F4CBAA85821EEED3B8D1BEFD626FCAF6ABD537066`；ARM64：`artifacts/LLMGateway-Setup-0.62.1-arm64.exe`，77813141 字节，SHA-256 `6329DE160F46AE80BA98D37B87F04EFC148BC5C7DCB947F5E34FEDA920281AA7`。哈希清单为 `artifacts/LLMGateway-Setup-0.62.1-SHA256SUMS.txt`。
- 仅构建，未安装或运行安装器，未改真实配置 / 数据库，未调用真实上游。当前与上一套安装器为 0.62.1 / 0.62.0；更早的 0.61.2 两包须在新版本推送并核验远端后按已核对路径、大小和哈希送入回收站。

## v0.62.1 Codex 子代理配置随连接同步（2026-10-27）

- 连接与目录同步通过 `CodexSubagentConfigurationCoordinator` 传递既有 `CodexSubagentSelection`，联合应用连接和子代理设置；未连接时保存仅写网关偏好，整体恢复还原 Codex 原配置并保留模型偏好。删除独立接管开关及子代理恢复按钮，共用操作互斥。
- 偏好使用稳定 exposed model ID，兼容旧双 public ID；模型失效或目录明确不支持所选思考档位时拒绝应用。实际管理状态以 config.toml 为准，普通模型成功请求不再充当子代理执行证明。偏好损坏不静默覆盖；文件写入成功但 metadata 保存失败时保留实际选择并阻止旧值自动同步，重启后也检测差异。
- Release 全量 1915/1915；新增真实链接保存 handlers / UI 状态 / coordinator / manager 的隔离 WinUI Smoke 22 项通过，连接页 Smoke 61 项、8 张截图无采集告警，明暗/宽窄四张子代理布局检查正常。版本门禁 0.62.1 / 0.62.1.0 通过。
- 开发分支完整解决方案 Release 构建 0 错误，保留既有 WMC1506 与 NuGet 索引不可达 NU1900 提示。没有数据库迁移；主分支合并与安装器见上方交付记录。测试只使用临时 SQLite 与 Codex profile，未修改真实用户配置或数据库、未调用真实模型上游，真实 Codex 重启采用行为仍待部署后验收。

## v0.62.0 主分支合并与安装器（2026-10-26）

- 用户授权合并并生成安装器；`codex/diagnostic-mode` 的 `b63d56f` 已快进合并 `main`。只合并诊断分支，不额外整合其他独立修复。现场安装为 0.61.5.0，为避免版本号倒退，发布元数据提升为 0.62.0 / 0.62.0.0。
- 主目录 Release 1901/1901；完整解决方案 Release 构建 0 错误，仅既有 WMC1506；版本、运行时、XBF/PRI 与双架构 PE 门禁通过。两份发布 PRI 均验证 `Controls/DiagnosticsPanel.xbf` 为 EmbeddedData，App / Server FileVersion 均为 0.62.0.0。
- x64 安装器 82666770 字节，SHA-256 `9A0BBA9C4EC7F2C86F76ED122511DEA10053093993A8BEBAEEAAFE2385E5BAC2`；ARM64 77797181 字节，SHA-256 `75F51A11CA623BD03FF7E8C5F13EE0797532C5845FEA57727599B1FCB06444E3`。安装器均只构建，未安装/运行，未改真实配置/数据库，未调用真实上游。哈希清单位于 `artifacts/LLMGateway-Setup-0.62.0-SHA256SUMS.txt`。
## v0.61.0 诊断模式（2026-10-26）

- 新增 `Diagnostics.Enabled`（默认关闭，exact true），`DiagnosticMiddleware` 为 `/v1`/`/mcp` 请求分配独立 GW 追溯码并标记 JSON/SSE 错误；成功正文保持不变。`DiagnosticSession` 仅采集实际执行时的白名单配置/尝试，`DiagnosticExecution` 的 AsyncLocal 关联适配器、合成 HttpContext、竞争池候选和重试。
- `FileDiagnosticStore` 使用独立数据根目录下 `diagnostics`，固定总预算 1,000,000,000 字节、单条 256 KiB、最长 168 小时；写前预留临时文件与分配空间、按最旧淘汰、跨实例/进程锁与原子改名。`DiagnosticCleanupService` 不依赖开关，启动/到期/定期/查询清理。不能安全写入或删除时保守失败，原业务错误不被诊断错误覆盖。
- 不保存正文、工具参数/结果、媒体、opaque state、凭据或原始上游错误文本。URL 未知路径段/账号/缓存标识用指纹。UI 为设置开关/容量/清空与日志页按码查询/复制报告；无诊断远程管理接口、无用量 schema 迁移。
- Release 全量 1901/1901，完整解决方案 Release 构建 0 错误，版本门禁 0.61.0 / 0.61.0.0；真实链接控件隔离 Smoke 21 项和明暗/宽窄四图通过。未使用真实模型上游、未安装现场或新建安装器。退出期间无法执行物理清理，重启先清理。详见 `docs/diagnostics.md`。

## v0.60.0 主目录整合提交（2026-10-25）

- 用户明确授权检查并提交 `codex/sidebar-files` 主目录现有修改，包含既有 0.59.2 / 0.59.3 兼容修复、标题标记、0.60.0 连接面板、统一上下文声明和子代理配置状态修复。主目录版本保持 `0.60.0` / `0.60.0.0`，不改其他分支和现场安装。
- 提交前修正 CommandCode 重试入口的模型别名判断，复用请求策略的精确匹配；新增 7 项上游发送回归，覆盖三种别名和四种相似/非目标模型。最终全量 Release 测试 1861/1861，完整解决方案 Release 构建 0 错误；隔离连接页 Smoke 60 项通过、8 张截图无采集告警，抽查明暗/宽窄四张布局正常；版本门禁通过。
- 本次只整合源码，不重建安装器、不安装、不调用真实模型上游。已有安装器信息属于历史构建证据，不代表含提交前的别名修正。
- 审批内部模型路由和目录生效诊断在独立 `codex/approval-context-fix` 工作树中仍是未完成、未验证的本地修改，未纳入本次提交。后续如继续该方案，先处理该工作树的编译与测试，不把它当已交付版本。

## v0.59.3 实现记录（2026-10-24）

- OpenAI 连接页新增“会话标题标记”子开关，仅在 Codex 已连接、集成支持文件有效且“跨模型上下文兼容”开启时可用；关闭兼容或断开 Codex 只禁用编辑，不清除已保存偏好。开关默认关闭。
- Responses 只处理 Codex 自动标题请求的 `thread_source=thread_title` 元数据；普通会话、手动重命名、既有会话和其他调用方不改写。标题 JSON / SSE 改写仅替换 assistant `output_text` 内的 `title` 字段，统一 reflow 标题 delta、done 与终结快照，并按 36 个 Unicode scalar 限制为 `G:` 预留位置；歧义或无法解析时 fail-open。
- 标题响应缓冲限定在 race 转发或已解析 provider/model 后执行；成功路径统一改写，early error、race exception 与上游失败均恢复原始响应流。设置键 `Codex.SessionTitlePrefixEnabled` 只有精确 `true` 生效，且运行时仍要求 `Codex.PortableContextEnabled=true`。
- 验证：全量测试 1817/1817；全解决方案 Release 构建 0 错误（既有 WMC1506、NU1900 与测试 CS8602）；定向标题测试 10/10；版本门禁通过。XBF 编译产物包含 `CodexSessionTitlePrefixSwitch`。现场运行实例仍为 `D:\LLM Gateway\LLMGateway\LLMGateway.exe` 0.59.2，未安装本版本，UIA 树不存在新控件；隔离包受 Windows App Runtime 调试身份问题阻断，不能视为真实桌面验收通过。
- x64 / ARM64 自包含安装器仅构建，未安装或运行：`artifacts/LLMGateway-Setup-0.59.3-x64.exe`（82,556,721 字节，SHA-256 `8F2B4588FEA084FC22C26987A08984AB4ABBE904C764CD0F9AB167E811AB0806`）与 `artifacts/LLMGateway-Setup-0.59.3-arm64.exe`（77,694,877 字节，SHA-256 `B9946FC24239D4461960A94726750FFC796F4F60FCBEBB74FE028EF965DDC789`）；FileVersion 均为 0.59.3.0。
- 围绕标题功能的独立提交快照通过 Release 构建 0 错误与 1802/1802 测试；完整工作区（含 0.59.2 既有改动）通过 1817/1817 与全解决方案 Release 构建。
- 剩余验收：安装 0.59.3 后检查连接页在已连接 / 兼容关闭 / 未连接三种状态下的启用逻辑，并由真实 Codex 新建会话确认标题出现 `G:`；手动重命名和无兼容开关不应出现前缀。以上不能由端点假上游测试或 XBF 编译结果替代。

## v0.59.2 实现记录（2026-10-24）

- 修复 Codex 经 CommandCode 使用 DeepSeek-V4.1-Flash 时频繁收到空 code 的 `invalid_request_error trace_id`。Responses 发送前移除 Codex 本地的 `tool_search_call` / `tool_search_output` 历史项，避免一次 MCP/插件工具搜索永久污染后续会话；Chat 回退转换同步丢弃这两类历史项。
- 仅对精确的 DeepSeek-V4.1-Flash 别名移除上游不接受的 `reasoning.summary`，保留 `reasoning.effort`。目标别名限定为 `deepseek/deepseek-v4.1-flash`、`deepseek-v4.1-flash`、`DeepSeek/DeepSeek-V4.1-Flash`，lookalike provider 不受影响。
- CommandCode 精确 trace 错误现在同时识别裸错误和 `message` 内嵌转义 JSON；只有空 code、精确 32 位 trace 格式和目标模型才重试。重试预算由 2 次提高到 4 次，延迟 1 / 2 / 4 / 8 秒；描述性 400、HTTP 422 和非目标模型保持原样。
- 验证：隔离分支全量测试 1802/1802；全解决方案 Release 构建 0 错误（仅既有 WMC1506）；0.59.2 / 0.59.2.0 门禁通过。未调用真实 CommandCode 上游；真实安装版 Codex 会话仍需部署后验收。
- x64 / ARM64 自包含安装器均仅构建，未安装或运行：`artifacts/LLMGateway-Setup-0.59.2-x64.exe`（82,557,057 字节，SHA-256 `B0D9794AEAE874637CFCE51FDC802304B0ADB6A9893D984612197C16879D8322`）与 `artifacts/LLMGateway-Setup-0.59.2-arm64.exe`（77,696,196 字节，SHA-256 `D2D15A4BF5AA1066803E80D8867723CF9721FEB6C6BF1FC66EACE44099B5991C`）；FileVersion 均为 0.59.2.0。

## 多供应商会话切换设计指标（2026-10-24）

- 适用范围：开启“跨模型上下文兼容”后，同一 Codex 会话可在第一方 Codex OAuth 直连、第三方 Responses / Chat Completions / Anthropic / Antigravity 直连及竞争池公开模型之间往返。能力不支持、协议无法等义转换、原生压缩摘要不可移植、replay 快照过期或超限属于明确、稳定、可诊断的拒绝边界，不能以随机 409 / 422 或静默丢历史代替。
- 会话连续性：对同一认证分区内受支持的历史，切换供应商或模型不得要求新建会话；跨 route 必须移除仅对来源 route 有效的前缀 `previous_response_id`，以消息、函数调用/结果和可移植压缩摘要重建可见历史，并用 `previous_response_id` 链接后续 replay 链。
- 状态隔离：第一方 opaque reasoning、`encrypted_content` 和原生压缩摘要只允许恢复到同一来源 route；第三方 route 只接收语义历史。任何 route 都不得读取其他 route 的 native sidecar，也不得因 switch 覆盖或删除已有语义历史。
- 历史稳定：同一会话的语义历史必须 append-only；切换模型、竞争池 winner 或协议时不得重排、重写或重新摘要既有可移植项。当前请求的 instructions 和 request-scoped tools 只能作用于本次上游请求，不能进入可继承快照并改变后续前缀。
- 工具搜索历史：Codex 本地 `tool_search_call` / `tool_search_output` 不得导致 CommandCode、Responses -> Chat 或 portable replay 失败；发送层与 replay 层必须采用同一可丢弃语义。丢弃仅改变当前上游可见历史，不应把已清洗结果反写到第一方请求或无关供应商。
- 竞争池一致性：公开竞争池模型是稳定的逻辑会话 route；候选模型及 winner 变化不得改变下游历史。只有已交付给客户端的 winner 响应可以写入会话快照，落选候选的内容、usage 和 opaque state 不得污染下一轮；每个实际候选仍使用自己的 native 状态和缓存分区。
- 缓存控制：跨 route 不承诺共享上游 cache key。`prompt_cache_key`、retention、options 和显式 breakpoint 必须在协议等义时保留；允许模型确实不支持的参数被明确拒绝，禁止无提示地改值、删除或串用。
- 缓存冷启动：每次切换到目标 route / 模型后的首次调用允许不命中，尤其跨供应商、首次预热、已超过上游缓存有效期或发生了合法压缩时。
- 缓存恢复：在上述首次调用成功且仍处于目标上游缓存有效期后，同 route、同模型、相同工具集合与缓存配置的连续两次续聊必须恢复该 route 的正常水平。以同会话不切换模型时同规模续聊为基线，标准化缓存读取比例的中位数不得低于基线的 90%，且不得低于基线超过 5 个百分点；若上游提供官方 `cache_hit` / diagnostics，则可作为等价或更强证据。缓存 usage 或诊断缺失时只能判 Inconclusive，不能判通过。
- 缓存前缀：切换后的 request 1 可以写入新缓存；request 2、3 必须复用 request 1 的稳定前缀并追加新 turn。不得出现每次续聊都 miss、cache key 无故变化、工具定义顺序漂移或历史被重写。若只能命中较短前缀，应记录命中 token 数及首个变化项，而不是仅以“有 cached_tokens”宣告达标。
- 必测矩阵：至少覆盖第一方 -> CommandCode/DeepSeek -> 第一方、第一方 -> Chat 第三方 -> 第一方、第一方 -> Anthropic/Antigravity -> 第一方、第一方/第三方直连 -> 竞争池 -> 直连，以及同一竞争池内 winner A -> winner B -> winner A；每组同时验证 context compatibility 开/关、streaming/非 streaming、tool round 和缓存配置保留。
- 验收证据：单元/端点测试必须证明跨 route 的历史重建和 source-route 隔离、`tool_search_*` 的 prepare/store 行为、胜负候选快照隔离、cache 字段往返及 request 1/2/3 前缀稳定；真实上游测试必须分别建立 no-switch 基线并采集 `cached_tokens`（或 DeepSeek `prompt_cache_hit_tokens` / Anthropic cache usage）。本地 stub 只能证明协议和数据流，不能替代真实缓存命中率验收。

## v0.59.1 实现记录（2026-10-23）

- 视频日志使用 JSON 递归脱敏，覆盖 Unicode 转义、Data URL、inlineData 及签名 URL 敏感部分；损坏正文省略。视频烟雾探针统一保守返回 Inconclusive，不再把提示中成功标记的自述当画面读取证据。
- Responses 的视频门禁移到历史准备后，检查实际 preparedJson；新 Host+stub 测试覆盖重放、协议、能力拒绝及鉴权 / 失效历史顺序。视频分析服务仅直连，使用正常 InternalModelExecutionService 与记账路径。
- 新 VideoAnalysisSettings / VideoModelEligibility 统一设置页和服务支持范围。六项 Video.* 设置采用单次查询读取、事务内 CAS 保存；坏配置保留旧有效快照并置 Error，服务拒绝执行。公开模型改名更新 Video.AnalysisModel，profile 和音轨声明仍绑定稳定 providerModelId。
- 新受控素材加载器：公网 HTTPS、最多三跳、DNS 校验并固定实际连接 IP、完整读取限额、总超时及取消；源统一下载为内联。第一阶段分析服务仅接受 MP4/MOV，读取 ISO BMFF 容器时长和轨道声明，生成 sha256 source_id；不执行 FFmpeg，不宣称解码或音轨真实性验证。结果按源时长校验，要求 stop / 无拒绝 / v1 / 完整字段，拒绝未知内容块。RequireAudio 需音轨声明、用户实测配置和本次声音证据全部成立。
- 主窗口模型选择器增加视频分析设置，真实 dialog 提取为无用户目录依赖的组件；tests/LLMGateway.VideoSettingsSmoke 与 eng/Validate-VideoSettingsUi.ps1 在独立 SQLite fixture 中验收，不启动真实 App。24 项原生 WinUI 检查通过，并通过 Computer Use 检查选择 / profile 与取消交互。
- 验证：Release 全量 1790/1790，全解决方案 Release 构建 0 错误，0.59.1 / 0.59.1.0 门禁通过；仅既有 WMC1506 与测试 CS8602。未调用真实上游、未修改实际用户设置、未覆盖安装版；第一阶段真实音画与定位验收仍待完成，不能由本地回归替代。
- x64 / ARM64 自包含安装器均仅构建，未安装或运行，并通过版本、运行时、XBF/PRI、资源及 PE 架构门禁：`artifacts/LLMGateway-Setup-0.59.1-x64.exe`（82,555,078 字节，SHA-256 `909AA9E9A2683E090A4180555D53392C6C9D78943DBAC2EA96B5875828924732`）与 `artifacts/LLMGateway-Setup-0.59.1-arm64.exe`（77,719,983 字节，SHA-256 `CCB151623E35A1849FFD43B93BA894DFCD8FCBD8F14E23B14CA1EFB3E779FE30`）；FileVersion 均为 0.59.1.0。

## v0.59.0 实现记录（2026-10-23）

- Chat Completions 与 Responses 视频内容独立要求 `Capability.Video`；图片仍要求 `Capability.Vision`。Responses 直连与竞争池均进行视频能力判定，协议转换支持 `input_video` 与 `video_url` 的 URL 往返，拒绝无法等义映射的元数据字段。
- Antigravity OAuth 只对 Gemini 型号映射视频：公网 URL → `fileData`，内联 Base64 → `inlineData`；非 Gemini Antigravity 型号拒绝视频。Gemini JSON Object 映射 `responseMimeType=application/json`，OAuth 视频探针只确认画面帧读取，不验证音轨。
- 新增 `Mcp.VideoAnalysisService` 供后续 MCP 使用，通过 `InternalModelExecutionService` 以公开模型 ID 执行，沿用正常路由、OAuth 与用量记录；direct 模型和已启用内部复用的 race 可走同一入口。内联源上限 6 MiB；远程源仅 HTTPS，不由网关下载，不支持本地路径。输出摘要、时间段、画面 / 音频描述、转录、屏幕文字与剪辑理由，严格校验 JSON、最多 128 段、时间顺序以及 2 小时上限。远程源大小及输入时长通过 warnings 标出未验证。
- Qwen3.8-Omni-Flash profile 仅在 `OpenAiCompatibleApiKey`、阿里云百炼域名和精确上游模型 ID 全匹配时启用；设置 `modalities=["text"]`、`reasoning_effort="none"`，并把 Data URL 改成 `data:;base64,...`。不发送 `response_format`，模型输出 JSON 由本地 parser 校验；详细请求日志遮蔽视频 Data URL。
- 无数据库或 app setting 迁移。此阶段没有新增 MCP tool、FFmpeg 或剪辑执行；未调用真实 Gemini / Qwen API，所以 Antigravity Cloud Code Assist 私有端点是否接受视频仍未验证。
- 验证：Release 全量测试 1639/1639；视频协议 / 路由 / 分析定向回归 180/180；全解决方案 Release 构建 0 错误（仅既有 WMC1506 与测试 CS8602 警告）；`eng/Validate-Project.ps1` 通过 0.59.0 / 0.59.0.0 门禁。
- x64 / ARM64 自包含安装器均仅构建，未安装或运行；通过版本、运行时、XBF/PRI、资源和 PE 架构门禁：`artifacts/LLMGateway-Setup-0.59.0-x64.exe`（82,485,044 字节，SHA-256 `1A4F8B372CD8BAA7F80FA857B790EA37613D4EF6F3FCB05ACB12FF5E05AA5774`）与 `artifacts/LLMGateway-Setup-0.59.0-arm64.exe`（77,642,608 字节，SHA-256 `A26677F7FC1200A41AE3B031DDCABD29D8EB6F39FA2DE167A06CA60CAD83C7C1`）；FileVersion 均为 0.59.0.0。

## v0.58.0 实现记录（2026-10-23）

- 灵感评审拆为两次请求：正文请求直接保存非空文本，不要求固定标题、JSON 或正文格式；优先级请求只输出 P0-P3，网关内部模型路径严格解析单字段 `priority` JSON。正文先以更新时间条件写入 `PriorityReviewing`，立即刷新编辑器供用户查看；第二阶段失败时正文保留。评审启动前固定决策设置快照，正文或附件变更时条件写拒绝旧结果。
- 优先级可选择内部模型、OpenAI Decisions 或 TypeSafe System One / Jev。原生路径使用封闭选项 Choice，并把模型、置信度、概率分布和 token usage 保存为独立元数据；默认只提供建议，自动应用需显式开启且受最低置信度限制。置信度表示分布集中程度，不代表正确率。TypeSafe 路径遇到带图灵感会明确失败，不静默丢图。
- 增加 30 秒原生 API 截止时间，覆盖响应头和完整响应体；即使 Choice 答案无效，也独立读取并记账上游 token usage。采用建议只对更新时间未变化的条目更新优先级，不重写正文；损坏设置需重新提供或明确清除两种密钥后才能覆盖，避免丢失无法解析配置中的密钥。
- 增加优先级决策设置、当前 Windows 用户 DPAPI 密钥保护、有限响应读取和 `inspiration_reviews.PriorityDecisionMetadataJson` SQLite 列；没有更改灵感正文、附件或现有优先级数据。没有调用真实 OpenAI / TypeSafe API。
- 验证：新增灵感与决策回归后，全量 Release 测试 1568/1568；Release 全解决方案构建 0 错误；`eng/Validate-Project.ps1` 通过。已有 WMC1506 / 测试 CS8602 警告，NuGet 漏洞索引另有 NU1900 网络提示。
- x64 / ARM64 自包含发布均通过版本、运行时、XBF/PRI、资源与 PE 架构门禁。安装器仅构建，未安装或运行：x64（82,461,382 字节，SHA-256 `4F63E948455374E7185645439E54FA7DAB84A6CFDE280D842D4DBF0A6346BD9C`）与 ARM64（77,599,889 字节，SHA-256 `CD6D058F8F741130A72BDFB146EEA6DC7AD45BD1A3E5D228CC59CFF174C54734`），FileVersion 均为 0.58.0.0。真实安装版 UI 与原生模型端到端行为未验收。

## v0.57.2 实现记录（2026-10-23）

- 技能页改为双卡片两栏布局：左侧合并搜索和筛选，工具栏突出“新建”、将刷新改为图标；右侧移除独立文件列表列，改用预览顶部文件下拉选择器。头部路径使用等宽胶囊和目录图标按钮，成功读取数量放在标题旁。
- 列表删除重复目录名，描述最多两行，状态改为紧凑标签，选中项显示主题色侧边条。详情页重排 Codex 开关说明，删除按钮增加危险色和回收站图标；Markdown 预览改为换行、内边距、低对比分割线，并隐藏合法 YAML front matter，将名称、描述、版本分别呈现在详情标题区。
- 保持 0.57.1 的筛选与选择状态修复、Codex 配置写入语义、技能文件读写边界与默认应用打开限制。
- 验证：WinUI 技能页回归 66/66（三次 Frame 导航），并在 1120×760 隔离窗口检查两栏布局、选择态、文件下拉框及版本徽章；全量测试 1527/1527；Release 全解决方案构建 0 错误，仅既有 WMC1506 与测试 CS8602 警告；项目版本门禁通过。NuGet 在线索引不可达时，Smoke 项目使用本机缓存依赖构建（有既有 NU1801 警告）；RID 恢复与安装包构建在沙箱外完成。
- x64 / ARM64 自包含发布均通过版本、运行时、XBF/PRI、资源和 PE 架构门禁；安装器均仅构建、未安装或运行：`artifacts/LLMGateway-Setup-0.57.2-x64.exe`（82,423,481 字节，SHA-256 `64D09D86D1A06909FB75DDD8067FCD3401F1D0840DAB520C7F55A492C903264E`）与 `artifacts/LLMGateway-Setup-0.57.2-arm64.exe`（77,609,366 字节，SHA-256 `1FC37C2DE216CA44DCAC21B9BB82CC68593F3CF4885662BA2F25998C71F00949`）；FileVersion 均为 0.57.2.0。
- 无数据库迁移、无技能存储或 Codex 配置格式变化；交互验收只使用隔离测试目录，未修改真实用户技能与 Codex 配置。

## v0.57.1 实现记录（2026-10-23）

- 修复点击主窗口“技能”后闪退：现场安装版 0.57.0.0 的日志记录 `SkillsPage.ApplySearchFilter` 空引用。XAML 设置 `FilterCombo.SelectedIndex=0` 时，后面的 `SkillsList` 尚未创建；搜索 / 筛选事件改为在 `InitializeComponent` 完成后订阅，不吞掉异常。
- 修复保存 SKILL.md 后详情消失：列表重新绑定会触发清空选择，保存路径现在使用技能快照并在内部刷新时抑制选择事件，恢复保存后的当前项和详情。
- 新增 `tests/LLMGateway.SkillsSmoke`，链接真实 SkillsPage XAML / code-behind、文件存储与渲染器；`eng/Validate-SkillsUi.ps1` 在独立进程的临时 USERPROFILE / CODEX_HOME 中执行 3 次 Frame 导航、54 项页面检查。旧代码先复现同一崩溃，修复后覆盖搜索、筛选、损坏条目、资源预览、保存选择保持、启停写入与无关配置保留。测试不打开真实 gateway.db。
- 验证：Release 全量 1527/1527；真实 WinUI 回归 54/54（3 次 Frame 导航）；x64 / ARM64 自包含发布、版本、运行时、XBF/PRI、资源与 PE 架构门禁通过。仅既有 WMC1506 与测试 CS8602 警告。
- 现场 x64 已通过安装器覆盖升级至 `D:\LLM Gateway\LLMGateway`，FileVersion 0.57.1.0；主 DLL SHA-256 与 x64 发布的 ReadyToRun 产物一致。实际主窗口技能入口打开、读取 46 个目录、搜索并预览真实技能、首页返回后再次进入均正常，升级后未出现新的未处理异常；8317 网关重新启动。托盘常驻开关恢复原来的开启状态。用户技能清单与 Codex 配置共 52 个已核对文件哈希无变化。技能编辑 / 启停写操作采用隔离测试目录验收；真实 Codex 重启后的技能采用行为未验收。
- 安装器：`artifacts/LLMGateway-Setup-0.57.1-x64.exe`（82,396,361 字节，SHA-256 `3C20DDF587CB346834A41C42D7E38E35E69A3DCCEE2269D03A54396406B4A533`）与 `artifacts/LLMGateway-Setup-0.57.1-arm64.exe`（77,569,987 字节，SHA-256 `D60CC226A698D0940C374B8DEC6FE1B54A97E6B2EEEA11E8FCACD138DC911F47`）；ARM64 仅构建，未运行。无数据库迁移、无配置格式变化。

## v0.57.0 实现记录（2026-10-23）

- 新增主窗口“技能”页，管理当前 Windows 用户 `%USERPROFILE%\.agents\skills` 中的用户级技能；支持搜索 / 状态筛选、元数据校验、Markdown 说明和资源预览（非文本资源需明确点击按钮打开）、`SKILL.md` 编辑 / 新建、本地目录导入导出、回收站删除与 Codex 启停。
- YAML front matter 使用 YamlDotNet 18.1.0；仅读取 `name`、`description` 和可选 `agents/openai.yaml` 显示元数据，保存仍保留原有 front matter、正文与未知字段。导入目录限制 2,000 个条目 / 256 MiB；扫描最多 500 个技能目录；资源预览限 256 KiB；不执行技能脚本、不跟随重解析点。导入和导出不覆盖已有目录。
- Codex 开关只修改当前技能对应的 `[[skills.config]]`，优先读 `CODEX_HOME\config.toml`，回退 `%USERPROFILE%\.codex\config.toml`。仅当前同一配置路径串行化；文件外部变化先比对 SHA-256；保留 UTF-8 BOM 和换行；已有重复或无效条目不自动修复。
- YamlDotNet 的 MIT 许可证随应用发布：`src\LLMGateway.App\ThirdPartyNotices\YamlDotNet-LICENSE.txt`。无数据库迁移。
- 验证：新增 24 项回归，全量 1527/1527 通过；App Release 构建 0 错误（仅既有 WMC1506；测试编译有既有 CS8602）；版本、资源、运行时、XBF/PRI 与 PE 架构门禁均通过。当前用户目录只读检查 46 个 skill：46 个有效、0 个无效；真实用户配置与已安装版本未修改。真实安装版 UI、Codex 重启生效与系统关联执行未验收。
- 安装器：`artifacts/LLMGateway-Setup-0.57.0-x64.exe`（82,425,738 字节，SHA-256 `D2B6C532AFDCA3D9D9BC4A0C456B5C2908DAD763D1494F36810676C6DDEEB1A7`）与 `artifacts/LLMGateway-Setup-0.57.0-arm64.exe`（77,588,506 字节，SHA-256 `A56B2BE8427FF06D6263C8624617AEF48E737DACD4B7AE5D7D50E165AA0FA95D`）；FileVersion 均为 0.57.0.0，仅构建，未安装、未运行。

## v0.56.9 实现记录（2026-10-23）

- 修复审查发现的五项问题：Codex JWT 伪造鉴权、Chat→Responses 截断伪造完成、尾随 usage 丢失、解释器脚本外部打开和磁盘根目录解析。
- `CodexClientTokenValidator` 只对回环请求认证：未过期 Token 必须精确匹配本机 `$CODEX_HOME/auth.json`（默认 `%USERPROFILE%\.codex\auth.json`）的当前 access token/账号，或已登记、可用且未过期的 Codex OAuth 凭据；文件限 1 MiB，只读、不刷新、不发网络请求。仅解析 JWT 不再授权；`CodexClientToken.GetAuthenticated` 从 HttpContext 获取已认证身份供 Responses / Chat 路由复用。缺失/损坏/仅系统凭据库时该来源拒绝，仍可用已登记 OAuth 凭据或 Local API Key。
- 普通 Chat→Responses 启用可信 finish 校验；无 finish 的 EOF / DONE 生成失败事件，逻辑记账 502。`collectTrailingUsage` 用于直连、竞争池及 Anthropic/Gemini 桥接，先记住 finish reason，再在 usage / DONE / 可信 EOF 生成唯一终结事件，保留 incomplete 与有效完成后可选尾部断连的兼容性。竞争池快照使用包含 usage 的完成事件。
- `ProjectFileAccessPolicy` 补齐解释器脚本阻止规则，文本预览不变；`Path.TrimEndingDirectorySeparator` 保留磁盘 / UNC 根路径，避免盘符相对解析。
- 验证：新增 35 项回归，全量 1503/1503 通过。无数据库迁移，无配置格式变化；真实用户配置与已有安装保持不动，真实上游、安装版 UI 和脚本系统关联点击未验收。

- Release 全解决方案构建 0 错误（仅既有 WMC1506；测试编译仍有既有 CS8602）；项目版本门禁与 x64 / ARM64 自包含发布的版本、运行时、XBF/PRI、PE 架构门禁均通过。
- 安装器：`artifacts/LLMGateway-Setup-0.56.9-x64.exe`（82,046,799 字节，SHA-256 `45AA69243F169CEE8346127018890AA1E6432F487580C3253B81A0647F81E30B`）与 `artifacts/LLMGateway-Setup-0.56.9-arm64.exe`（77,284,464 字节，SHA-256 `4A98D2262B1D8E241FCA89DFE436CF72B4922332BBA8827F17C6AAC663291751`）；FileVersion 均为 0.56.9.0，仅构建、未安装、未运行。

## v0.56.8 实现记录（2026-10-23）

- x64 / ARM64 安装包固定使用仓库内 `installer\ChineseSimplified.isl`（Inno Setup 6.5.0+，简体中文 `$0804` / 936）；MIT 许可证与来源固定为 `installer\ChineseSimplified.LICENSE.txt`、`installer\ChineseSimplified.SOURCE.md`。安装器只看仓库语言文件，不读取构建机 `Languages` 目录。
- `installer\LLMGateway.iss` 的完成页新增 `[Run] Filename: "{app}\LLMGateway.exe"; Description: "启动 Gateway"; Flags: nowait postinstall skipifsilent`，默认勾选，用户可取消；静默安装不自动启动。安装页任务文案改为中文。默认安装目录保持 `{localappdata}\Programs\LLMGateway`，未改用户现场目录。
- `eng\Build-Installer.ps1` 增加安装器契约门禁：语言文件及许可证必须存在、安装器只能声明一个简体中文语言定义、语言元数据必须为 `简体中文` / `$0804` / 936，且启动项必须保留 `nowait postinstall skipifsilent`。
- 验证：全量测试 1468/1468；x64 / ARM64 自包含发布、版本、XBF/PRI、运行时、资源与 PE 架构门禁通过；最小 Inno 编译验证语言和 [Run] 段落；独立 AppId 临时包静默安装成功且未启动；加入英文语言的反例被门禁拒绝。当前 Computer Use 不可用，真实安装向导中文截图和完成页默认勾选点击未验收；失败尝试曾因 `/DIR` 参数解析误落到现有安装目录，在 `clrjit.dll` 被占用时自动回滚，现有运行中的 0.56.7 文件与进程未改变。
- 安装器：`artifacts/LLMGateway-Setup-0.56.8-x64.exe`（82,032,958 字节，SHA-256 `63350C1FD57B94035A1F42CDF2B99EC55855075EF4441F3CBAB651BE4339070D`）与 `artifacts/LLMGateway-Setup-0.56.8-arm64.exe`（77,231,787 字节，SHA-256 `945A67180A9C4722A5A23AF8A89A9626946B5B5EF1B88B5CB036BFECF58E7EFF`）；FileVersion `0.56.8.0`，仅构建、未安装到真实目录、未运行。无数据库迁移、无请求路由与计费改动。

## v0.56.7 实现记录（2026-10-22）

- 修复复制带附图的灵感后，部分粘贴目标把 HTML 图片 `alt` 文件名拼入正文而出现多余“灵感图片.png”：`InspirationClipboardHtml.CreateDocument` 改为输出空 `alt`，不再把附件文件名放入可提取文本；HTML 的 Base64 内嵌图片、纯文本、RTF 内容与复制后的在审状态均保持不变。
- 新增现场文件名回归：`Clipboard_html_omits_generated_attachment_name_from_text_payload`，同时断言图片仍以 `alt=""` 内嵌；原 HTML 图片测试同步改为拒绝文件名，覆盖多附件与转义字符场景。
- 现场跟进发现空 `alt` 仍可能被扁平化为 `image`；HTML 富文本改为无 `<img>` 的备用 `data-image-src` 标记，不产生可见或可提取的图片占位词。RTF 仍承载真实内嵌图片，纯文本保持不变。
- 验证：定向 `InspirationContentTests` 37/37；全量 1468/1468；Release App / 嵌入式 Server 构建 0 错误（仅既有 WMC1506）；版本与环境门禁通过。无数据库迁移、无配置格式变化、无请求路由与计费改动。实际粘贴目标与已安装桌面验收待完成。
- 安装器：`artifacts/LLMGateway-Setup-0.56.7-x64.exe`（82,027,606 字节，SHA-256 `884382E4B376FC4B7B6B3F1E9D20303E97F4546328A8C55CC078617BC5131259`）与 `artifacts/LLMGateway-Setup-0.56.7-arm64.exe`（77,224,142 字节，SHA-256 `1A23BD9A3828891EA13BAFCC12CD9F1E60462A54660FF84D55BDD6A1AC25E614`）；仅构建，未安装、未运行。

## v0.56.6 实现记录（2026-10-22）

- 修复 Codex 完整 input、store=false、无 previous_response_id 时绕过同路由原生保真的问题。ResponsesConversationReplayStore 将普通回答的 reasoning 一并纳入既有有界原生附件；仅在同 Local API Key 分区、同 provider/model/endpoint/protocol/OAuth 账号路由下回传验证过的 opaque 状态。未知、过期、篡改或其他路由状态继续移除；旧状态淘汰不阻止新状态重新预热。portable 快照不包含 opaque 状态。
- 支持 session-id / thread-id / client_metadata / prompt_cache_key 的稳定标识提取，并接通直连、Chat 适配、竞争池和候选传输；同一请求的传输 / 鉴权重试复用同一标识。
- 原生 Responses 上游可在同路由保留已验证状态；无状态 CommandCode / SenseNova 与 Gemini OAuth 不误用原生保真。跨路由重建将本次 instructions 固定在前缀，仍不继承到后续快照。流式完成事件交付后即保存 provenance / replay，不等待上游 EOF；压缩摘要仍只在重写成 Gateway checkpoint 后保存。
- Responses↔Chat 对称保留缓存 key、retention 与两端共有的 options / 内容断点，明确拒绝无法等义映射的 Responses-only 语义（例如预热和请求级 12h→Chat；内容断点的 12h 可往返），不悄悄改变保留期。原生 Anthropic Responses 适配启用 ephemeral 缓存；服务端 Chat 适配在请求提供可识别的稳定会话标识（包括 cache key 回退）时启用同一默认策略，纯协议转换仍需显式启用。调用方可显式给出 5m / 1h cache_control，OpenAI key 不发送到 Anthropic，也不替代原生缓存参数。
- 统一读取 Responses input_tokens_details.cached_tokens / cache_write_tokens、output_tokens_details.reasoning_tokens 与 DeepSeek prompt_cache_hit_tokens。汇总命中率按配对已知样本计算；usage API 增加 CacheMeasuredInputTokens / CacheMeasuredReadTokens / CacheMeasuredAttemptCount / CacheMeasurementCoverage，侧边栏、首页和统计页 Tooltip 说明统计覆盖率。无数据库迁移，不回写历史用量。
- 验证：新增 28 项回归，全量 1467/1467 通过；真实 `codex-cli 0.163.0-alpha.11.1` 在独立 CODEX_HOME 与本地模拟上游完成两个用户轮次，无 previous_response_id 的完整请求中 reasoning 保留 1→1，JSON 语义一致，session / cache key 稳定。Release App 与嵌入式 Server 构建 0 错误（仅既有 WMC1506；测试编译仍有既有 CS8602）。版本门禁通过。
- 安装器：`artifacts/LLMGateway-Setup-0.56.6-x64.exe`（82033269 字节，SHA-256 `86F15AB3B7E399CC3F93C2DD58C55D1144EFCFF54C6D3E0BE886AC6AE0C7077B`）；`artifacts/LLMGateway-Setup-0.56.6-arm64.exe`（77267419 字节，SHA-256 `5F9C0B1D78DC597369CCB25AA85964653DE5F338B82979B5D2135E57894B5EC7`）；仅构建，未安装或运行；两包通过版本、运行时、资源与 PE 架构门禁。
- 真实用户配置与已安装网关保持不动；未发送真实上游模型请求，不声明缓存或额度改善百分比。竞争池保留 Chat 中间态，按实际候选分别缓存，不提供跨模型共享原生 opaque 状态。

## v0.56.5 实现记录（2026-10-22）

- 修复竞争池映射模型作为 Codex 子代理时报 `Unknown model 'Flash'`：目录端点与子代理选择器复用 `CodexModelIdAlias.ToCatalogSlug`，统一使用持久化映射 ID 对应的 `llmgw_id_*`。
- 连接和同步目录时，将完整且由网关管理的旧子代理公开名称 / 编码别名迁移为目录中的实际 slug；精确 slug 优先、歧义或缺失映射不猜测，跟随主代理、手动编辑和未接管设置保持不动。保留推理档位、原值与恢复锚点。
- 应用指定子代理模型前校验网关已连接且模型存在于本地目录，避免断开连接或目录过期时写入无法解析的模型；跟随主代理仍可独立应用。
- 验证：新增 10 项回归，全量 1439/1439 通过；Release App 与嵌入式 Server 构建 0 错误（仅既有 WMC1506 警告）。覆盖真实集成管理器的临时配置写入、刷新迁移、缺失模型拒写与精确恢复，以及 HTTP 目录与网关路由一致性。
- CLI 验证：真实 `codex-cli 0.163.0-alpha.11.1` 在独立 `CODEX_HOME` 中成功加载合并目录，迁移后的子代理 ID 与 CLI 解析出的 slug 精确一致；未调用真实上游。
- 安装器：`artifacts/LLMGateway-Setup-0.56.5-x64.exe`（82021352 字节，SHA-256 `B7B02F6410650D997424730B3CC6505134DF1FE4D03D4B0465D6F88631544543`）；`artifacts/LLMGateway-Setup-0.56.5-arm64.exe`（77242017 字节，SHA-256 `2074DF530D81EF3A9AD12AB6DCFB31D59DF79B5BE7430B679509FC03C34876D3`）；仅构建，未安装、未运行；两包均通过版本、运行时、资源与 PE 架构门禁。
- 无数据库迁移、无请求路由与计费变化。现场旧设置与目录缺失已只读确认；真实用户配置未修改，安装后需连接 / 同步并重启 Codex 验收子代理启动。

## v0.56.4 实现记录（2026-10-22）

- 修复 Codex 中使用竞争池映射模型时，文字或工具调用看似已完整输出后频繁报错 `stream disconnected before completion: stream closed before response.completed`：
  - 终结判定与管道排空：`RaceCandidateTransport.RewriteSseFrame` 增强对紧凑前缀 `data:` 与标准 `data: ` 的兼容，精准识别 `[DONE]`、`choices[].finish_reason` 以及 Responses 协议的 `response.completed` / `response.done` / `response.failed` / `response.incomplete`（支持 event 行与 data type 属性）。在终结帧已输出并冲刷（`HasDeliveredTerminal`）后，若上游连接在终结帧后断开或关闭抛错，`ProduceAsync` 正常完成 PipeWriter（`CompleteAsync(null)`）并避免向上抛出异常，下游消费者能够完整排空已缓冲的终结帧与响应内容；
  - 流循环即时收尾与状态保护：在 `RaceExecutionService.CopyWinningStreamAsync` 中转发并冲刷终结事件（`@event.IsDone` 或 `response.completed` 等）后即刻安全跳出（`break`），不再盲目阻塞等待上游 EOF 导致超时或捕获套接字关闭异常；标记 `outputSucceeded = true`，防止在流式已成功交付后清理落选/赢家候选通道时的异常将正常响应篡改标记为 502 `incomplete_response`；
  - 会话快照即时持久化：`RaceResponsesRelay.ChatToResponsesStream` 监听终结事件，在收到 `response.completed` 时立即触发 `OnCompleted` 持久化快照到 `ResponsesConversationReplayStore`，避免下游紧随其后的下一步工具调用或连续请求因竞争池清理尚未退出而查询不到上下文。
  - 协议适配器信任终结：`ResponsesChatCompletionStreamAdapter` 增加 `requireTrustedTerminal` 选项，并在 `CodexChatCompletionsAdapter` 中启用；在严格模式下若上游 Responses 流缺失有效终结完成事件即行失败，禁止伪造成功终止。
- 验证：定向竞争池与中继测试 38/38 全部通过（新增 `RaceCandidateTransportTests.Streaming_candidate_drains_terminal_event_when_producer_fails_after_terminal`、`Streaming_candidate_handles_compact_data_prefix_without_space`，以及 `RaceResponsesRelayTests.Streaming_saves_replay_snapshot_immediately_upon_completed_event`，并覆盖 `ResponsesChatCompletionStreamAdapterTests` 信任终结模式）；沙箱外全量测试 1429/1429 全部通过；`eng/Validate-Project.ps1` 门禁通过；App 与 Server Release 构建 0 错误（仅既有 WMC1506 警告）。
- 安装器：`artifacts/LLMGateway-Setup-0.56.4-x64.exe`（82,018,085 字节，SHA-256 `B08B821DBD83A6F1F2166BEE177597071D711B5FF9611272EA1115CF30B03856`）与 `artifacts/LLMGateway-Setup-0.56.4-arm64.exe`（77,217,779 字节，SHA-256 `1089084E06B1ABE7EBC6AEBD7034D1B524211D984E1B64E49A2A18635E5C30F4`）；仅构建，未安装或运行。两包均通过版本、运行时、资源与 PE 架构门禁。
- 无数据库迁移、无配置格式变化、无请求路由与计费改动。

## v0.56.3 实现记录（2026-10-19）

- 内置供应商 `Antigravity OAuth` 的用户可见名称统一改为 `Gemini OAuth`：供应商卡片（`ProviderCard.Name`）、详情页地址说明、OAuth 登录说明标题、连接测试结果、模型目录错误提示与侧边栏额度卡片均改用新名称。
- `SqliteGatewayConfigurationRepository.InitializeAsync` 新增幂等原地改名：仅当记录 `Id = provider-builtin-antigravity-oauth`、`Kind = AntigravityOAuth` 且名称仍精确等于旧名 `Antigravity OAuth` 时写入 `Gemini OAuth` 并更新 `UpdatedAtUtc`。用户改过的名称、其他同类供应商、OAuth 账号、ProviderModel、公开 ID 与路由均不变；该检查与既有 CommandCode 旧记录提升共用同一事务，无数据库迁移。
- 刻意保留 `ProviderKind.AntigravityOAuth`、`/admin/oauth/antigravity/*`、`antigravity_*` 错误码与 `Invalid Antigravity OAuth quota response` 等代码/协议标识，仅替换用户可见文案，避免影响已有 OAuth 凭据与下游兼容。
- 侧边栏灵感页 `InspirationPage.xaml` 底栏文案由“自动评审”改为“评审”、“查看归档”改为“归档”；`FooterAutoReviewSwitch`、`ArchiveButton`、评审队列与归档状态机不变。
- 测试：新增 `Initialize_renames_only_the_built_in_antigravity_provider_record` 与 `Initialize_does_not_overwrite_a_user_renamed_built_in_antigravity_provider`（覆盖内置改名、非内置同类不动、用户自定义名不覆盖）；定向 `SqliteGatewayConfigurationRepositoryTests` 12/12；沙箱外全量 1424/1424；`LLMGateway.App` Release 编译 0 错误（仅既有 WMC1506 警告）；版本门禁 0.56.3 / 0.56.3.0 通过。另以真实 `gateway.db` 的工作区副本种子化旧名后运行真实 `InitializeAsync`：旧名改为 `Gemini OAuth`，自定义名 `Custom Gemini` 保持不变。
- 安装器：`artifacts/LLMGateway-Setup-0.56.3-x64.exe`（82,019,852 字节，SHA-256 `A694D2C40CD803157885BDD3BA9985A8F7B154967987AB1825948CDE3570DFED`）与 `artifacts/LLMGateway-Setup-0.56.3-arm64.exe`（77,240,963 字节，SHA-256 `278EA464234F498B77E647B95DAA0878F0ABBDE8A7EB38CDAA7EF1D3291B2FBB`）；仅构建，未安装或运行。两包均通过版本、运行时、资源与 PE 架构门禁。
- 无数据库迁移、无配置格式变化、无请求路由与计费改动。真实安装版桌面点击验收待安装后进行。
## v0.56.2 实现记录（2026-10-18）

- 文件树图标改为按文件类型区分：新增纯逻辑分类器 `ProjectFileVisuals`（`ProjectFileCategory` 枚举 + 扩展名规则表 + 字形表），覆盖目录、Markdown、纯文本、源代码、配置、脚本、图片、PDF、Office 文档、表格、演示文稿、压缩包、字体、可执行/二进制、未知、链接、不可访问、显示更多共 18 类；`ProjectFileNode.Glyph` 与 `AccessibleName` 改为委托它。分类逻辑必须留在无 WinUI 依赖的文件里，因为测试项目以 `<Compile Include>` 链接 App 源文件且 TargetFramework 为 `net10.0`。
- 字形经字体 cmap 与像素哈希实测：18 个码位在 `Segoe Fluent Icons`（Win11）与 `Segoe MDL2 Assets`（Win10）中均存在且两两不同。`U+E7C3` 与 `U+E8A5` 同形，Markdown 改用 `U+E8A1`。刻意不显式设置 `FontIcon.FontFamily`：应用最低支持 Windows 10 1809，写死 Fluent 字体在该版本会退化为方框；两套字体都含全部码位是保持默认解析的前提。
- 新增文件树右键菜单：`FileTree.ContextRequested` 从 `OriginalSource` 沿 `VisualTreeHelper.GetParent` 上溯找 `TreeViewItem`，经 `TreeView.NodeFromContainer` 取节点，再按类型构建 `MenuFlyout` 并用 `ShowAt(target, FlyoutShowOptions{Position})` 定位。菜单只读，不提供删除/改名/移动，维持 0.56.0 的只读浏览契约。
- 菜单分支：目录为展开/折叠（按 `IsExpanded` 与子项可用性禁用）/在资源管理器中打开/复制完整路径/复制相对路径/刷新此目录；文件为打开（受 `CanOpenExternally` 约束）/预览（受 markdown/text/image 预览能力约束）/定位/复制完整路径/复制相对路径/文件信息；链接仅复制相对路径；不可访问节点全部禁用并显示 `Status` 原文；显示更多等价于点击。被禁用项一律设置 Tooltip 说明原因。
- 安全边界：命令点击时以 `ProjectFileEntry`（不可变 record）快照重新经 `ProjectFileAccessPolicy.ResolveForRead` 校验，绝不缓存弹出时的路径或 `TreeViewNode` 引用（容器会被虚拟化回收）。抽出的 `TryResolveFullPath` / `CopyTextToClipboard` / `OpenEntryExternallyAsync` / `RevealEntryAsync` 同时被预览页复用，顺带修复 `PreviewCopyPathButton_Click` 此前 `Path.Combine` 自行拼接、未走访问策略的既有不一致。
- 验证：全量测试 1422/1422（新增 68 项：`ProjectFileVisualsTests` 46 项与 `ProjectFileContextMenuTests` 22 项）；Release 编译 0 错误（仅既有 WMC1506 警告）。独立 WinUI 验证窗口（`artifacts/sidebar-files-smoke/`，样本目录 `artifacts/sidebar-files-smoke-samples/`）以 26 个真实多类型文件确认逐类图标正确且互不相同；真实右键验证目录菜单（“折叠”禁用）、脚本菜单（“打开”禁用）、纯文本菜单（“打开/预览”可用）、“文件信息”对话框（显示类型与大小）与“展开”命令（`src` 真实展开）；整个会话无未处理异常。
- 安装器：`artifacts/LLMGateway-Setup-0.56.2-x64.exe`（82,035,193 字节，SHA-256 `5E0071B727315FA9F267F1C7DA87A4AD13A7F1B9F4D78B9B0BFFB7EB02B23DDB`）与 `artifacts/LLMGateway-Setup-0.56.2-arm64.exe`（77,189,520 字节，SHA-256 `054EEF168D17C7E895E5F55E496109B7C83B643928AB9BD951980BA29BBFA7AD`）；仅构建，未安装。两包通过版本、运行时、资源与 PE 架构门禁。
- 未验证：真实 0.56.2 安装版桌面点击、320 DIP 窄窗口与多 DPI。无数据库迁移、无配置格式变化、无请求路由与计费改动。

## v0.56.1 实现记录（2026-10-18）

- 修复安装 v0.56.0 后点击侧边栏“文件”标签立即闪退。根因：`SidebarFilesPage.xaml` 的 `TreeView.ItemTemplate` 把 `x:DataType` 声明为 `local:ProjectFileNode`，但文件树使用 `RootNodes` 模式，WinUI 传给模板的数据是 `TreeViewNode`；生成的 x:Bind 代码在 `ProcessBindings` 中直接执行 `IInspectable → ProjectFileNode` 强转，抛出未处理的 `InvalidCastException` 并终止进程。现场日志 `%TEMP%\LLMGateway-app.log` 在 2026-10-18T04:50:51 记录到该栈。
- 修复：模板 `x:DataType` 改为 `TreeViewNode`，三处绑定改为 `((local:ProjectFileNode)Content).AccessibleName / Glyph / Name`。`TreeViewNode.Content = new ProjectFileNode(...)`、展开加载、预览与导航逻辑均未改动，无新增控件或状态，`Content` 类型不匹配时仍按原路径抛出，不静默吞错。
- 验证：沙箱外全量测试 1354/1354 通过；Release 编译 0 错误（仅既有 WMC1506 警告）。另编译独立 WinUI 验证窗口（`artifacts/sidebar-files-smoke/`，复用真实 `SidebarFilesPage.xaml` + `.cs`），以真实项目目录完成“渲染根条目 → 展开 `eng` → 打开 `Build-Installer.ps1` 只读预览 → 返回文件树”，全程无未处理异常。
- 安装器：`artifacts/LLMGateway-Setup-0.56.1-x64.exe`（81,994,810 字节，SHA-256 `C7A8A4F2C3C8D48A788E12FEB21FE01CFBDED8EB421F28727876CBD4F6D782B3`）与 `artifacts/LLMGateway-Setup-0.56.1-arm64.exe`（77,190,360 字节，SHA-256 `BA4AD6291BE29057EDB3A9D68F67C1F6C3BB602FA0DF888E058441F072F39CF1`）；仅构建，未安装。两包通过版本、运行时、资源与 PE 架构门禁。
- 未验证：真实 0.56.1 安装版的桌面点击、320 DIP 窄窗口与多 DPI 现场表现。无数据库迁移、无配置格式变化、无请求路由与计费改动。

## v0.56.0 实现记录（2026-10-18）

- 侧边栏新增“文件”标签并被纳入共享导航状态：标签顺序“灵感｜文件｜成本”，文件树为一级页、文件预览为二级页；`SidebarHeaderState` 现有返回按钮继续复用，未为文件页引入新的 HeaderAction。
- 新增 `LocalProjectFileSource` 与 `ProjectFileAccessPolicy`：目录按展开加载，单目录快照 10,000 项、首批 200 项、树节点 2,000；文本读取 256 KiB、展示 65,536 字符、图片编码 20 MiB；拒绝绝对路径与 `..` 越界，跳过链接和重解析点；编码不支持时回退文件信息页，不猜测 GBK。
- 新增 `ProjectFileShellService`：仅对文本、代码、图片、PDF、Office 和压缩文件走 Windows 默认应用，可执行文件、脚本、快捷方式与未知类型只允许复制路径或资源管理器定位。
- 项目一致性接入 `TrySelectProjectAsync`：项目选择、添加、解绑、删除与启动恢复统一经此入口；灵感页的未保存内容、编辑页和合并生成保护继续生效；设置保存失败只提示、不回滚。文件页状态按项目代次失效，避免旧项目结果覆盖新项目。
- 验证：新增 27 项定向测试（`ProjectFileAccessPolicyTests`、`LocalProjectFileSourceTests`、`SidebarFilesSessionTests`、`SidebarProjectSelectionTests`）；全量 1354/1354 通过；Debug / Release 编译 0 错误（仅既有 WMC1506 警告）。无数据库迁移、无配置格式变化、无请求路由与计费改动。
- 安装器：`artifacts/LLMGateway-Setup-0.56.0-x64.exe`（78.2 MiB，SHA-256 `C9D1C83630EC818D83D3CE7A03445B59E977946EB98D0C75858A4F46995CC5EB`）与 `artifacts/LLMGateway-Setup-0.56.0-arm64.exe`（73.6 MiB，SHA-256 `7ED42EA23E757562A01BB31C6B370591D3CAC8BA0F35536341914540FD632C5F`）；仅构建，未安装。两包通过版本、运行时、资源与 PE 架构门禁。
- 未验证：真实桌面窗口点击、320 DIP 窄窗口、多 DPI、大目录与图片解码现场表现。安装器生成不等于已安装或已验收。

## v0.55.6 实现记录（2026-10-17）

- 修复在 Codex 等客户端使用竞争池模型时，下游已成功接收完整输出但请求日志仍显示为“✓取消”（499）或失败：
  - 根因分析：在流式输出写入或下游接收完整终止块（如 `[DONE]`）后，下游客户端（如 Codex）可能立即主动断开连接；此前在清理落选候选任务期间，`context.RequestAborted` 会触发并将完成的请求误判为 `clientCancelled = true`，从而把成功的 200 请求篡改为 499 取消状态。
  - 修复方案：在 `RaceExecutionService` 中引入 `outputSucceeded` 交付完成标志，仅在输出尚未成功且发生主动断开时记录 `clientCancelled`；在 `CopyWinningStreamAsync` 流式复制中遇到客户端在终止块后主动断连时安全退出，杜绝流式成功交付后因下游关闭连接导致正常请求被误判为客户端中途取消。
- 验证：新增竞争池流式输出完成后客户端断开连接记账回归测试；全量 1327/1327 测试全部通过；版本门禁 0.55.6 / 0.55.6.0 通过。无数据库迁移、无配置格式变化。

## v0.55.5 实现记录（2026-10-16）

- 优化灵感评审模型的优先级打分体系：解决因系统提示词中 P0 门槛过窄（仅限定为“紧急阻断、安全/数据风险或必须立即处理的问题”）导致常规重大业务/架构灵感几乎不可能被评为 P0 的问题。
- 在 InspirationReviewPromptBuilder 的提示词规范中，将分级标准调整为：
  - P0：核心主干功能、关键基石架构、紧急阻断或严重安全/数据风险；
  - P1：高影响/高价值且应优先进入近期计划的重要需求；
  - P2：有明确价值、可按正常计划实施的常规需求；
  - P3：低紧迫度、体验改善、探索性或可延后的想法。
- 引导模型综合依据灵感定位、影响范围和实际价值客观评级，使重大主线与核心基石架构需求能合理获得 P0 评分，兼顾系统阻断性缺陷评级。
- 验证：定向测试 4/4、灵感全链路 65/65；沙箱外全量 1326/1326 全部通过；Release 构建 0 错误（仅既有 WMC1506 警告）；版本门禁 0.55.5 / 0.55.5.0 通过。无数据库迁移、无配置格式变化。
## v0.55.4 实现记录（2026-10-16）

- 修复“模型选择器”页面中点击“识图模型”卡片的下拉菜单（`VisionModelCombo`）时，若点击位置靠右（如右侧 Padding 或 DropDownGlyph 下拉箭头）会误触发外层卡片的 `Tapped` 事件弹出“MCP 客户端配置”弹窗，从而打断下拉框展开的问题。
- 根因分析：外层卡片 `Border` 注册了 `Tapped="VisionModelCard_Tapped"`，此前依赖“内部控件不冒泡 Tapped”的假设；而在 WinUI 3 中，`ComboBox` 虽在内部处理了展开交互，但手势系统派发的 `Tapped` 路由事件在未被子元素消费（或右侧图标只读）时会沿可视树冒泡到卡片 `Border`，导致打开 MCP 模态弹窗使下拉菜单失焦关闭。
- 修复方案：
  - 在卡片处理函数 `VisionModelCard_Tapped` 中增加 `IsInsideInteractiveControl` 守卫，使用 `VisualTreeHelper` 向上回溯点击源 `e.OriginalSource`；若其祖先链中包含 `ComboBox`、`ToggleSwitch`、`ButtonBase`、`TextBox` 等交互控件，立即退出，不触发卡片动作。
  - 在 XAML 中为 `VisionModelCombo` 和 `McpEnabledSwitch` 显式添加 `Tapped="InteractiveControl_Tapped"` 并设置 `e.Handled = true`，在控件层阻断正常冒泡。
  - 提取可复用纯逻辑规则 `CardInteractiveRules`，新增单元测试覆盖常见控件类型判定与可视树祖先链检测。
- 验证：定向 19/19；沙箱外全量 1326/1326 全部通过；Release 构建 0 错误（仅既有 WMC1506 警告）；版本门禁 0.55.4 / 0.55.4.0 通过。无数据库迁移、无配置格式变化。

## v0.55.3 实现记录（2026-10-16）

- 修复连接 Codex 后 `gpt-6.1-sol` 在模型菜单缺少左上角 Fast/加速入口。根因有两层：桌面已升级到 CLI 0.162 并内置 `gpt-6.1-sol`，但 `CodexModelCatalogSyncService.FindCodexCli` 按 PATH 优先命中 0.157.1 旧 CLI，该旧 bundled catalog 没有该 slug；合并器随后走 `CreateRoutedModel` 克隆路径并清空 `service_tiers` / `additional_speed_tiers`，Codex 因而不渲染 Fast 按钮。`gpt-6-luna` 命中原生行，所以保留入口，与截图一致。
- `/v1/models/codex` 为 Codex OAuth 第一方 Fast 能力模型输出 `service_tiers=[{id:"priority",...}]` 与 `additional_speed_tiers=["fast"]`；显式开启 `UseFastMode` 的模型也声明 Fast，未知/Daybreak slug 仍不声明。第三方与 OAuth 非第一方模型保持空数组。
- `CodexModelCatalogMergeBuilder` 克隆路由模型时改为采用网关声明的 Fast 元数据并去重；网关未声明时仍写空数组，不继承模板声明。`CodexModelCatalogSyncService` 改用 `CodexCliLocator`，优先级为 `CODEX_CLI_PATH` → LocalAppData 最新 hashed CLI → PATH → 标准安装路径，修复旧 PATH 覆盖桌面新 CLI 的问题。
- 目录元数据只决定 Codex 菜单入口；请求是否实际使用 `service_tier="priority"` 仍取决于 Codex 菜单选择或模型 `UseFastMode`，未静默修改用户计费行为。无数据库迁移、无配置格式变化。
- 验证：定向 24/24；沙箱外全量 1307/1307；Release 全解构建 0 错误（仅既有 WMC1506 与测试 CS8602 警告）；版本门禁 0.55.3 / 0.55.3.0 通过。x64 / ARM64 安装器均通过版本、运行时、资源与 PE 架构门禁：`artifacts/LLMGateway-Setup-0.55.3-x64.exe`（SHA-256 `0998B79EE2E9AD52DBA27D321DD1C79308E7A2DBD22BEBBDB7C4B2C806B89853`）与 `artifacts/LLMGateway-Setup-0.55.3-arm64.exe`（SHA-256 `13F5120649C1B21900A566489886E10013574ABA73A44E98D6DCA93EA7E11C3A`）；仅构建，未安装，真实模型菜单验收待安装后进行。

## v0.55.2 实现记录（2026-10-15）

- 修复供应商详情页点击“获取模型 / 添加模型”后闪退：`ShowProviderModelImportDialogAsync` 的 `FetchIntoListAsync` 在 CommandCode 目录分支对 `CommandCodeModelCatalogClient.FetchCatalogAsync` 使用了 `.ConfigureAwait(false)`，网络返回后续体在非 UI 线程继续，随后写 `modelList.Items`、`statusText.Text` 以及 `finally` 里的 `recoverButton.Visibility`，抛 `COMException 0x8001010E (RPC_E_WRONG_THREAD)` 未处理异常退出。
- 现场日志 `%TEMP%\LLMGateway-app.log` 在 2026-10-15T14:33–14:35 连续记录三段相同栈：`UpdateRecoveryButton` → `FetchIntoListAsync` → `ShowProviderModelImportDialogAsync`。
- 移除该分支的 `.ConfigureAwait(false)`，续体保持 UI 线程；网络请求仍是异步共享 `HttpClient`，不改变目录协议、导入去重或 OAuth 恢复流程。无数据库迁移、无配置格式变化。
- 审计确认其余 `ConfigureAwait(false)` 均位于数据层或不访问 XAML 的方法；本路径是唯一在 UI 续体中访问控件的调用点。
- 验证：Release 构建 0 错误（首次全量编译仅保留既有 WMC1506 警告）；沙箱外全量 1301/1301 通过；版本门禁 0.55.2 / 0.55.2.0 通过；x64 / ARM64 安装器及版本、运行时、资源、PE 架构门禁均通过。安装版真实点击验收待完成。

## v0.55.1 实现记录（2026-10-15）

- 修复 CommandCode 免费模型在响应头前断连（`ResponseEnded`）时直接 502：传输级有界重试从“仅 DeepSeek-V4.1-Flash”扩展到全部 CommandCode 模型，继续复用单请求最多 3 次发送预算与 1s / 2s 退避。
- 瞬态空 `code` 的 `invalid_request_error` 400 重试边界保持不变，仍只对 `deepseek/deepseek-v4.1-flash` 生效；其他 CommandCode 模型 400 原样返回。无数据库迁移。
- 现场核验：`inclusionai/ling-3.1-flash:free` 已被 CommandCode 官方退役，直连返回 403 并提示改用 `inclusionai/ling-3.1-flash`；`poolside/laguna-s-2.1-free` 当时返回上游 429；`stealth/glyph-cluster:free` 与 `meta/muse-spark-1.3-contributor` 返回 200。免费模型清单会动态变化，不能把历史 ID 视为永久可用。
- 验证：定向 CommandCode 回归 16/16；沙箱外全量 1301/1301；Release 构建通过。真实用户会话与 WinUI 验收仍需在安装本版后确认。

## v0.55.0 实现记录（2026-10-15）

- 将 OpenAI 额度保护从一个布尔开关扩展为同一折叠入口下的总开关、5 小时剩余额度阈值和周剩余额度阈值；两个窗口分别比较，任一低于自己的阈值即拦截，逻辑关系为或。阈值为 `0` 时关闭该窗口保护，恰好等于阈值放行。
- 新增 `CodexQuotaProtectionSettings`、`CodexQuotaProtectionRules`，执行器不再硬编码 `3%`；优先按 `WindowMinutes`（300 / 10080）识别窗口，旧快照缺少分钟数时按主/次位置回退且每个位置最多消费一次。
- 新增配置键 `Codex.QuotaProtection.FiveHourThresholdPercent` 与 `Codex.QuotaProtection.WeeklyThresholdPercent`，保留 `Codex.QuotaProtectionEnabled`；缺失值默认 `3% / 3%`，非法值回退默认并记录警告，三个设置原子保存并热重载，无数据库迁移。
- 验证：定向额度规则与执行器回归 29/29；沙箱外全量 1299/1299；Release Server 与 App 构建 0 错误（仅既有 WMC1506 警告）。x64 / ARM64 安装器及版本、运行时、资源、PE 架构门禁均通过：`artifacts/LLMGateway-Setup-0.55.0-x64.exe`（SHA-256 `647385217EB40C25FA3DBEFC6EA13AE57EC819C2263D1732AA6E395A76E95091`）与 `artifacts/LLMGateway-Setup-0.55.0-arm64.exe`（SHA-256 `A2D4E62776FE6F224B268C5D82673E170EB242AEB60183D659E0DE5E5A6722BD`）；真实 WinUI 折叠菜单待安装后验收。

## v0.54.3 实现记录（2026-10-15）

- 修复 Responses 协议竞争池下游调用成功后请求日志显示“未调用上游”：`ResponsesEndpoint` 在将 race 请求转交 `RaceResponsesRelay` 后，外层 `finally` 仍以同一 `TraceIdentifier` 写入一条 `Attempts=[]` 的普通 Responses 记录；SQLite 按 RequestId 覆盖时会删除 `RaceExecutionService` 已写入的真实候选 attempts。
- 在 `RaceExecutionService` 完成或拒绝记账后设置请求上下文标记，`RaceResponsesRelay` 传递该标记，`ResponsesEndpoint` 据此跳过重复记账。Chat Completions、Anthropic Messages 原有 race 记账路径不变；无数据库迁移。
- 验证：新增 SQLite 覆盖回归与 Responses 竞争池端到端 attempts 回归；沙箱外全量 1282/1282 通过，沙箱内唯一 OAuth 回环 HttpListener 权限项需在沙箱外执行。Release Server 构建 0 错误；x64 / ARM64 安装器及版本、运行时、资源、PE 架构门禁均通过。
- 安装器：`artifacts/LLMGateway-Setup-0.54.3-x64.exe`（SHA-256 `B4EEA845C159684476C6F7A8F662DC0F63766B7B89AF5E80E030D18C39403243`）与 `artifacts/LLMGateway-Setup-0.54.3-arm64.exe`（SHA-256 `75AEA4C248559AB393BFDA4038B36ED8E2D4A8C32AFAEA7E11354EE8444E995C`）；仅构建，未运行或安装，真实 WinUI 请求日志页面待安装后验收。

## v0.54.2 实现记录（2026-10-15）
- 修复使用 CommandCode 供应商调用 DeepSeek-V4.1-Flash 时因响应头到达前连接中断（ResponseEnded）导致网关报 502 错误：在 `OpenAiCompatibleUpstreamClient` 中引入结构化 `ResponseEnded` 判定，在共享最多 3 次发送预算内支持最多 2 次有界延迟重试（1s、2s），仅对目标模型生效。
- 修复 CommandCode 请求规范化中保留 Codex 私有元数据字段导致上游拒收的问题：在 `CommandCodeRequestPolicy.NormalizeResponsesRequest` 中剥离 `internal_chat_message_metadata_passthrough`。
- 修复普通 Responses 调用的尝试记账缺陷：`ResponsesEndpoint.ForwardAsync` 无论异常与否均在 `finally` 中回填已收集的尝试；普通分支统一复用 `CodexUsageAttemptMapper.Map` 将各轮耗时、状态和失败原因完整记入 UsageLedger，消除多轮调用被合并为单条假象的缺陷。
- 验证：全量测试 1280/1280 通过；项目与版本门禁 0.54.2 (0.54.2.0) 通过；无数据库迁移。
- 新增双架构发布：`eng/Build-Installer.ps1` / `eng/Publish-App.ps1` 支持 `-Architecture x64|arm64`，分别发布 `win-x64` 与 `win-arm64` 自包含应用；`Validate-Project.ps1` 按目标架构校验 `LLMGateway.exe`、`coreclr.dll`、`e_sqlite3.dll` 的 PE Machine，Inno 使用 `x64compatible` 或 `arm64` 架构门。已构建 `artifacts/LLMGateway-Setup-0.54.2-x64.exe`（81,929,286 字节，SHA-256 `31A539941B29F82AE163C60549D821D4EB37A9A7336902F611335CE67AAD2C08`）与 `artifacts/LLMGateway-Setup-0.54.2-arm64.exe`（77,116,775 字节，SHA-256 `BC2A491273BE8A8DA806E84AF447F47E6F6E641539F40DDE6E393C12A2D5B30D`）；仅构建，未运行或安装，ARM64 真机验收待完成。
## v0.54.1 发布记录（2026-10-15）

- 用户指定将产品版本提升至 0.54.1；功能行为沿用 0.53.11，包含竞争池调用日志池名/供应商/模型标题与侧边栏合并选择按钮状态修正。
- 验证：全量测试 1279/1279；应用 win-x64 自包含发布、XBF/PRI/.NET Runtime 门禁和版本门禁通过。编译有 1 条既有 WMC1506 与 3 条既有 CS8602 警告。
- 安装器 `artifacts/LLMGateway-Setup-0.54.1.exe`（81,889,367 字节，FileVersion 0.54.1.0，SHA-256 `4789FB55B016652192257EEC820F00DBD72533CC107A00BFDF09A662EFBC9B6E`）；仅构建，未运行或安装。
- 本地仅保留当前版 0.54.1 与上一版 0.53.11 安装包；0.53.10 旧包已按保留规则清理。

## v0.53.11 修正记录（2026-10-15）

- 首页最近请求与调用日志的竞争池卡片标题改为 `(竞争池名称)供应商/模型`，名称按本次实际尝试解析；重试按供应商模型身份去重，保留首次尝试顺序，标题不再标注赢家，阶段与赢家状态保留在 Tooltip。
- 竞争池映射经公开模型 ID、编码别名或稳定别名解析到 `RacePoolId`，再读取池名；缺少池、供应商或模型配置时使用“未知竞争池 / 未知供应商 / 未知模型”。零次尝试显示 `(池名)未调用上游`，不从当前池配置虚构模型。普通直连调用行为不变。
- 同版合并 v0.53.10 侧边栏按钮状态修正；无数据库迁移。
- 验证：日志标题定向 13/13、全量 1279/1279；Release 全解构建 0 错误（1 条既有 WMC1506 与 3 条既有 CS8602 警告）；版本门禁通过。沙箱内测试宿主挂起，沙箱外全量通过。真实 WinUI 窗口未安装本版验证；已有同名 0.53.11 安装包保留且未覆盖。

## v0.53.10 修正记录（2026-10-13）

- 用户反馈 0.53.9 未达设计目标。代码核查发现进入二级页会清空窗口缓存的取消按钮状态，返回列表未重新读取页面仍激活的选择模式；改为通过 `SidebarHeaderState.Resolve` 直接推导，图标、点击与悬停共用同一规则。
- 项目菜单异步刷新使用请求代次，进入选择、切换标签或关闭菜单使旧回调失效；`ShowProjectPicker` 检查当前状态。新增按钮规则回归测试。
- 0.53.9 文档所述返回恢复行为未经过真实验收，不能视为现场已实现；上一轮仅改源码，未生成或安装 0.53.9 安装器。真实桌面验收仍待完成，本轮 computer-use 的 node_repl 不可用。
- 无数据库迁移，不改合并生成和数据存储。
- 验证：Release 全解构建 0 错误（4 条既有警告）；沙箱内测试宿主连接超时，沙箱外全量 1276/1276 通过，含新增 16 项按钮状态与菜单代次规则测试。0.53.10 安装器及版本/运行时/资源门禁通过，未安装；真实窗口验收受阻，未提交或推送本轮修改。

## v0.53.9 实现记录（2026-10-12）

- 侧边栏灵感窗口：进入合并选择状态后右上角按钮由项目菜单图标切换为关闭图标（提示/无障碍名称“取消选择状态”），点击调用页面 `CancelMergeSelection()` 清空勾选并退出选择模式；退出后恢复项目菜单。
- `InspirationPage` 新增 `MergeSelectionStateChanged` 事件、只读 `IsMergeSelectionActive` 与公共 `CancelMergeSelection()`；通知统一挂在 `UpdateMergeSelectionBindings()`，覆盖进入/取消选择、勾选变化、列表刷新与工作区切换。合并结果页仍为二级页返回箭头，返回列表后若仍在选择模式自动恢复取消按钮；生成中忽略取消。
- `InspirationWindow` 按“二级页返回 > 取消选择 > 项目菜单”三态更新图标/Tooltip/AutomationProperties；选择模式下悬停不打开菜单，异步刷新完成后复核层级与选择状态防迟到回调弹出。
- 仅 UI 状态联动，不改合并提示词、数据持久化与导航契约；无数据库迁移。Release 全解编译 0 错误（仅既有 WMC1506/CS8602 警告）；全量测试 1260/1260（沙箱内唯一失败为 OAuth 回环 HttpListener 权限项，沙箱外复跑 4/4 通过）；版本门禁 0.53.9 / 0.53.9.0。真实 WinUI 桌面验收待安装后进行。

## v0.53.8 实现记录（2026-10-11）

- 竞争池请求日志与首页最近请求不再显示 `Review` 等下游映射 ID，改为从 `UsageAttempt` 读取本次实际参与的上游模型 ID，按首次出现顺序去重列出，并在赢家后标注“胜出”；全部失败或取消时不伪造赢家。
- `RequestLogModelText` 增加竞争池识别、标题解析和悬浮明细：优先用 `PoolStage`，兼容 `Kind = Race`、显式/编码/稳定别名；无尝试时显示“无上游尝试”，不从当前池配置补齐未启动模型。两处日志模板改为受约束的换行标题，详细提示展示供应商、阶段、状态和重试轮次。
- 无数据库迁移、无请求/记账字段变化。定向 25/25、全量 1260/1260，App Release 编译 0 错误（仅既有 WMC1506 警告）；版本门禁 0.53.8 / 0.53.8.0 通过。真实 WinUI 窄窗口与悬浮验收待安装后进行。

## v0.53.7 实现记录（2026-10-10）

- 修复“选择模型”弹窗在软件窗口高度较矮时底部内容不可达的问题：`RacePoolModelPickerDialogAsync` 的内容区从纵向 `StackPanel` + 列表固定 `MaxHeight = 520` 改为四行 `Grid`（搜索、提示、列表星号行含 `MinHeight = 96`、导入行），导入下拉框与按钮合并进同一自动高度行；新增 `UpdateContentHeightBudget`，按 `XamlRoot.Size.Height` 扣除约 220 DIP 弹窗装饰预算得到内容区上限（下限 240 DIP），并订阅/退订 `XamlRoot.Changed` 使弹窗打开期间调整窗口高度实时生效。
- 只改选择器布局与尺寸监听，不改候选过滤、勾选状态、OpenAI OAuth 添加与导入往返流程；无数据库迁移。定向竞争池 62/62 通过。真实 WinUI 桌面短窗口验收待安装后进行。

## v0.53.6 实现记录（2026-10-10）

- 修复竞争池模型不能添加 OpenAI OAuth（CodexOAuth）供应商模型的问题。根因不是准入规则（`RacePoolUiRules.IsSelectableForRacePool` 一直允许 CodexOAuth），而是流程缺口：
  - 选择器把不可选候选整体隐藏，未导入/已停用/已在池中的模型看起来都像"不存在"；现改为全部展示、无效项禁用勾选并显示状态原因；
  - 勾选状态原先随对话框销毁，进入"从供应商导入模型…"再返回即丢失；新增 `RacePoolPickerSelectionState` 跨重建保留，并在重开时按最新快照 Reconcile 且提示被移除项；
  - OpenAI 模型目录独立授权（SIWC）流程此前无任何 UI 调用入口；导入窗现按 `OAuthModelCatalogException` 结构化错误码显示"完成账号登录 / 完成 OpenAI 模型目录授权"恢复按钮，关闭导入窗后复用既有 `StartOAuthBrowserLoginAsync(modelCatalogOnly:)` 浏览器流程，以恢复后的目录重新查询为成功依据；取消授权不写成员；
  - `AddMembersAsync` 保存前用最新快照复核存在/启用/供应商可用/非退役/未重复，任一项失败整批拒绝且不落库；退役 SenseNova 过滤统一为 `RacePoolPickerCatalog.IsRetiredSenseNovaBuiltIn`。
- 无数据库迁移；不改 SIWC/旧目录回退、OAuth 凭据存储、竞争执行与拖拽链路。定向 62/62，全量 1255/1255 通过；Release 全解 0 错误（仅既有 WMC1506 警告）；版本门禁 0.53.6 / 0.53.6.0 通过。真实 WinUI 桌面验收待安装后进行。

## v0.53.5 实现记录（2026-10-08）

- 修复连接 Codex 后使用第一方模型 Prompt Cache 被破坏导致额度消耗暴涨 5 倍的问题：
  - 第一方同路由原生保留：在 `ResponsesConversationReplayStore.PreparePortableRequest` 中引入 `preserveNativeIfSameRoute`，当连续请求属于同一第一方路由（`CodexOAuth`）时短路跳过破坏性的历史展开与指令插队，完整保留客户端增量请求结构与 `previous_response_id`，彻底恢复 OpenAI 上游原生 KV Cache / Prefix Cache 100% 复用；
  - 稳定会话亲和性透传：在 `ResponsesEndpoint`、`CodexResponsesExecutor` 和 `CodexResponsesClient` 中提取下游客户端传入的稳定会话头（`session_id`、`sessionId`、`x-session-id`、`x-conversation-id` 或请求体标识），消除每请求无脑生成新 GUID 的破坏性行为，保持集群会话亲和性；
  - 跨模型切换无缝兼容：当发生跨模型切换（如第一方切至第三方）时，语义历史快照依然完整展开回放，保持模型平滑互切能力。
- 无数据库迁移。新增第一方会话透传与同路由 `previous_response_id` 保留单元测试；定向 37/37，全量 1242/1242 通过；版本门禁 0.53.5 / 0.53.5.0 通过。

## v0.53.4 实现记录（2026-10-07）

- 修复连接 Codex 后模型因改名或历史映射变动报 404 及竞争池频繁重连与 502 的问题：
  - 稳定身份别名体系：ExposedModel 新增只读 StableId 贯穿持久化与内存目录；CodexModelIdAlias 引入 llmgw_id_<StableId> 稳定 Slug 生成与解析；CodexModelCatalogEndpoint 导出稳定 Slug，解耦展示名与路由；GatewayCatalog 新增稳定 Slug 优先解析，即使供应商/模型改名也能稳定正确定位。
  - 竞争池异步清理解耦：RaceExecutionService.SelectStageAsync 在选出赢家后，立即解除阻塞向下游交付输出，将输家任务的取消与回收从首字节关键路径剥离，彻底消除慢候选拖垮首包延迟的问题。
- 无数据库迁移。新增 2 项稳定 Slug 单元测试；定向 10/10，全量 1239/1239；Release 全解 0 错误；版本门禁 0.53.4 / 0.53.4.0 通过。
## v0.53.3 实现记录（2026-10-07）

- 修复连接 Codex 后调用第一方模型（如 6.1 Sol / gpt-6.1-sol）因上游连接在响应头到达前提前断开（`ResponseEnded`）导致网关直接返回 502 并触发 Codex 客户端 5 次连续重连的问题：在 `CodexResponsesExecutor` 中引入请求级发送预算（单请求上限 3 次，1s、2s 退避），识别 `HttpRequestException` 与 `HttpIOException` 中的 `ResponseEnded`，仅在响应头到达前自动有界重试。
- 401 Unauthorized Token 刷新与传输重试统一受单请求最多 3 次发送预算约束，防止重试扩散；竞争池候选调用显式禁用传输重试，避免影响竞争选择行为；流式已开始向下游交付字节后禁止重试重放。
- 新增 `CodexExecutionCapture`、`CodexTransportException` 与 `CodexUsageAttemptMapper`：将各轮发送尝试（耗时、状态码、失败原因）完整记入 `UsageLedger`，仅将最终成功轮次标记为 `IsWinner`，使第一方请求审计与诊断信息完整透明。
- 无数据库迁移。定向 13/13，全量测试通过，Release 全解 0 错误；版本门禁 0.53.3 / 0.53.3.0 通过。

## v0.53.2 实现记录（2026-10-07）

- 修复连接 Codex 后调用 Antigravity OAuth Gemini 模型报 `unexpected status 404 Not Found: No enabled exposed model exists for 'llmgw_codex_...'`：根因是供应商显示名称被改名（本机 `Antigravity OAuth` → `Gemini OAuth`），隐式公开 ID `供应商名称/模型名称` 随之变化，而 Codex 根 `model` 中钉死的是按旧名称生成的解码别名，无法再命中任何当前模型（供应商 ID 仍为 `provider-builtin-antigravity-oauth`）。
- `GatewayCatalog.FindEnabledByPublicModelId` 在别名解码路径之后新增改名容忍解析：按别名“模型段”（首个 `/` 之后）在当前隐式模型中唯一匹配；带稳定 ` [供应商ID/模型ID]` 后缀的别名直接按稳定身份解析。唯一命中才接受，多候选或不可确定仍返回 null（保持 404）。
- 仅影响别名（`llmgw_codex_*`）解析；显式公开 ID、竞争池 ID、旧格式/上游 ID 兼容、哈希别名行为不变。刻意不改 Codex 根 `model` 写入：该行归 Codex 模型选择器所有，并被 `HashManagedRootSettings` 排除在完整性哈希之外。
- 无数据库迁移。定向 8/8，全量 1231/1231；Release 全解 0 错误（仅保留既有 3 条测试 CS8602 与 1 条 MainPage WMC1506 警告）；版本门禁 0.53.2 / 0.53.2.0 通过。

## v0.53.1 实现记录（2026-10-07）

- 修复本机诊断确认的 Antigravity `HttpIOException(ResponseEnded)`：在 `HttpClient.SendAsync` 传输异常分类中识别 `HttpIOException` 与 `HttpRequestException`，只对响应头到达前的 `ResponseEnded` 在单请求共享发送预算中最多尝试 3 次，按 1 秒、2 秒退避；401/429、竞争池候选和模型测试保持原有预算/禁重试边界。
- Antigravity Responses 全请求共享 `AntigravityExecutionCapture`，记录每轮发送状态与耗时、失败原因、部分 tokens、TTFT 和 OAuth 账号 scope；UsageLedger 将每轮尝试展开且只将最终成功尝试记为赢家。
- Race Responses SSE 已开始交付后若上游写入非 SSE 错误正文，bridge 丢弃尾随内容；不重放已交付的流。
- 无数据库迁移。定向 85/85；全量测试 1226/1227，唯一回环 `HttpListener` 权限失败在受控权限下单独复跑 1/1 通过；Release 全解 0 错误，版本门禁 0.53.1 / 0.53.1.0 通过。安装器 `artifacts/LLMGateway-Setup-0.53.1.exe`（81,874,784 字节，SHA-256 `BE80F0D426B9EB7A3B20ECBA21273F739F1C8E247D0C6C8242F71B99180CC6DB`）已编译，未运行或安装；实际 Codex + Antigravity Gemini 会话尚未验收。

## v0.53.0 实现记录（2026-10-07）

- 新增内置供应商 CommandCodeApiKey = 8：支持卡片展示、专属目录导入（获取 /models 端点并自动识别端点协议与上下文窗口）、就地平滑升级旧版 CommandCode 配置，不破坏已有模型与公开模型映射。
- 解决连接 Codex 调用 CommandCode DeepSeek-V4.1-Flash 偶发报错 invalid_request_error 400 且附带 trace_id 的问题：在共享上游客户端引入专属请求策略，对目标模型精确判定空 code 瞬态 400 错误，在 64KB 探测上限内无损还原响应流，并执行最多 2 次有界延迟重试（1s、2s）；错误 trace 和每轮 attempt 准确记账至 UsageLedger。
- 修复“灵感评审模型”下拉菜单选择后无法保存的问题：修复 RefreshInspirationReviewModelComboAsync 在 finally 块中未重置 _updatingInspirationReviewModel 导致后续 SelectionChanged 被误屏蔽的缺陷；增加锁串行化、选择保存失败时自动回滚 UI 及大小写无关匹配。
- 跨模型协议适配层接入统一执行上下文与 x-cmd-zdr 隐私标头透传；竞争池候选与单次测试记账支持多轮尝试精确展开，并屏蔽 TTFT 缓存命中时的重复记账。
- 验证结果：全量测试 1209/1210（唯一失败为沙箱 loopback HttpListener 权限限制），Release 全解 0 错误，版本门禁 0.53.0 / 0.53.0.0 通过。

## v0.52.6 实现记录（2026-10-06）

- 修复 0.52.5 现场仍拖不动的阈值状态缺陷：`TryBeginStarting` 现在携带位移与阈值，在 `Pressed` 阶段原子判断；不足 8 DIP 不改变状态，超过后只进入一次 `Starting`。
- 捕获判断先查 `PointerCaptures`，避免按钮已捕获同一指针时把重复捕获的 `false` 误判为失败；补充 `capture-failed` / `already-captured` 诊断。
- 两个异步 `Drop` 在首个 await 前设置防重入并取得 deferral，`finally` 按发起令牌清理；`DropCompleted` 在保存期间不提前清理；预览源改为明确的池/成员 Border。
- 定向 18/18、App Release 编译 0 错误通过；真实鼠标安装后验收仍待完成。

## v0.52.5 实现记录（2026-10-06）

- 修复竞争池三个拖拽手柄仍无法拖动：
  - 不再依赖 `Button` 的普通 `PointerPressed` XAML 注册，改在 `Loaded` 时通过 `AddHandler(..., handledEventsToo: true)` 接收已被按钮处理的指针事件，`Unloaded` 成对移除；
  - 移除 `CanDrag="True"`，消除系统自动拖拽与手动 `StartDragAsync` 对同一指针的争用；
  - 新增 `RacePoolDragSessionState`，以会话令牌隔离旧异步回调，预览位图失败降级为默认视觉，`Drop` 增加保存中防重入。
- 0.52.4 的“补 CanDrag + 调整释放时序”现场无效；本版是替代方案。真实鼠标拖动仍需安装后验收。

## v0.52.4 实现记录（2026-10-06）

> v0.52.5 已纠正：本版“补齐 CanDrag + 调整释放时序”现场验证无效。

- 修复竞争池手柄无法拖动的问题：
  - 在 `RacePoolView.xaml` 中为 `PoolDragHandle` 与成员的 `MemberDragHandle` 显式添加 `CanDrag="True"` 声明；
  - 调整 `RacePoolView.xaml.cs` 的指针释放时序：在 `_dragSession` 初始化完成后，先安全移除按键记录再释放 Capture 并启动 `StartDragAsync`，杜绝因提前释放指针捕获导致系统立即发出 `PointerCaptureLost` 并强行中断拖拽流程的问题。
- 修复添加竞争池模型弹窗展示已关闭供应商模型的问题：
  - 修复 `RacePoolPickerCatalog.Build`：通过 `providers.TryGetValue(..., out var provider) && provider.Enabled` 前置过滤，彻底将已关闭/已停用的供应商及其所属模型排除出候选集合；
  - 纠正对 `RacePoolUiRules.IsSelectableForRacePool` 的调用参数，传入真实的 `model.Enabled` 与 `provider.Enabled`；
  - 更新 `RacePoolUiRuleAndCoordinatorTests` 单元测试，增加针对停用/孤儿供应商模型的隔离过滤断言。

## v0.52.3 实现记录（2026-10-06）

- 竞争池拖拽与布局从原生 `ListView` 拖拽重构为 `RacePoolView` 显式拖拽会话：关闭原生 `CanDragItems`/`CanReorderItems`，使用局部会话令牌、跨池/跨阶段拒绝、持久化成功后提交集合移动，避免拖出池外或拖到卡片上方时清空列表。
- 拖拽视觉锚点改为按源卡片坐标记录并生成渲染预览；成员顺序更新只在保存成功后重建视觉顺序，卡片集合不再整体清空。
- 竞争池页面解除 `MainContentStackPanel` 的 1120 宽度上限；成员卡片在窄宽度下启用两行响应式布局，文字列可收缩，删除操作不再挤压文字。
- 内部调用与未知能力开关改为事件参数携带池/映射 ID，经 `RacePoolMutationCoordinator` 持久化到最新的 `race_pools` 行；保存后刷新 README 中所述的两个内部模型下拉项。
- 竞争池模型选择器统一通过 `RacePoolPickerCatalog` 构建候选，保留已存在成员禁用、孤儿供应商拒绝和停用项可见规则；新增“从供应商导入模型…”入口并在导入后重新打开选择器，覆盖 OpenAI OAuth 模型导入路径。
- v0.52.2 的现场记录已修正：该版本提交了初次修复，但用户现场验证仍出现卡片下移/空白、宽度不自适应和 OAuth 模型不可添加；v0.52.3 以新控件和选择器路径替代原有原生拖拽实现。
## v0.51.2 实现记录（2026-10-05）

- 优化第一方统一执行入口 `CodexResponsesExecutor` 额度保护拦截响应：
  - 触发额度保护拦截（剩余额度 < 3%）时，响应体由原来的 `OpenAiApiErrorResponse` JSON 调整为 `text/plain` 纯文本英文自然语言：`OpenAI account quota remaining is {X}% in the current cycle (below 3% safety threshold). Upstream requests are automatically blocked to prevent account exhaustion from disabling the send button.`；
  - 解决客户端在收到 HTTP 409 报错时因嵌套 JSON 和 Unicode 转义显示为 `\uXXXX` 乱码机器结构的问题，使报错直接呈现为清晰的自然语言；保留 HTTP 409 Conflict 错误阻断语义。
- 无数据库迁移。更新 CodexResponsesExecutorTests 边界回归测试，全量测试通过。

## v0.51.1 实现记录（2026-10-05）

- 修复侧边栏成本页额度卡片刷新顺序导致的"从无到有突然出现"：原先每个供应商的"上次记录恢复"与"实时刷新"在同一串行循环内交替执行，排序在前的 OpenAI 实时网络请求会阻塞 Antigravity 的上次快照读取（供应商按 SortOrder 排序：OpenAI 0、Antigravity 10）。
- `SidebarCostPage.RefreshQuotasAsync` 改为两阶段：先在独立循环中为所有供应商读取并应用上次快照，再清空并统一发布卡片，最后逐个实时刷新。Antigravity 卡片现在与 OpenAI 一致，先显示上次数据再更新为最新值。
- 无接口、算法、数据库迁移或版本行为改动。隔离 WinUI 夹具 A/B：修复前 `Saved:OpenAI → Refresh:OpenAI → Saved:Antigravity`（FAIL），修复后 `Saved:OpenAI → Saved:Antigravity → Refresh:OpenAI → Refresh:Antigravity`（PASS）。全量测试 1140/1140，WinUI Release 全解编译 0 错误。
## v0.51.0 实现记录（2026-10-05）

- 解决两个 OAuth 供应商（OpenAI 与 Antigravity）额度推算条件过严问题：
  - 引入推算结果三级判定机制：完整参考（数据完备、归属清晰）、保守参考（存在部分计价、未知调用或微小变化，但有正数已知成本和有效变化）、历史参考（当前周期未形成有效估算时平滑继承同账号同套餐的最近有效结果）；
  - 取消对缺少输出/缓存价格、未归组网关调用的直接否决：在 `SqliteProviderQuotaUsageReader` 中增加 `ReadQuotaPricingEvidenceAsync` 分项成本拆解读取，已知分项尽可能累计，未知项与未归属项准确记录为缺口与警告；
  - 增加重置时间漂移 30 秒容错容差（`OAuthQuotaReferenceCalculator`）：避免由于服务端毫秒或秒级漂移导致原本连续的额度观测被错误截断；
  - 放宽有效额度变化率阈值（常规 0.5%，低门槛 0.1%），微小变化标记为保守参考并降级置信度，不再直接拒绝计算。
- 修复 Antigravity 响应转换丢失思考用量导致总 token 无法解释的问题：
  - 在 `AntigravityResponseAdapter.ConvertUsage` 中正确解析与透传 `thoughtsTokenCount`，遵循官方 `completion_tokens = candidates + thoughts` 计价口径，并在 `completion_tokens_details` 中提供 `reasoning_tokens`。
- 界面展示升级：
  - 金额统一规范标记为 `(≈¥金额)`、`(≈¥金额·保守)` 或 `(≈¥金额·历史)`；Tooltip 提供时间跨度、观测变化率、已知成本及审计提示。
- 无数据库迁移。新增分项计价回归与思考 token 协议测试，全量测试 1139/1140（唯一已知沙箱 HttpListener 句柄限制失败），WinUI Release 全解编译 0 错误。
## v0.50.0 实现记录（2026-10-05）

- 在“连接”页面的“OpenAI”生态卡片中增加“OpenAI 额度保护”开关（默认启用，配置键 Codex.QuotaProtectionEnabled），支持网关热重载立即生效。
- 在第一方统一执行入口 CodexResponsesExecutor 中实现额度保护拦截：当保护开启且该账号最新快照中任一有效窗口剩余额度 < 3% 时，阻断请求并返回 HTTP 409（openai_quota_reserve_blocked），保护账户免于清零并防止客户端发送键被禁用；恰好 3% 或以上放行。
- Antigravity 详情页“获取额度”与“推算额度”职责彻底分离：服务端 AntigravityOAuthQuotaService.ReadAsync 剥离附带的估算，只读写实时快照；详情页点击“推算额度”仅请求 /quota-estimate，不再重复请求 /usage。
- 放宽灵感评审机械审核（InspirationReviewAnswerParser.ParseStrict）：兼容带代码围栏输出、前后自然语言、多余 JSON 字段；移除 Markdown 标题顺序与独占一行的硬性拦截；优先级缺失、非法或为 null 时按无建议处理并保留条目当前优先级，只要有效评审文本非空即算通过。
- 无数据库迁移。新增 CodexResponsesExecutorTests 边界回归（7/7），全量测试 1137/1138（唯一已知沙箱 HttpListener 句柄限制失败），WinUI Release 全解编译 0 错误。
## v0.49.10 实现记录（2026-10-05）

- 修复在 Codex 中调用 Gemini/Antigravity 模型在完成输出后因连接断开或尾部异常被网关误记为失败请求（499/502）：在 Antigravity Responses 流式转发链路中引入下游交付追踪器（ObservedResponsesWriteStream + ResponsesDeliveryTracker），只有在成功将完整 
esponse.completed 事件写入客户端后才确认成功。
- 遵循终态判定优先级：在已成功交付完整完成事件后，后续的连接关闭、网络断开或取消异常不再将请求覆盖为失败，正确记录为 Succeeded 并保留 tokens 与用量；完成事件交付前发生的客户端取消记为 Cancelled (499)，传输异常记为 Failed (502)。
- 引入请求级执行捕获容器 AntigravityExecutionCapture：在流式过程中实时捕获账号 scope 和 usage tokens，并在协议异常时标记 ProtocolFailed，防止异常路径丢失已解析用量或账号信息。
- 修复 Antigravity Responses 路径响应格式标记：将原来固定的 ResponseStreaming = false 改为按实际流式状态传递，确保流式压缩及后续回放存储正确识别。
- 无数据库迁移。新增 ObservedResponsesWriteStreamTests（4/4）与 AntigravityResponsesUsageAccountingTests（5/5）。

## v0.49.9 实现记录（2026-10-05）

- 修复第一方工具回合在网关重启/回放缓存淘汰后仍返回 `409 native_tool_context_unavailable`：目标为 CodexOAuth 第一方路由且当前请求内理由、调用与结果成对完整时，恢复客户端原生 reasoning 回放；其他路由拥有该 `call_id` 时继续 fail-closed。
- 工具身份识别扩展到 `custom_tool_call` 与 `custom_tool_call_output`，覆盖 code-mode/namespaced 工具。无数据库迁移。
- 新增四项回归：重启后 function 回放、custom 回放、不完整回合拒绝、跨路由归属冲突拒绝。

## v0.49.8 实现记录（2026-10-05）

- 修复 Codex 使用第一方模型时，网关因旁路 reasoning 缓存缺失或被淘汰而返回 `409 native_tool_context_unavailable`：仅当同一认证分区、同一来源路由的历史快照证明工具 `call_id` 属于当前路由时，恢复客户端原样回放的原生 reasoning；第三方路由继续剥离 reasoning，其他来源或路由冲突继续 fail-closed。
- 并行工具调用共享同一个 reasoning 条目时按对象去重，避免重复注入上游请求。无数据库迁移。
- 新增四项回归：旁路缺失恢复客户端 reasoning、并行调用只恢复一次、第三方路由不转发、仅其他路由拥有工具调用时保持 409。
- 定向 27/27、相关 54/54、全量 1118/1118 通过；Release 全解构建 0 错误（仅保留既有 WMC1506 与测试 CS8602 警告）。

## v0.49.7 实现记录（2026-10-05）

- 修复 `gpt-6-luna` 等 `tool_mode = code_mode_only` 模型经网关后工具列表丢失：便携上下文准备阶段按前缀位置保留当前请求 `input.additional_tools` 原项，仍从历史快照和后续继承中排除；Responses→Chat 适配器同步识别并转换该工具集合，保留 `custom`/namespace 工具映射、控制项过滤与身份去重。
- 新增重放存储与 Chat 适配回归，覆盖请求级工具保留、历史隔离、`custom/exec` 注册调用和原始名称回传。无数据库迁移。
- 定向 30/30、相关 55/55、全量 1114/1114 通过；Server 与测试项目 Release 编译 0 错误（仅保留既有测试 CS8602 警告）。

## v0.49.6 实现记录（2026-10-05）

- 修复 Codex 重连/全量历史恢复请求包含 `web_search_call`、`item_reference`、`local_shell_call(_output)` 时，便携回放存储返回 `409 unsupported_conversation_replay`：按 v0.26.2 已验证策略跳过这些上游无法复现的条目，可见 message 与 function_call/结果继续回放；响应快照同样跳过，避免托管搜索回合保存失败。

## v0.49.5 实现记录（2026-10-05）

- 侧边栏灵感“需求合并”页面的展示框支持 Markdown 渲染：将只读 `TextBox` 替换为嵌套在 `ScrollViewer` 内的 `MarkdownTextBlock`，原生支持标题、列表、粗体、斜体、引用、代码块与行内代码的富文本展示。
- 提供安全降级与快捷复制：复用项目既有安全 Markdown 渲染器，右键菜单支持“复制选中文本”与“复制合并提示词原文”；在卡片顶部增加独立的“复制”按钮，一键将完整 Markdown 提示词拷贝到剪贴板；尚未生成时展示弱化占位文本。
- 无数据库迁移；全量测试 1109/1110（唯一失败为沙箱 loopback HttpListener 权限，与改动无关），WinUI Release 编译 0 错误。
- 安装器产物：`artifacts/LLMGateway-Setup-0.49.5.exe`（81,734,434 字节，SHA-256 `24410FA951A237F643C2FAD7F78BF42E31770C5D050EEC7DF121D44C49EEAF74`）；仅编译、未运行或安装。

## v0.49.4 实现记录（2026-10-05）

- 修复第一方 Responses 流式回合的跨模型工具续聊 409：终帧 `response.completed.response.output` 为空、截断或只含部分条目时，回放存储以同一流的 `response.output_item.done` 事件顺序为准收集条目，再由终帧补齐缺失项；原生 reasoning 仍按来源路由和认证分区隔离，不进入第三方历史。

## v0.49.3 实现记录（2026-10-05）

- 修复 Codex 连接网关后自动审核报错 `guardian review completed without an assessment payload`：Responses→Chat Completions 流式适配补齐数组 `content` parts 与单条 `message` 终帧解析；结构化输出请求在仅收到 `reasoning_content`／`reasoning` 时提升为 assistant 文本，空回合改为显式 `response.failed`。
- GPT OAuth 高级配置从弹窗改为“连接”页内嵌表单，支持内置默认开关、OAuth 端点与凭据、Responses 协议参数的同屏编辑、保存热重载与还原；进入连接页时自动填充当前配置。
- 无数据库迁移；定向 14/14、相关 20/20 通过，Server Release 与 WinUI Release 编译 0 错误，全量 1106/1107（唯一失败为沙箱 Loopback HttpListener 权限）。
- 安装器产物：`artifacts/LLMGateway-Setup-0.49.3.exe`（81,751,635 字节，SHA-256 `B39633A620BEA4EDF461F6F36DF20ADE0AB28E999D1F88F31A5F30060C74E6AF`）；仅编译、未运行或安装。

## v0.49.2 实现记录（2026-10-05）

- “连接”页面控件规整与冗余文字折叠化：
  - 移除功能重合按钮：将原“连接 Codex 并同步模型”与“刷新模型目录”合并，按连接状态动态切换文案与逻辑；
  - Microsoft To Do 状态驱动：未登录时仅保留主连接按钮，登录后呈现清单选择与刷新/清除按钮组；
  - 表单边缘对齐：DSH Provider 路由 ID 与路径选择控件宽度统一拉伸；
  - 冗长说明收纳：各卡片的原理、机制、安全性与限制说明统一做成 Expander 折叠面板，界面保持干净规整。
- 验证与产物：全量测试 1103/1104 通过，WinUI Release 编译 0 错误，版本门禁通过（0.49.2）。

## v0.49.1 实现记录（2026-10-04）

- 修复连接导航 `Icon="Connect"` 在 WinUI 运行时无法解析导致的启动闪退，改为显式 `SymbolIcon Symbol="Link"`。编译成功不能证明字符串图标可解析，交付必须验证真实窗口启动。

## v0.49.0实现记录（2026-10-04）

- 新增“连接”主导航页面（Connections）：将原设置页中的客户端集成、本地服务端点与外部协同卡片集中管理，支持导航项拖拽排序与状态自动刷新。
- 架构优化与卡片重构：
  - “本机地址”卡片：作为第一张基础端点卡片置顶显示；
  - “OpenAI”卡片：将原“Codex 模型选择器”（含跨模型上下文兼容、连接/恢复/刷新及内嵌的“子代理默认配置”）与原“GPT OAuth 高级配置”两张卡片合并为统一的“OpenAI”生态卡片；
  - “DSH 思考强度同步”卡片：按顺序排布在 OpenAI 卡片之后；
  - “Microsoft To Do”卡片：作为外部协同服务卡片依次排列；
  - 原“设置”页面精简聚焦，仅保留“窗口与启动”、“详细请求记录”及“关于”等通用配置卡片。
- 验证与产物：自动化测试 1103/1103 通过，WinUI Release 构建 0 错误；编译生成 LLMGateway-Setup-0.49.0.exe。

## v0.48.0实现记录（2026-10-04）

- 新增 Codex 子代理默认配置接管功能（第一阶段）：采用“网关管理默认子代理配置，复用现有模型路由”方案，不依赖 OpenCodex，不修改 Codex 程序，不全局篡改请求中的模型。
- 新增 `CodexSubagentConfigEditor` 与 `CodexTomlUtility`：精确管理 `config.toml` 中 `[agents]` 表的 `default_subagent_model` 与 `default_subagent_reasoning_effort`。使用独立的受校验管理块与 slot 机制，100% 保留原有注释、空行、顺序以及其他 `[agents]` 设置（如 `max_concurrency`）；若 `[agents]` 表由网关创建，恢复时若无其他设置自动移除同名表。
- 模式与档位支持：
  - “跟随主代理”模式：在管理块中移除这两个默认字段，使 Codex 子代理自动继承主代理模型；
  - 固定模型模式：写入所选网关启用模型/竞争池的实际 Codex 目录 slug，不使用显示名称；“自动强度”不写 effort，显式强度写入模型支持的档位。
- 状态机与覆盖检测：提供“未接管”、“已写入待重启”、“存在覆盖”、“已验证”四档生命周期状态；通过扫描工作区与用户目录中的 `AGENTS.md`、`agents/*.toml` 静态识别模型覆盖，并通过 `UsageLedger` 比对应用时间后的实际调用记录实现证据链验证。
- 独立恢复机制：子代理配置具备独立的“恢复子代理原配置”能力，与主模型根设置相互解耦、互不干扰。网关选项通过 `CodexSubagentOptions` 持久化于 `app_settings`。
- 验证与产物：新增 `CodexSubagentConfigEditorTests`（17/17），全量自动化测试 1103/1103 通过；WinUI Release 构建 0 错误；安装器 `artifacts/LLMGateway-Setup-0.48.0.exe` 编译成功。
## v0.47.0实现记录（2026-10-04）

- 修复 Codex 跨模型工具调用身份与回放健壮性：分离工具项 ID (`fc_` / `ctc_`) 与上游 `call_id`。
- 在 `OpenAiProtocolAdapter` 与 `ChatCompletionsResponsesStreamAdapter` 中分别生成符合 Codex 规范的项 ID，同时保留上游真实 `call_id`。
- `CodexResponsesRequestNormalizer` 增强：修复第一方发送体中旧的或不合规的工具项 ID（映射至 `fc_` / `ctc_` 前缀），防止第一方报错 `Invalid 'input[...].id' Expected an ID that begins with 'fc'` 或 `'ctc'`。
- `ResponsesConversationReplayStore` 语义回放支持 `custom_tool_call` 与 `custom_tool_call_output`，并在输出保存中记录 `namespace`、自定义输入与参数，解决切模时自定义工具被拒绝或上下文丢失。
- 纳入已有未提交工作：Antigravity 基础模板 SHA-256 紧凑工程指令平滑替换、跨模型顶层 `instructions` 生命周期修正；无数据库迁移。验证与发布状态见 `HANDOFF.md`。

## v0.46.1实现记录（2026-10-04）

- Codex Responses 发送归一化将 input 中 `type=message` 或省略 type 的 system 消息映射为 developer；原位置、正文及其他字段保持不变，非消息项不处理。
- 覆盖便携上下文兼容模式当前指令、Codex OAuth executor 最终发送体和无 `max_output_tokens` 输入；无数据库迁移。验证与发布状态见 `HANDOFF.md`。

## v0.46.0实现记录（2026-10-04）

- 新增 Anthropic Messages 上下游协议：`UpstreamProtocol.AnthropicMessages`、`/v1/messages`、`x-api-key` 上游认证、原生 version/beta 透传，以及 Direct、竞争池、Chat Completions、Responses 的双向转换。
- 流式路径按累计快照合并 usage；缺少 `message_stop`、`message_delta.stop_reason` 或 Chat `finish_reason`、stream read 异常均不记为成功，不补造终止事件。thinking 签名、结构化输出和未知内容块明确拒绝。
- `/v1/messages/count_tokens` 认证后返回 `501 unverified_count_unsupported`；`/v1/models` 未增加 Anthropic 分页格式。无数据库迁移，不改已有协议默认路径。实现边界见 `docs/research/anthropic-messages-protocol-2026-10-04.md`，验证与发布状态见 `HANDOFF.md`。
- 包含 v0.45.4 修复：跨模型切换时顶层 `instructions` 不进入会话历史；Antigravity 发送前通过 SHA-256 指纹平滑替换 Codex 基础模板。

## v0.45.4实现记录（2026-10-04）

- 顶层 Responses `instructions` 不再进入跨模型语义快照；切模时只应用当前请求指令，显式 `input` system/developer 历史继续回放。Antigravity 发送前对已验证的 Codex 基础模板做长度和 SHA-256 前缀匹配，再替换为紧凑工程指令，未知内容和追加规则保持原样。
- 当前模板指纹来自 Codex CLI `0.157.1`；Codex 升级后需刷新官方 `--bundled` 目录指纹，未命中模板不会猜测替换。
- 无数据库迁移；未改供应商地址、429 分类、其他协议或竞争策略。验证与发布状态见 `HANDOFF.md`。

## v0.45.3实现记录（2026-10-04）

- Codex 模型目录对 Antigravity 直接路由和全 Antigravity 竞争池返回紧凑工程指令；合并器仅在网关提供非空 `base_instructions` 时，用它覆盖路由模型继承的 `model_messages.instructions_template`，其他模型保留原模板。
- 真实 Codex 对照确认完整模板在相同模型、22 个工具和输入结构下触发 `429 antigravity_rate_limited`；紧凑模板完成两轮真实工具调用，两次 HTTP 200，第二轮约 129k 输入 token，`thoughtSignature` 回放保持有效。
- 无数据库迁移；未改上游协议、429 分类、其他供应商或用户数据。验证与发布状态见 `HANDOFF.md`。

## v0.45.2实现记录（2026-10-04）

- Antigravity Gemini 3 工具调用现在保留/回放 part 级 `thoughtSignature`：上游响应转换为 `extra_content.google.thought_signature`，Chat/Responses 的流式与非流式路径均透传，回上游时还原为 `functionCall` 同级的 `thoughtSignature`。
- 增加按 provider/上游模型/OAuth 账号隔离、24 小时过期的有界内存回放缓存，覆盖 Codex 不保留未知 JSON 字段的情况；只有拿到真实签名才回放，不伪造。
- 流式多工具调用使用独立 index/id，协议转换只白名单转发签名扩展；无数据库迁移。定向测试 94/94，全量测试 1029/1029；Release/安装器产物验证见 `HANDOFF.md`。

## v0.45.1实现记录（2026-10-04）

- Antigravity OAuth HTTP 429 增加结构化限流分类与安全错误信封，保留经验证的 `Retry-After`/Google `RetryInfo` 等待提示；Direct 请求仅在等待不超过 3 秒且无明确额度耗尽证据时重试一次。
- 竞争池候选与模型测试禁用 429 自动重试；长等待、显式额度耗尽、未知结构和已取消请求不重试。401 刷新、账号一致性检查及既有输出后不切换规则保持不变。无数据库迁移。

## v0.45.0实现记录（2026-10-04）

- 设置页 Codex 模型选择器增加默认关闭的“跨模型上下文兼容”开关。启用后，所有 Responses Direct/竞争池路由统一使用网关的有界语义历史快照，支持第一方与第三方间切换；开关状态持久化并经网关热重载生效。
- 第一方工具回合的原生 reasoning 只在同一来源路由及认证凭据分区内恢复；并行工具共用的 reasoning 状态只恢复一次，不进入可移植历史。第三方仅收到规范化语义历史和可解码的网关摘要。原生加密摘要不可解时明确拒绝，不伪造上下文。
- 无数据库迁移。定向、全量测试及 Release/安装器产物验证见 `HANDOFF.md`。

## v0.44.2提交记录（2026-10-04）

- Antigravity Gemini 工具参数使用 `parametersJsonSchema` 原样传递 JSON Schema，兼容 `$defs/$ref`、`oneOf/anyOf`、nullable 类型数组、布尔枚举及高索引声明；Claude 和其他模型族继续使用 `parameters`。Gemini 参数根节点不是 object 时本地按工具索引报错，不发送上游请求。
- Chat 与 Responses（流式/非流式）均覆盖；220 个复杂 Schema 声明顺序回归通过。全量测试 999/999；用户授权的真实 Antigravity Gemini 上游探测以 `tool_choice=none` 提交 209 个合成声明并获成功响应。该探测不等于 Codex 完整工具调用验收。
- 无数据库迁移。win-x64 Release 自包含发布、XBF/PRI、版本门禁和安装器编译通过；安装器仅编译，未运行或安装。验证和产物信息见 `HANDOFF.md`。

## v0.44.1提交记录（2026-10-04）

- Antigravity 每个模型组内将 5 小时额度排在周额度之前，并汉化已知模型组标题、组内模型说明和周期标题；未知周期稳定置后，未知服务端文案保留。
- 共享额度卡片对齐 OpenAI 供应商详情页，调整圆环尺寸、环文间距和次级背景；额度读取、估算与 OpenAI 额度链路不变。
- 侧栏额度定向测试 39/39、全量测试 985/985；WinUI Release、自包含发布、安装器和版本门禁通过。保留既有 MainPage WMC1506 与测试 CS8602 警告；安装器只编译，不运行或安装。桌面截图验收因默认启动会访问当前用户数据且启动内嵌网关，本轮未执行。

## v0.44.0提交记录（2026-10-04）

- Antigravity OAuth 周期额度迁入 OpenAI 供应商详情/侧边栏共用的动态额度参考视图；读取 Google Cloud Code Assist quota-summary，按动态分组、周期、比例和重置时间展示。
- 新增额度快照历史和按 Google SubjectId 哈希 scope 隔离的 usage ledger；推算按模型族、完整计价及同一额度重置段归因，遇到未知模型、无 scope 旧调用、无身份或价格不完整时不返回金额。
- 新增回环 + Local API Key 保护的 `/admin/oauth/antigravity/usage` 与 `/quota-estimate`；旧 CLI quota 路由返回 410。数据库 migration `202610040022_AntigravityOAuthQuotaHistory`、`202610040023_AntigravityUsageAccountScope`。不改 OpenAI 推算链路。
- Antigravity/SQLite/侧栏定向测试 57/57、全量测试 981/981；WinUI Release、自包含发布、安装器及版本门禁通过。安装器只编译，不安装。
- Google quota-summary 是未公开接口，官方协议与真实账号行为尚未核实；桌面账号切换与安装后验收待完成。验证状态见 `HANDOFF.md`。

## 历史状态（v0.43.0，2026-10-04）

- 侧边栏新增独立 Antigravity 周期额度卡：默认关闭，用户启用后可选择 `agy.exe`；网关仅在回环地址且校验 Local API Key 后调用官方 CLI（`agy -p /usage --output-format json --print-timeout 90s`），按动态分组与周期展示剩余/已用百分比、圆环和重置倒计时。
- 要求 Antigravity CLI ≥ 1.1.11（更早版本会把 `/usage` 当模型提示词）；不读取或导出网关 OAuth 凭据、不调用 Google 内部额度接口、失败不自动回退；报告无可核实身份，卡片固定标注“身份未核实”，刷新失败清空旧值。无数据库迁移，不改 OpenAI 额度推算链路。
- Antigravity 定向测试 51/51，全量 967/967；真实 `agy.exe`、桌面截图与账号切换行为仍需安装后验收。

## 历史状态（v0.42.1）

- 将 OpenAI OAuth 的 5 小时/周推算金额移到对应额度标题右侧，只显示 `(¥金额)`；底部说明区仅在无法推算时显示具体原因，历史参考改为悬停提示。
- 无接口、算法、数据库或版本行为改动。Release 全量测试 945/945；WinUI Release 编译与安装器门禁通过。

## 历史状态（v0.42.0）

- OpenAI OAuth 套餐额度推算改为 5 小时/周两档独立分段、独立计费和独立回退；短周期重置、单档样本不足或单档价格不完整时不再隐藏另一档可用结果。
- 推算接口新增逐档状态原因；桌面金额改标为“API 等效价值”，推算前先刷新一次账号额度，并显示等待后续用量、刚重置、缺少完整价格等可操作状态。
- 额度 401 刷新令牌重试成功后补写非敏感额度历史；额度费用读取增加输入/缓存/输出价格完整性校验。无数据库迁移、无上游协议改动。
- 额度/费用/接口定向测试 23/23；正常本机回环权限全量测试 945/945；Release 与发布门禁状态见 `HANDOFF.md`。

## 历史状态（v0.41.0）

- 设置页新增 DSH 思考强度同步：选择实际 `cordis.patch.yml` 与 `llm-pi-ai` provider 路由后，从网关已启用 Direct/竞争池模型生成 `reasoningEfforts`。只更新已存在匹配模型，竞争池取成员交集，无推理档位写 `false`。
- 写入使用逐行 YAML 编辑，保留注释、缩进、换行和无关内容；写入前复读 SHA-256，预览后文件变化则停止覆盖，并保留 `cordis.patch.yml.bak-llm-gateway`。无数据库迁移。新增定向 26/26、最终全量 938/938；本机 desktop profile 已实写并零差异复验，运行中 DSH 菜单与上游档位效果仍待安装后验收。

## 历史状态（v0.40.7）

- 灵感附图新增 `AttachmentTapGate`：第一次 `Tapped` 延迟预览，第二次 `PointerPressed` 暂停等待；松开后保留 50ms 判定宽限，`DoubleTapped` 取消预览并复制，重复 `Tapped` 也有兼容复制回退。指针取消、离开或页面卸载清理待处理状态。无数据库或协议改动。

## 历史状态（v0.40.6）

- 侧边栏成本页的 OpenAI 周期额度卡对齐供应商详情页：5 小时/周标题独立成行，圆环与文字百分比统一一位小数，重置时间复用详情页倒计时格式并由现有 1 秒 ticker 刷新；额度圆环下新增方案与 Credits 账号信息行。无后端、轮询间隔或数据库改动。

## 历史状态（v0.40.5）

- 批量测试结果标题栏改用 WinUI 3 系统语义背景 `SystemFillColorSuccessBackgroundBrush` / `SystemFillColorCriticalBackgroundBrush`，文字和箭头使用主题主前景，边框使用默认卡片描边；隔离夹具已截图确认深色主题的低饱和通过/未通过效果。

## 历史状态（v0.40.4）

- 批量测试结果卡片改用 WinUI `ExpanderHeaderBackground` 及对应悬停/按下资源着色，展开内容区恢复默认 `CardBackgroundFillColorSecondaryBrush`。隔离 WinUI 夹具截图确认绿色标题栏与默认详情背景，无数据库或协议改动。

## 历史状态（v0.40.3）

- 灵感需求合并页正文改用安全 Markdown 渲染，与评审查看器共用可绑定 `MarkdownTextBlock`；每条独立解析，保留选择与“复制原文”，空正文显示占位，64K/深度超限回退完整纯文本。无数据库或协议改动。

## 历史状态（v0.40.2）

- 批量测试结果仅将折叠标题栏着色：通过绿色、未通过红色；展开详情恢复默认卡片背景和主题文字。无数据库或协议改动。

## 历史状态（v0.40.1）

- 竞争池编辑移除显示名称；卡片底栏启用组右对齐，删除改为文字按钮。批量测试移除文字汇总，模型名加粗，结果卡片按通过/未通过着色；图片复制提示上移并改为不透明背景。
- 成本页删除标题和时间范围、收回右侧留白；DeepSeek 峰谷改为“当前梁文峰/谷时段”，峰/谷单字强调，峰时“还可以休息”、谷时“还可以蹬”，倒计时省略零单位且不显示0天/0时/0分。
- 无数据库迁移。成本定向测试24/24、全量测试891/891；WinUI Release 0错误、1条既有WMC1506警告。桌面点击/截图及安装后验收见HANDOFF。

## 历史状态（v0.40.0）

- 非CodexOAuth Direct远程压缩覆盖第三方Responses/Antigravity；网关自产摘要完整input及previous_response_id均可转换为文本；压缩缓存重置旧历史。无法读取的原生摘要明确409，不再用占位句丢弃上下文；CodexOAuth原生路径保留。
- 模型目录/原生合并按目标窗口90%声明自动压缩阈值、95%有效窗口；无迁移。最终全量878/878，隔离真实CommandCode压缩、标记回放及工具回传通过；未做桌面同窗口模型切换验收。
- 原始trace的上游400已匹配到本机16:02回合，但缺失败wire请求，唯一根因未确认。本轮源码已按用户明确要求提交；候选安装器不自动安装。详见HANDOFF及`docs/research/codex-context-portability-2026-10-03.md`。后续任务需保留本轮提交、候选产物和验证证据，不能按“干净旧版本”覆盖。

> 面向 Codex/Agent 接手开发。项目根 `HANDOFF.md` 有更详细的逐版本排障史；本文是**速查 + 硬约束 + 已知陷阱**，先读本文再动手。

## 项目是什么

Windows 原生 **本地 LLM 供应商聚合与 OpenAI 兼容 API 网关**（All-in-One：管理 UI + Kestrel 网关同一个 exe）。
用户通过它把多个国内模型供应商（DeepSeek/GLM/通义等）聚合到一个本地端点 `http://127.0.0.1:8317/v1`，
用统一的 Local API Key 请求所有模型，支持固定映射与竞争池（Auto Fast Model）。

## 技术栈与结构

- .NET 10 / C# / **WinUI 3**（Windows App SDK 2.3，`net10.0-windows10.0.26100.0`，unpackaged）
- ASP.NET Core Kestrel（内嵌 App 进程）+ EF Core + SQLite（migrations）
- 5 个项目：`App`（WinUI UI）、`Server`（网关宿主）、`Core`（领域）、`Infrastructure`（EF/仓储/DPAPI）、`Providers`（上游客户端）
- 设计文档：根目录 `设计指标.md`（Draft 0.1，功能对照以此为准）；价格数据来源 `docs/model-pricing-2026.md`

## 历史状态（v0.39.1，源码主线）

- 竞争池卡片移除外层列表边框与容器留白、删除竞争/保底摘要行，底部权限和操作控件左对齐同排。成员拖动手柄不参与命中测试，ListView原生组内排序完成后写入成员顺序。

## 历史状态（v0.39.0，源码主线）

- 竞争池编辑页只保留槽位基础设置；成员管理和权限开关移入池卡片。两组模型通过带复选框的可搜索卡片批量添加，成员只能从手柄组内拖动排序，成员开关移除后加入即参与。卡片整面进入编辑，底部按“未知能力/内部调用/删除/池开关”同排右对齐，竞争调用说明默认收起并以带圈i图标展开。
- 新建池默认停用；启用前至少有一个竞争成员，移除最后一个竞争成员会自动停用池。迁移`202610030021_EnableRacePoolMembers`只更新既有成员状态为启用，无结构变化。检查、测试、安装器与未部署状态见HANDOFF。

## 历史状态（v0.38.1，源码主线）

- 修复竞争池编辑器首次候选列表未初始化；添加按钮随模型选择启停，两组候选继续排除已加入成员。两个权限开关改为等宽并排。仅App修复，无迁移，未部署或push；验证与安装器见HANDOFF。

## 历史状态（v0.38.0，源码主线）

- 独立竞争池一个下游 ID，成员分竞争/保底；竞争失败后才进入串行或竞争保底。首输出期限默认30秒、上限86400秒，赢家解除首输出期限但供应商超时保留；非流式内部流式竞争并缓冲，已交付流式失败不得切换或伪造完成。
- 每池内部复用默认关；灵感评审/合并和MCP通过可信内部服务复用同一执行链。Responses工具/续聊与Codex池目录纳入支持；普通Direct不自动Failover。
- SQLite migration `202610020020_RacePoolFallback`；旧ID/成员保留、原成员归竞争、已有内部引用开启复用。池与映射事务保存、改名同步匹配内部设置；尝试账本增加PoolStage/FailureReason。最终测试、隔离UI和安装器状态见HANDOFF；未自动部署或push。

## 历史状态（v0.37.2，源码主线）

- v0.37.2：真实CommandCode对照定位previous_response_id与工具调用/结果之间的system消息导致400；启用既有无状态重放，并仅对该主机的工具回传稳定前置system指令。ResponsesProxy独立120秒期限移除，供应商CTS仍控制超时/不限时/取消。真实隔离工具续聊HTTP200+completed，实际Codex CLI协议回合完成无重连，但只读shell被CLI策略拒绝，不能宣称执行成功。无迁移、未部署本轮版本；最终测试和安装器见HANDOFF。

## 历史状态（v0.37.1，源码主线）

- v0.37.1：CommandCode Provider API 的 Responses 直通增加精确主机兼容清洗，强制 `tool_choice` 降为 `auto`、移除不支持的 `store`、`developer` 角色改 `system`；保存的短推理超时按至少300秒执行。无迁移，定向23/23、全量797/797通过，发布/安装器门禁通过；真实 CommandCode 工具回合仍需部署后复验。

## 历史状态（v0.37.0，源码主线）

- v0.37.0：供应商操作统一一行/按钮高度，删除目录授权入口、管理文案缩短；灵感三阶段附图单击预览/双击复制及右下角应用内toast；评审强制P0–P3 JSON字段和Markdown正文，校验失败不写成功/不改优先级，移除完成长说明。无迁移，既有目录授权服务保留；最终验证和交付见HANDOFF。

## 历史状态（v0.36.3，源码主线）

- v0.36.3：OAuth详情“获取余额/推算额度”独立第二行，解决窄卡片溢出隐藏按钮；重置倒计时后追加括号本地完整日期时间，更新时间移至限额参考标题括号中。正常时间不占底部行，刷新/失败状态仍保留。无迁移，未改授权和推算服务；最终验证与安装器见HANDOFF。

## 历史状态（v0.36.2，源码主线）

- v0.36.2：GPT OAuth短超时至少300秒与原生Responses SSE逐段刷新；商汤input删除Codex私有metadata；新请求记录保存规范模型ID、历史别名显示友好名称。独立网关真实Sol/flash-lite流式和真实Codex CLI对话通过；deepseek-flash实测上游429仍未恢复。无迁移，生产实例未自动部署；最终验证与安装器见HANDOFF。

## 历史状态（v0.36.1，源码主线）

- v0.36.1：修复 Codex Responses→Chat 的 `text.format.json_schema` 方向转换，火山方舟、阿里云百炼、小米MiMo 结构化输出此前422；定向34/34、相关315/315通过，全量745/746（唯一失败为沙箱OAuth回环权限）。无迁移；0.36.1安装器仅编译，未部署到运行中的0.36.0实例。

## 历史状态（v0.36.0，源码主线）

- v0.36.0：外置侧栏新增成本tab，最近12小时全网关八项卡片与DeepSeek北京时间峰谷/2026假期倒计时，OpenAI实际周期额度和Antigravity仅UI占位。隐藏/切tab/最小化停止轮询。Codex内置目录/推理标识统一0.159.3，真实同账号A/B证明修复6.1 Sol旧标识HTTP400；正式模型测试Text/Streaming/ToolCalling/Vision均Passed。无迁移，保留高级配置与目录/推理凭据隔离，未自动部署。最终测试、UI及交付见 `HANDOFF.md`。

## 历史状态（v0.35.0，源码主线）

- v0.35.0：灵感评审将当前条目附图按顺序发送，读取/解码/大小和20MiB请求体校验失败明确中止；无图保持纯文本。供应商测试选项横排，摘要名称/结果分行无勾叉，卡片Stretch与右侧滚动安全间距。原生Responses账本按终结事件判断，已完成后的取消/断流保留成功及usage，失败/缺终结/超时仍失败。无数据库迁移；未改历史账本。官方研究、最终验证与交付见HANDOFF，桌面验收授权超时，不宣称本轮截图或真实Codex验收。

## 历史状态（v0.34.4，源码主线）

- v0.34.4：灵感评审正文按 Markdown 渲染，Markdig AST 转原生可选中 RichTextBlock，兼容既有三段中文标题；右键可复制选中文字或原始 Markdown。HTML/脚本不执行，远程图片不加载，仅显式 HTTP(S) 链接可由用户点击打开；超长/过深内容完整纯文本回退。只改查看器，无数据库迁移，不执行评审正文中的开发要求。定向10/10、全量680/680；WinUI Release通过，原生隔离窗口宽窄/深浅色与原文复制通过，不等同于安装后侧栏验收。安装包与远端状态见 `HANDOFF.md`。

## 历史状态（v0.34.3，源码主线）

- v0.34.3：真实对照确认 Responses 视觉探针的 32 Token 被思考耗尽，改为固定 512，普通 Chat 保持 32；空答案截断明确说明预算耗尽。Text/Streaming/Tool/Vision 的 HTTP 429 使用安全 TPM/RPM 诊断并保持 Inconclusive，不覆盖模型能力、不回显上游正文、不自动重试或切协议。修复后真实 flash-lite Vision Passed，DeepSeek 单独文本复验仍上游 RPM 429，未宣称解决供应商限额。无迁移；验证及交付见 `HANDOFF.md`。

## 历史状态（v0.34.2，源码主线）

- v0.34.2：共享 Responses/Chat JSON 与 Chat→Responses SSE 转换仅将非 null error 判为错误，修复商汤成功响应含 error:null 导致 choices 缺失的本地字典异常。旧源码通过真实 flash-lite 请求复现，修复后实际模型测试文本/工具通过；Vision 无可判定文本，DeepSeek 另受 TPM/RPM 429 限流。凭据/端点/能力配置未改，无迁移。验证和包交付见 `HANDOFF.md`。

## 历史状态（v0.34.1，源码主线）

- v0.34.1：OpenAI 目录优先 SIWC；本地缺 grant 时使用已登录 Codex OAuth 的 backend 目录，目录请求版本单独为 0.159.2，运行配置也分离目录/推理快照。真实已保存令牌验证获取 10 个模型并包含 GPT-6.1 Sol，推理配置不变。商汤真实 401 原因为内置/自定义 Key 不同；用户授权仅替换内置加密凭据后，重新读库并通过内置目录客户端获取 9 个模型。全量测试 648/648；无 schema migration，包与远端状态见 `HANDOFF.md`。

## 历史状态（v0.34.0，源码主线）

- v0.34.0：OpenAI 模型目录新增独立 SIWC 浏览器授权和 DPAPI 加密 token 存储，账号 subject 匹配；目录 token 只用于 `api.openai.com/v1/models`，不进入 Codex Responses 推理。OAuth 回调先验 state，多受众 ID token 校验 azp。商汤官方目录回退包含 JSON Content-Type，401/403 提示白名单化且脱敏的诊断字段。无 schema migration；真实 OpenAI 授权与商汤请求需要用户在新版实测，交付状态见 `HANDOFF.md`。

## 历史状态（v0.33.4，源码主线）

- v0.33.4：GPT OAuth 模型目录保留 SIWC `api.openai.com/v1/models`，遇旧 Codex OAuth 凭据 401/403 时回退 v0.33.2 使用的 Codex 目录；不扩大 OAuth scopes，也不改推理地址。供应商“添加模型”前先保存详情页当前配置，API Key 存储时裁掉首尾空白，避免请求旧快照。商汤真实账号 401 是否消失仍待新版实测；交付状态见 `HANDOFF.md`。

## 历史状态（v0.33.3，源码主线）

- 商汤内置模型目录在官方兼容路径 401/403 时，对精确官方 host 回退官方模型管理目录；GPT OAuth 目录改用 SIWC `api.openai.com/v1/models`，仅用于账号模型发现，不改变 Responses 推理地址。测试与发布状态见 `HANDOFF.md`。

## 历史状态（v0.33.2，源码主线）

- v0.33.2 修复商汤内置模型列表请求与成功的通用供应商请求头不一致：移除专用客户端额外添加的 Accept 头，保留官方 HTTPS `/v1/models` 与 Bearer 鉴权。无数据库迁移；验证与交付状态见 `HANDOFF.md`。

## 历史状态（v0.33.1，源码主线）

- v0.33.1 为商汤内置 Responses 供应商接入官方 `/v1/models` 模型目录接口；余额卡片收进限额参考展开内容并改名“余额”；GPT OAuth 的获取余额、推算额度按钮与保存/账号管理同行，更新时间文案简化。无数据库迁移；WinUI Release/自包含包构建通过，本轮未跑测试；交付状态见 `HANDOFF.md`。

## 历史状态（v0.33.0，源码主线）

- v0.33.0 切换商汤内置卡片至官方 Responses API，修复非 OAuth Chat→Responses 上游方向、Antigravity 10 秒截断与 Codex 中文模型 ID 路由头，补充 Codex 上下文目录字段和余额卡片自定义 HTTPS 查询。无数据库迁移；详见 `HANDOFF.md`。

## 历史状态（v0.32.2，源码主线）

- v0.32.2 核查 OpenCode Zen 401：端点协议与官方文档一致，本机已保存的 Zen 凭据为含空白字符的多段文本；Zen/Go 供应商现拒绝保存此类值，测试给出明确鉴权提示。无数据库迁移。有效密钥需要用户在应用中替换并进行真实调用验收；交付状态见 `HANDOFF.md`。

## 历史状态（v0.32.1，源码主线）

- v0.32.1 修正 Antigravity 普通账号推理域名、上游请求体与 Claude SSE 调用方式；测试摘要增加安全的上游状态码。无数据库迁移；真实账号端到端未验收。交付状态见 `HANDOFF.md`。

## 历史状态（v0.32.0，源码主线）

- v0.32.0 新增 Antigravity OAuth 内置供应商、Google PKCE 登录和 Cloud Code Assist 专用协议适配，复用 GPT OAuth 前端规范；无数据库迁移。上游为未找到稳定公开合同的内部端点，真实账号端到端未验收。自动化测试 568/568；发布与同步状态见 `HANDOFF.md`。

## 历史状态（v0.31.1，源码主线）

- v0.31.1：编辑模型保存后，若 Codex 集成有效且网关运行，等待热重载完成后自动刷新 Codex 静态模型目录，确保上下文窗口及能力声明与编辑页一致；失败时保留既有目录并提示手动刷新。首页移除开关上方“网关服务”文字。无数据库迁移。
- 全量测试 549/549；WinUI Release 构建 0 错误、3 条既有警告。安装器与远端交付状态见 `HANDOFF.md`。

## 历史状态（v0.31.0，源码主线）

- v0.31.0 调整首页服务控制与 24 小时总 Token 卡片；模型编辑页移除 none/minimal 思考挡位并改为三列，新增可持久化上下文档位并同步至 Codex 目录。SQLite migration `202609290019_ProviderModelContextWindow`；旧模型默认 256k。
- Codex 目录/合并器、SQLite 迁移及上下文档位定向测试 27/27；全量测试 549/549；WinUI Release 构建 0 错误、3 条警告，自包含发布与版本门禁通过。安装器 `artifacts\LLMGateway-Setup-0.31.0.exe`（80,242,814 字节，SHA-256 `803851C8A9D42F93C91ADD65021874919ED60135E15EB39FFEDDDBEB5CEA98AB`）仅编译、未安装；未做桌面运行时验收。

## 历史状态（v0.30.0，源码主线）

- v0.30.0 在供应商详情额度参考区新增独立官方余额读取，适配 DeepSeek、Kimi/Moonshot、硅基流动、OpenRouter、MiniMax；未验证官方余额接口的供应商明确显示不支持，GPT OAuth 保留既有额度接口。余额密钥仅由服务器解密并投递至固定官方 HTTPS 主机；无数据库迁移。研究记录见 `docs/provider-balance-research-20260929.md`。
- ProviderBalanceClient 定向测试 19/19；本机回环权限下全量测试 543/543；WinUI Release 构建 0 错误、3 条既有警告，发布门禁通过。安装器 `artifacts\LLMGateway-Setup-0.30.0.exe`（80,262,248 字节，SHA-256 `2700E76D384EC6691DB7D578522CD054CF82F65FC5E965B25736D93969421EFB`）仅编译、未安装；真实供应商 API 与桌面运行时尚未验收。

## 历史状态（v0.29.0，源码主线）

- v0.29.0 修复 Codex 经 Chat 协议第三方供应商调用工具：命名空间函数与自由格式工具可转换并恢复原名，流式工具名延迟发布且补齐完成事件，并行调用正确回放；模型目录按编辑页默认/显式能力声明工具支持。无数据库迁移。
- 定向测试 46/46、全量测试 524/524（本机回环权限）；WinUI Release 构建、发布目录及版本门禁通过。安装器 `artifacts\LLMGateway-Setup-0.29.0.exe`（FileVersion `0.29.0.0`，80,187,255 字节，SHA-256 `9CC953EB738EA03C8E09C9E7416FFEB9AF59AF83744297AD72683E2E45086906`）仅编译，未安装；真实 Codex/第三方上游工具调用尚未验收。详情见 `HANDOFF.md`。

## 历史状态（v0.28.6，源码主线）

- v0.28.6 修复 Codex 中大多数模型缺少思考强度选项的问题：Codex reasoning 档位、文本与图片输入模态沿用“编辑模型”页的显式值和默认规则；合并同 slug 原生目录时也覆盖图片模态声明。无数据库迁移。
- Codex 模型目录/合并定向测试 12/12；WinUI Release 构建 0 错误、3 条既有警告；发布目录校验和版本门禁通过。安装器 `artifacts\LLMGateway-Setup-0.28.6.exe`（FileVersion `0.28.6.0`，80,236,980 字节，SHA-256 `2D487CF0CD1C39422400475F755CF77FDCD04B69FC2902D6E0E67B6D10DBC19F`）仅编译、未安装。
- 实现提交 `383f938f54720254f397b77078b361dfc1db4e3d` 已推送至 GitHub 私有分支并核验；0.28.4 安装包已移入回收站，本地仅保留 0.28.5 与 0.28.6，Git 源码历史保留。未替换运行实例，未做桌面 UI/真实 Codex 验收；使用新目录前需刷新 Codex 模型目录并重启 Codex。交付细节见 `HANDOFF.md`。

## 历史状态（v0.28.5，源码主线）

- v0.28.5 调整首页标题与复制 Base URL/端口设置入口，隐藏运行状态与 URL 明文行；统计按最近 24 小时展示九项指标，新增缓存输入与平均输出速度，最近请求改为框内滚动并隐藏流式状态（仅首页）。无数据库迁移。
- Release 构建 0 错误、3 条既有警告；版本门禁及自包含发布目录校验通过。安装器 `artifacts\LLMGateway-Setup-0.28.5.exe`（FileVersion `0.28.5.0`，80,210,942 字节，SHA-256 `BE4F511DC280E50727175C9DAFB75B683C1E032D14D86E542A4B168AFAC3E329`）仅编译、未安装；未运行测试、未做桌面 UI 验收。实现提交 `b1a6e92bc29485ec61bc67c20c1d3d7e8f031f13` 已推送至 GitHub 私有分支并核验；随后将 0.28.3 安装包移入回收站，本地仅保留 0.28.4 与 0.28.5，Git 源码历史保留。交付细节见 `HANDOFF.md`。

## 历史状态（v0.28.4，源码主线）

- v0.28.4 优化模型编辑页布局和能力设置：隐藏公开/上游模型 ID 及启用开关；以开关选择能力与思考强度，其他能力折叠，按新默认值填充未指定项；性能卡片置底并内联样本量，TTFT 改用秒。无数据库迁移。
- Release 构建 0 错误、3 条既有警告，自包含发布目录校验通过；安装器 `artifacts\LLMGateway-Setup-0.28.4.exe`（SHA-256 `B984E03AD271A3DEB2CA7AF98EAFEE79B9805232F38244B2336D05521C414E46`）只编译、未安装。本轮未运行测试套件；版本已推送至 GitHub 私有分支，运行时验收与交付细节见 `HANDOFF.md`。

## 历史状态（v0.28.3，源码主线）

- v0.28.3 实机定位并修复 GPT OAuth 供应商详情首次布局闪退：底部 `WrapGrid` 按钮行改为横向 `StackPanel`，事件绑定及功能不变。临时诊断逻辑已清除；无数据库迁移。
- 源码构建与已安装版均已实际点击进入详情，性能、额度和模型列表正常加载；全量测试 516/516。安装器 `artifacts\LLMGateway-Setup-0.28.3.exe`，FileVersion `0.28.3.0`，SHA-256 `A6D19411C65B22610012ECA1B7B1FF06B9B0291DE2DF564B5C99BEB1862A205D`；已覆盖安装到原 D 盘目录，`GET /` 返回 0.28.3。GitHub 与旧安装包清理状态见 `HANDOFF.md`。
- 当前开发分支：`codex/sidebar-provider-card-polish`；产品版本由根目录 `Directory.Build.props` 统一维护为 `0.28.3`。

## 历史状态（v0.28.1）

- v0.28.1 修正 GPT OAuth 套餐额度估算为同一组 5 小时/周额度观测、同一计费区间；观测或计费不完整、两档推算矛盾时不显示金额。统计区间统一改为近 7 天；性能样本说明折叠，供应商详情按钮重排，OAuth 登录/账号管理按钮按账号凭据状态互斥显示。无数据库迁移。
- 当前开发分支：`codex/sidebar-provider-card-polish`；产品版本由根目录 `Directory.Build.props` 统一维护为 `0.28.1`。发布测试/安装器信息见 `HANDOFF.md` 与 `CHANGELOG.md`。
- v0.28.1 Release 强制重编译 0 错误、6 条警告；额度配对/服务/端点定向测试 7/7，全量测试 516/516。安装器 `artifacts\LLMGateway-Setup-0.28.1.exe`：FileVersion `0.28.1.0`、76.5 MiB、SHA-256 `17CEF7D47739B0144EF7BC1D59959F773865BD5843C5673A48832FC3C24E2595`；仅编译校验，未运行或安装。未做桌面 UI 实际分辨率验收。
- 实现提交 `4484ff7140be7ee0eb9dad858d6a15f84f623bc2` 已推送并经远端指针核验；0.27.1 安装器已移入回收站，本地只保留 0.28.0 与 0.28.1 安装器，Git 源码历史保留。

## 历史状态（v0.28.0）

- v0.28.0 为 Codex OAuth 的 Responses 视觉探针补齐 `input_image` 测试；GPT OAuth 内置卡片加入连接测试且不可删除；额度区可获取 OAuth Credits 余额；灵感评审中编辑页锁定重新评审；Codex 目录思考档位只使用用户在 Gateway 模型设置中的显式标注。无数据库迁移。
- 当前开发分支：`codex/sidebar-provider-card-polish`；产品版本由根目录 `Directory.Build.props` 统一维护为 `0.28.0`。发布测试/安装器信息见 `HANDOFF.md` 与 `CHANGELOG.md`。
- v0.28.0 全量测试 512/512，Release 强制重编译 0 错误、3 条既有警告；安装器只构建与校验，未运行或安装。未进行桌面 UI / 真实 OAuth 验收。

- v0.24.4 将 OpenCode Zen/Go、商汤日日新新版/旧版与 GPT OAuth 作为固定内置卡片显示；缺少记录的卡片首次打开时才保存默认配置。移除“添加内置供应商”“GPT OAuth”和列表“刷新”按钮；详情返回移至页头原刷新按钮位置。GPT OAuth 不能删除，API Key 未配置时不显示启用/测试操作并阻止模型测试。无数据库迁移。
- v0.24.4 Release 强制重编译 0 错误、3 条既有警告；全量测试受限环境 417/418（OAuth 回环监听），提升本机监听权限后 418/418；版本门禁通过。未启动桌面 UI 或触碰现有本机实例/用户数据，因此未做真实窗口验收。
- v0.24.4 安装器 `artifacts\LLMGateway-Setup-0.24.4.exe`：FileVersion `0.24.4.0`、75.9 MiB、SHA-256 `A2960D4743352BE4710382F28716AC88ED9F8F4A45C3B0756B26F7EFDB53B7EE`；只编译，不运行或安装。实现提交 `6d18836887c9cbefb882291bc03dde3c163aea85` 已推送并通过 GitHub 远端指针核验；0.24.2 安装器已移入回收站，本地仅保留 0.24.3 与 0.24.4。Git 源码历史不清理、不改写。
- 当前开发分支：`codex/sidebar-provider-card-polish`；产品版本由根目录 `Directory.Build.props` 统一维护为 `0.24.4`。
- v0.24.3 移除供应商卡片重复的“移除”按钮；灵感编辑页点击附图复制到剪贴板。模型测试对话框测试套件选项改为横向排列、冗长结果摘要精简为可播报的状态提示，结果卡片横向 Stretch；仅改 UI，未改测试调度/服务层，无数据库迁移。
- v0.24.3 Release 强制重编译 0 错误、3 条既有警告；受限环境全量测试 417/418（OAuth 回环监听权限），允许本机监听后 418/418。版本门禁通过。未完成 IDE 预览或桌面多分辨率运行时验收：未发现 Visual Studio/Designer，且另一安装实例正在使用本机固定数据目录；未操作该实例或用户数据。
- v0.24.3 安装器 `artifacts\LLMGateway-Setup-0.24.3.exe`：FileVersion `0.24.3.0`、75.9 MiB、SHA-256 `77C1C1B26B8198750CC3D5D6F0354A10E8C9B564AB547E18B778871C53BE3545`；只编译，不运行或安装。功能分支已推送至 GitHub 私有仓库并通过远端指针核验；0.24.1 已移入回收站，目前仅保留 0.24.2 与 0.24.3 安装器。
- v0.24.2 将灵感列表底栏的“合并”移至右侧；项目名从侧边栏标签移至动态窗口标题“侧边栏-项目名”；供应商卡片名称加粗并移除 URL、测试并发/超时和启用状态文字，OAuth 卡片隐藏登录及账号管理按钮（详情页操作保留）。删除/移除两按钮仍调用同一删除处理器；无数据库迁移。
- v0.24.2 Release 强制重编译 0 错误、3 条既有警告；受限环境全量测试 417/418（OAuth 回环监听权限），本机监听权限下 418/418。未启动桌面 UI 截图验收或触碰用户数据。
- v0.24.2 安装器 `artifacts\LLMGateway-Setup-0.24.2.exe`：FileVersion `0.24.2.0`、75.9 MiB、SHA-256 `7C99C9B8726B23597B542B3B5AAA6ED7A985E628F2311B890FB8683DA238320B`；仅编译，不运行或安装。功能分支已推送到 GitHub 私有仓库；远端指针核验通过后将旧安装器移入回收站，目前仅保留 0.24.1 与 0.24.2。
- v0.24.1 将项目菜单改由右侧导航按钮悬停触发，按钮在一级页显示三横线、二级页变为返回；主窗口入口移至项目菜单顶部。移除项目名标签上的菜单触发和编辑页独立返回按钮。新增 ISidebarPageNavigation 与 IProjectScopeAwarePage 供后续侧栏页面统一实现层级返回和项目作用域切换；无数据库迁移。
- v0.24.1 Release 强制重编译 0 错误、3 条既有警告；全量测试受限环境 417/418（OAuth 回环监听权限），允许本机监听后 418/418。未启动 UI 或触碰用户数据。
- v0.24.1 安装器 `artifacts\LLMGateway-Setup-0.24.1.exe`：FileVersion `0.24.1.0`、75.9 MiB、SHA-256 `3F3EA8E659A56FE4B83D758ED7218D34414F2FE17523C4DCC8ACE0BF4B729302`；只编译，未运行或安装。
- v0.24.0 新增近 30 天 API 性能统计，按模型和供应商汇总上游尝试：未取消请求的 HTTP 2xx 成功率、平均 TTFT，以及输出 Token 总量/可测生成时长的加权速度；显示各指标采样数，并排除 `test-` 模型诊断请求。数据展示于模型编辑与供应商编辑卡，复用当前 usage ledger 字段，无迁移。
- v0.24.0 定向性能/SQLite 测试 13/13；Release 强制重编译 0 错误、3 条既有警告；全量测试受限环境 417/418（OAuth 回环监听权限），允许本机监听后 418/418。未启动 UI 或触碰用户数据。
- v0.24.0 安装器 `artifacts\LLMGateway-Setup-0.24.0.exe`：FileVersion `0.24.0.0`、75.9 MiB、SHA-256 `BFF916D8F90E0E9CCFEA65003928B771DD3D96B8676A5B075C1E53BDE97C6FEC`；只编译，未运行或安装。
- v0.23.1 将 OpenCode Zen/Go、商汤日日新新版/旧版的添加入口放在供应商列表中，与通用供应商分开；内置供应商可编辑和启停但不可删除（列表详情均隐藏删除操作，删除处理器也拒绝）。GPT OAuth 卡片精简账号/授权/启停说明，供应商开关移到卡片按钮行右对齐，供应商名称放大。无数据库迁移。
- v0.23.1 Release 应用/XAML 编译和版本门禁通过，0 错误、3 条既有警告；未运行全量测试、未做桌面 UI 验收或触碰用户数据库。
- v0.23.1 管理安装器：`artifacts\LLMGateway-Setup-0.23.1.exe`，FileVersion `0.23.1.0`、75.9 MiB、SHA-256 `AF8CC39FCCD5D27398454E71BE1CACC345D415ED4A4ADB9E50CF86931FFB3BD8`；仅编译，不运行或安装。
- v0.23.0 新增 OpenCode Zen/Go 内置供应商与专用请求头适配。官方客户端对 Zen、Go 都发送 OpenCode 专属头；支持 Chat Completions/Responses，按模型选择上游协议。商汤当前 SenseNova 6.8 API 保持 OpenAI-compatible；旧版 Fusion API 使用独立适配（`max_new_tokens`、图片 URL、响应/SSE 包装转换）。无数据库迁移。
- v0.23.0 Release 强制全量重编译 0 错误、3 条既有警告；全量测试 405/405。未做桌面 UI、真实 OpenCode 或 SenseNova 请求验收。研究证据见 `docs/provider-opencode-sensenova-research-20260925.md`。
- v0.23.0 管理安装器：`artifacts\LLMGateway-Setup-0.23.0.exe`，FileVersion `0.23.0.0`、76 MiB、SHA-256 `CA2B1A4EACD064D712B7897F9A6DB1CCFD465E93DD61E77BBFBE4EBF270E678C`；仅编译，不运行或安装。
- v0.22.2 移除模型卡片 Fast 开关与启用开关之间的弹性空白列，两个开关相邻排列，优先保证启用开关在窄卡片上完整显示。无数据库迁移。
- v0.22.2 Release 强制重编译 0 错误、3 条既有警告；受限环境全量测试 389/390（OAuth 回环监听权限失败），开放本机回环监听后 390/390 通过。未做桌面 UI 验收，无数据库迁移。
- v0.22.2 安装器：`artifacts\LLMGateway-Setup-0.22.2.exe`，FileVersion `0.22.2.0`、75.9 MiB、SHA-256 `65816F3C7589237BD0E4D93C13C22ACDF82764909BB6F7205E843B6E9ADFC7D5`；只编译，不运行或安装。
- v0.22.1 移除 OAuth 供应商独立的“获取模型”按钮，模型添加流程不变；移除模型卡片编辑按钮，点击模型卡片非操作区域进入编辑，测试/删除/复制 ID 与开关保留各自功能；隐藏模型卡片开关的“开/关”标签。无数据库迁移。
- v0.22.1 Release 强制重编译 0 错误、3 条既有警告；全量测试在提升本机 OAuth 回环监听权限后 390/390 通过。未做桌面 UI 验收，无数据库迁移。
- v0.22.1 安装器：`artifacts\LLMGateway-Setup-0.22.1.exe`，FileVersion `0.22.1.0`、75.9 MiB、SHA-256 `26C7BCAFF7C0783DB99787C4BCE5F81D88B232A3C9A00F74F5DC93324ECB08A0`；只编译，不运行或安装。
- v0.22.0 精简供应商详情和模型卡片；编辑卡在限额参考关闭时按自身内容高度布局，已添加模型区加入卡片背景。并发和超时设置移入批量测试范围窗口，并保存回供应商配置；默认超时 10 秒，可清空为不限时。注意并发也用于竞争池请求，超时影响供应商上游请求。基础测试现为文本/工具/图片，其他测试留在详细测试；模型卡简化为名称、综合成本和基础测试摘要，新增按 GatewayCatalog 规则复制真实下游 ID，Fast 与启用开关重排。无数据库迁移。
- v0.22.0 Release 强制重编译 0 错误、3 条警告；基础摘要定向测试 9/9，全量测试 390/390。未做桌面 UI/真实剪贴板接收端验收。
- v0.22.0 安装器：`artifacts\LLMGateway-Setup-0.22.0.exe`，FileVersion `0.22.0.0`、75.9 MiB、SHA-256 `40880AFDC51241111957FD6221939D481018E4BC8D7303C16975E3EF5B1A593B`；只编译，不运行或安装。
- v0.21.0 优化灵感评审提示词，专注当前灵感的项目可行性、实施注意点和提示词优化；不再读取/参考其他灵感及其优先级。新增多选“需求合并”页，来源卡片位于上方，模型合并提示词位于下方；合并请求包含所选正文和附图多模态内容，不发送优先级/评审信息，附图总量上限 20 MiB。无数据库迁移。灵感提示词定向测试 9/9；全量测试受限环境 380/381（OAuth 回环监听权限失败），允许本机测试监听后 381/381；Release 强制重编译 0 错误/3 条既有警告。未做桌面 UI/真实视觉模型验收。
- v0.21.0 安装器：`artifacts\LLMGateway-Setup-0.21.0.exe`，FileVersion `0.21.0.0`、75.9 MiB、SHA-256 `B4DEAD86BC5A87273FA36614D4EB280FA604E7AC5652014DFB538A1F8F0BA516`；只编译，不运行或安装。
- v0.20.6 编辑页文字未保存时底部状态条为黄，未改动/保存成功为绿；新建输入框底条为绿。未保存确认框删除说明句并调整按钮顺序。项目菜单卡片扩展至与顶部按钮左右对齐，卡片内右侧以竖线隔出约两个汉字宽的删除区；双击确认文案缩短为“确认”。无数据库迁移。
- v0.20.6 Release 强制重编译 0 错误、3 条既有警告；全量测试 372/372。安装器 `artifacts\LLMGateway-Setup-0.20.6.exe`，FileVersion `0.20.6.0`、75.9 MiB、SHA-256 `722F8BE8374914F737DB554236FB48BD2B47DBB47A6B9C1659A9417ECB1CE38C`；只编译，不运行或安装。未做桌面 UI 截图验收。
- v0.20.5 使用不透明系统底色绘制项目菜单；活动/归档列表滚动条延至窗口内容区右缘，卡片保留滚动间隔。移除列表 InfoBar 提示卡片、创建图片暂存提示和卡片区域悬停说明；复制不做剪贴板格式回读/错误提示，点击后尽力复制并把活动条目标为在审；未保存修改对话框改为可换行的竖向操作布局。无数据库迁移。
- v0.20.5 Release 强制重编译 0 错误、3 条既有警告；全量测试 372/372。安装器 `artifacts\LLMGateway-Setup-0.20.5.exe`，FileVersion `0.20.5.0`、75.9 MiB、SHA-256 `D10C5FAE0F07029FDFA9BF37809A7D6D6BBA6C67B1D2035BFC136CDDDA1AEF28`；只编译，不运行或安装。未做桌面 UI/剪贴板接收端验收。
- v0.20.4 将侧栏标签行从 56 缩至 44 DIP，返回/打开主窗口按钮从 40 缩至 32 DIP，项目标签文字和间距同步收紧，主窗口图标改为房子；项目菜单统一使用卡片主题资源并自动填满标签右侧可用空间、随窗口缩放。无数据库迁移。
- v0.20.4 Release 强制重编译 0 错误、3 条既有警告；全量测试 372/372。安装器 `artifacts\LLMGateway-Setup-0.20.4.exe`，FileVersion `0.20.4.0`、75.9 MiB、SHA-256 `551ED055C5CDD08640B07676761E9A4A3E749D57D1A40E7842C71E6D25EAF84C`；只编译，不运行或安装。未做桌面 UI 截图验收。
- v0.20.3 修复侧栏项目菜单悬停误关闭：改为同视觉树浮层；标签行按钮垂直居中，主窗口入口固定最右。归档超过 7 天会在加载时和应用运行期间每小时自动清理所有工作区条目，级联移除评审/附件记录并清理对应图片；活动和较新归档保留。无数据库迁移。
- v0.20.3 Release 强制重编译 0 错误、3 条既有警告；仓储测试 9/9，全量测试 372/372。安装器 `artifacts\LLMGateway-Setup-0.20.3.exe`，FileVersion `0.20.3.0`、75.9 MiB、SHA-256 `66E5F55977DBED692338D9617AF6374CA4DC90F7F408DDAE6A199A6920AD1558`；只编译，不运行或安装。未做桌面 UI 实时验收。
- v0.20.2 细化外置侧边栏：项目菜单未绑定文案、悬停自动关闭、自适应宽度及无横向滚动；窗口/导航和托盘项标题分别为“侧边栏”/“外置侧边栏”；编辑页标签行提供图标式返回和打开主窗口，移除说明行与显式保存按钮但保留 Ctrl+S；评审标题简化、无结果灰化显示“未评审”、空附件无提示，灵感卡片隐藏评审正文/状态而保留彩色边框。无 schema migration。
- v0.20.2 Release 强制重编译 0 错误、3 条既有警告；按本轮约定未新增或运行测试，未做桌面 UI 交互验收。安装器 `artifacts\LLMGateway-Setup-0.20.2.exe`，FileVersion `0.20.2.0`、75.9 MiB、SHA-256 `DE56EE71A3DD42344EC5211D15B32AECE7A783FB7F324219E972F78128AAD5EF`；只编译，未运行或安装。
- v0.20.1 将项目菜单的“未绑定 · 查看灵感”按钮接到未绑定活动列表；现有归档入口及删除项目后的归档流程不变。本机原有 `local` 灵感已通过单个 SQLite 事务绑定至登记目录 `E:\07Code\LLM gateway` 对应的项目工作区，仅更新 `WorkspaceId`，保留条目、附件、评审及原归档状态；无 schema migration。
- v0.20.1 Release 强制重编译 0 错误、3 条既有警告；按请求未新增/运行测试，未做桌面 UI 交互验收。安装器 `artifacts\LLMGateway-Setup-0.20.1.exe`，FileVersion `0.20.1.0`、75.9 MiB、SHA-256 `36693EDE5FBC81CC6E36AFE11FD021355CBB06E21ECCCD5EFB3116F99DE1ECA6`；只编译，未运行或安装。
- v0.20.0 安装器：`artifacts\LLMGateway-Setup-0.20.0.exe`，FileVersion `0.20.0.0`、75.9 MiB、SHA-256 `D6A2B24480EAD42C008BB4317F39C65ECCD0B2CF7C2ACBC74C61F7D99FF83E88`；只编译，不运行或安装。
- v0.19.3（历史）评审输出可写回 P0–P3、优先级与评审结果事务保存，并压缩灵感卡片/底栏；详细验证和安装器摘要见 CHANGELOG.md。
- 当前运行中的用户实例是否已部署必须以实际 `GET /` 版本为准；源码版本、已构建、已发布、已部署、线上验证是五个不同状态。

<!-- 历史版本快照：

- 当前开发分支：`codex/inspiration-review-priority-compact-ui`；产品版本由根目录 `Directory.Build.props` 统一维护为 `0.19.3`。
- v0.19.3 让评审模型输出 P0–P3 时直接更新灵感优先级，输出 `null` 保留现有值；评审结果与优先级在 SQLite 事务中原子完成，并校验评审前更新时间以避免覆盖并发用户修改。压缩卡片和底栏控件，适配窄窗口；无数据库迁移。Release 0 错误/3 条既有警告，灵感解析/仓储测试 26/26，提权全量测试 371/371；安装器摘要见 CHANGELOG.md。
- v0.19.3 安装器：`artifacts/LLMGateway-Setup-0.19.3.exe`，FileVersion `0.19.3.0`，75.8 MiB，SHA-256 `02584F6721AFF01C27F34EDADC11763DADC8AA85572A1B66BF8959E7215B3B1C`；仅编译，不运行或安装。未做桌面 UI 截图验收。
- v0.19.2 修复此前全量测试剩余的 8 项：修正 5 个 CompositeModelCost `[InlineData]` 类型、成本用例期望值、配额窗口锚点/校准时间夹具；修复无基线配额恢复未查询 `ArmedAtUtc` 之后首笔调用的实现缺陷，并新增边界回归。无数据库迁移；Release 强制重编译 0 错误、3 条既有警告，全量测试 364/364 通过。
- v0.19.2 安装器：`artifacts/LLMGateway-Setup-0.19.2.exe`，FileVersion `0.19.2.0`，75.8 MiB，SHA-256 `DC64C720178840F0209C2A22F9A7ED5C9A71AB33A3A9642D8B3E5C96CC8BC0B7`；仅编译，不运行或安装。
- v0.19.1 继续缩小灵感卡片的优先级/复制/在审/归档按钮；移除缩略图复制后不可靠的剪贴板格式反查，避免已复制却显示失败。无数据库迁移。灵感定向测试 14/14；提权全量测试 361 项 = 353 通过、8 失败（5 个 CompositeModelCost 用例数据类型错误、1 个成本测试期望值错误、1 个周期窗口测试输入/断言矛盾、1 个无基线配额恢复实现缺陷）；受限环境中的 OAuth 回环监听失败在提权后通过。详细见 CHANGELOG.md。
- v0.19.1 安装器：`artifacts/LLMGateway-Setup-0.19.1.exe`，FileVersion `0.19.1.0`，75.8 MiB，SHA-256 `C81D911BBEF5A7487D144FA038CF74CE6B6D22A44546720FF392069F89A5CAD5`；仅编译，不运行或安装。
- v0.19.0 压缩灵感卡片的间距、字号、按钮和缩略图，保留标题最多两行并显示最多三行评审内容；修复窄窗口归档页标题挤压；新建/编辑输入框默认两行并随内容自适应增长；活动和归档列表统一按在审、P0→P3、创建时间新到旧排序；点击卡片附图复制位图。无数据库迁移。定向测试 14/14；Release 强制重编译 0 错误、3 条既有警告；全量测试 361 项 = 352 通过、9 项既有成本/额度及 OAuth 回环环境失败。未做桌面 UI 或真实剪贴板接收端验收。
- v0.19.0 安装器：`artifacts/LLMGateway-Setup-0.19.0.exe`，FileVersion `0.19.0.0`，75.8 MiB，SHA-256 `8E8E32C5F36A8E83BDDEF843550758FFA745E1A5D523E3D1D18E06DCFE56AA09`；只编译，未运行或安装。
- v0.18.0 灵感新建/复制成功浮窗、图文剪贴板、卡片标题/边框颜色、输入框布局、侧栏宽度、自动评审队列与 To Do 登录说明；定向测试 11/11，Release 重编译 0 错误、3 条既有警告；全量测试 358 项 = 349 通过、9 项既有成本/额度及 OAuth 回环环境失败。安装器及完整记录见下方历史版本。
- v0.18.0 修复灵感新建/复制成功浮窗、复制图文格式、卡片标题与评审颜色、输入框布局、侧栏最小宽度和 To Do 登录说明。自动评审只恢复并持久化本次新建时登记的 ID；既有未评审条目和编辑后的条目不会被自动补评。无数据库迁移；灵感内容/RTF/自动评审选择策略定向测试 11/11；Release 强制重编译 0 错误、3 条既有警告；全量 358 项 = 349 通过、9 项既有成本/额度及 OAuth 回环环境失败。未做桌面 UI、目标应用剪贴板接收验收或真实 To Do OAuth/Graph。
- v0.18.0 安装器：`artifacts/LLMGateway-Setup-0.18.0.exe`，FileVersion `0.18.0.0`，75.8 MiB，SHA-256 `6F3355F456BC99514BC0E21E5A3DF851E84927347E411A86F38ABEB518A23FE0`；仅编译，未运行或安装。
- v0.17.0（历史）：To Do 登录提供项目方公开 Client ID 构建期配置和自定义应用入口；无数据库迁移。To Do 服务回归 5/5；真实 OAuth/Graph 未验收。安装器信息见 `HANDOFF.md` 与历史交付记录。
- 最新源码已包含搜索 RPM 限制/配额持久化、并发配额防丢更新、Race 空结果兜底、DSH `max_uses` 调度提示、搜索错误脱敏、MCP 识图有界读取/日志脱敏、DeepSeek Race reasoning replay，以及内置 OpenAI/Codex OAuth 默认参数、「GPT OAuth」本机账号卡片、一键浏览器 PKCE 登录、OAuth 模型目录获取和 Responses 模型测试、ID token 身份解析、账号 ID 请求头、OAuth 配置快照热重载、脱敏状态诊断、稳定错误码和设置页 DPAPI client_secret 保存。
- 当前运行中的用户实例是否已部署必须以实际 `GET /` 版本为准；源码版本、已构建、已发布、已部署、线上验证是五个不同状态。
-->
- v0.16.9 修复灵感复制的格式优先级：剪贴板只发布纯文本与内嵌文字/全部图片的标准 HTML，不再独立提供位图或文件列表；编辑输入框按换行与自动折行动态测量高度，评审结果随内容扩展，并移除重复的“灵感内容（第一行 = 标题）”标签。定向测试 14/14；Release 强制重编译 0 错误、3 条既有警告；全量测试 351 项 = 342 通过、9 项既有成本/配额/回环环境失败；未进行桌面实时粘贴验收，无数据库变更。
- v0.16.9 安装器：`artifacts/LLMGateway-Setup-0.16.9.exe`，FileVersion `0.16.9.0`，75.8 MiB，SHA-256 `13E89E2C7806AD9F85ECEAF9A796EBD689471C95D374282EBEE8604931F9721D`；仅编译，未运行或安装。
- v0.16.8 修复灵感卡片复制附图：剪贴板包包含标准化 HTML、首张位图及全部图片文件，读取失败会提示。灵感定向测试 13/13；Release 强制重编译 0 错误、3 条既有警告；全量测试 350 项 = 341 通过、9 项既有成本/配额/回环环境失败；未进行桌面实时剪贴板验收，无数据库变更。
- v0.16.8 安装器：`artifacts/LLMGateway-Setup-0.16.8.exe`，FileVersion `0.16.8.0`，75.8 MiB，SHA-256 `1CD5FF309C0C31305AD512F2C85583A2B434D66C6D30CF8FC70427915D514D2D`；仅编译，未运行或安装。
- v0.16.7 安装器：`artifacts/LLMGateway-Setup-0.16.7.exe`，FileVersion `0.16.7.0`，75.8 MiB，SHA-256 `2E6C11A97ED7FD64C297BD69B7F902928C3221044EB81DCB19EFF238C427D0F2`；仅编译，未运行或安装。
- v0.16.6 灵感创建页以待保存图片预览区替换顶部自动评审/保存控件行（支持移除待保存图片）；卡片右侧显示首张附件缩略图及多图数量，缩略图限制解码尺寸。灵感内容/附件定向测试 13/13；Release 重编译 0 错误、3 条既有警告；全量测试 350 项 = 341 通过、9 项既有成本/配额/回环环境失败；未进行桌面 UI 截图验收，无数据库变更。
- v0.16.6 安装器：`artifacts/LLMGateway-Setup-0.16.6.exe`，FileVersion `0.16.6.0`，75.8 MiB，SHA-256 `588E1FAEA3394A5F7E7CFA292C11001B471A76F1A05C6CD5F74C8065B96419A0`；仅编译，未运行或安装。
- v0.16.5 修复剪贴板 BMP/DIB 等位图 MIME 类型被误拒：通过 Windows 位图解码自动识别并统一编码成 PNG，添加原始数据/像素/输出大小边界。灵感内容/附件定向测试 13/13；Release 重编译 0 错误、3 条既有警告；全量 350 项 = 341 通过、9 项既有成本/配额/回环环境失败；未进行桌面剪贴板实时验收；无数据库变更。
- v0.16.5 安装器：`artifacts/LLMGateway-Setup-0.16.5.exe`，FileVersion `0.16.5.0`，75.8 MiB，SHA-256 `2360DD49EAFE07756DEA51FEC4C9879F34A9D5D87E6D5889A2ECF3EF6782312C`；仅编译，未运行或安装。
- v0.16.4 修复灵感创建/编辑框 Ctrl+V 粘贴图片附件，并修正文本编辑页的未保存判定（语义比较、固定原文快照）；内容/附件定向回归 13/13。无数据库变更。Release 重编译 0 错误、3 条既有警告；全量 350 项 = 341 通过、9 项既有成本/配额/沙箱回环失败；未进行桌面 UI/真实 OAuth 验收。
- v0.16.4 安装器：`artifacts/LLMGateway-Setup-0.16.4.exe`，FileVersion `0.16.4.0`，75.8 MiB，SHA-256 `7C9CD79855264BB65E3C1184E732DD5140B2C8D5BD36F3185511CE97C23D3B0D`；仅编译，未运行或安装。
- v0.16.3 精简 OAuth 供应商额度指示卡片：隐藏窗口分钟数和来源说明，仅保留下次重置倒计时；API Key 限额信息显示不变。无数据库变更。Release 重编译 0 错误、3 条既有警告；全量 347 项 = 338 通过、9 项既有成本/配额/沙箱回环失败；未进行桌面 UI/真实 OAuth 验收。
- v0.16.3 安装器：`artifacts/LLMGateway-Setup-0.16.3.exe`，FileVersion `0.16.3.0`，75.8 MiB，SHA-256 `67697D9935B5D75B76EB0B592A0698F05E720297BECFA8753C2D711DA9A0E2A5`；仅编译，未运行或安装。
- v0.16.2 修复 Codex OAuth Fast 请求参数：将被拒绝的 `service_tier=fast` 映射为等价兼容值 `priority`；定向回归 12/12；全量 347 项 = 338 通过、9 项既有成本/配额/沙箱回环失败。未发送真实 OAuth 账号请求。
- v0.16.2 安装器：`artifacts/LLMGateway-Setup-0.16.2.exe`，FileVersion `0.16.2.0`，75.77 MiB，SHA-256 `23A1E11290400A2D0D12B703BDEC1274CCDC3CF3DD10AE2381A7ACCEB858A8DF`；只编译，不运行或安装。
- v0.16.1 将 To Do 设置放入主窗口设置页，灵感编辑/归档改为独立页面，列表移除全量轮询并按条目增量同步，修复周期性卡片跳动；底栏固定、卡片宽度铺满、P1/P2/P3 为黄/蓝/灰。不自动删除过期归档。定向测试 35/35；全量 347 项 = 338 通过、9 项既有成本/配额/沙箱回环失败。未启动桌面 UI 或真实 To Do OAuth/Graph。
- v0.16.1 安装器：`artifacts/LLMGateway-Setup-0.16.1.exe`，FileVersion `0.16.1.0`，75.76 MiB，SHA-256 `4C8279BE3A7981D2BA352483E0ACE22E4BC5A26069C0E6DC10E5FBBFC2215683`；只编译、未执行或安装。
- v0.16.0 重排外置灵感窗口为三行内容输入、单行保存、可滚动卡片列表、单行底部开关；支持 Ctrl+S、首行标题解析、卡片点击编辑、彩色优先级、复制内容/图片并标记在审，以及在审蓝色描边。窗口按 DPI 设置最小尺寸、默认不置顶以适配 Windows 分屏；模型设置移至主窗口“模型选择器”。沿用 v0.15.0 SQLite schema 和设置键，无新增迁移；详细记录见 `CHANGELOG.md` / `HANDOFF.md`。
- v0.16.0 交付安装器：`artifacts/LLMGateway-Setup-0.16.0.exe`，FileVersion `0.16.0.0`，75.8 MiB，SHA-256 `FA984FABD3B3A34F41222B15284596160DC5C72CADC894CB39F8C7ACEEBD9457`。安装器只编译，未执行或安装。
- v0.15.0 新增外置灵感侧栏、SQLite 灵感/评审/附件数据、创建型 MCP 工具与可选 Microsoft To Do 单向导出；详情见 `CHANGELOG.md` 与 `HANDOFF.md`。
- v0.14.0 在 OAuth 模型卡片提供按模型保存的“1.5x”开关；启用时 Codex OAuth Requests 使用 `service_tier=fast`，关闭时保留调用方值。`provider_models.UseFastMode` 默认 false；仅 Codex OAuth 的 Chat→Responses、Responses 与模型测试路径读取此设置，API Key 路径不读。
- v0.14.0 验证：Release 强制重编译 0 错误、3 条既有警告；定向回归 18/18；全量 312 项 = 303 通过、9 项既有成本/配额/沙箱回环失败。self-contained 安装器 `artifacts/LLMGateway-Setup-0.14.0.exe` 75.6 MiB，FileVersion `0.14.0.0`，SHA-256 `E5F7BDCF5AFE44092B18362F07674B75049138288BE10E4136B1648ECE380AB7`；发布门禁通过。未运行安装器或真实 OAuth；本机已有实例运行，未启动开发版进行截图验收。
- v0.13.0 更新内置 Codex OAuth 客户端标识至 `0.156.1`（Catalog `client_version`/`User-Agent`/`Version` 与 Responses `User-Agent`/`Version` 同步）；OAuth 模型列表继续展示账号目录返回的全部有效 ID，不静态伪造模型。
- v0.13.0 的交付目标是版本绑定的 Inno Setup 管理安装包 `artifacts/LLMGateway-Setup-<version>.exe`，用户手动运行/选择路径；构建期间仅在系统临时目录生成发布负载，不识别开发目录，不安装或启动应用。需要 Inno Setup `ISCC.exe`。
- v0.13.0 验证：Release 强制重编译 0 错误、3 条既有警告；OAuth 客户端定向测试 15/15 通过；全量 308 项 = 299 通过、9 项既有成本/配额/沙箱回环失败。安装器 FileVersion `0.13.0.0`、75.5 MiB、SHA-256 `B221449A836009A96B8C53CAEFBB8B646B9ADE2C197DA6F0C1CF352731318F3D`。未运行真实 OAuth 请求或安装器。
- v0.12.4 新增 OpenAI OAuth 账号实时额度读取：通过受保护的 `/admin/oauth/codex/usage` 获取 5 小时/周窗口、重置时间、Credits 与计划信息，并在供应商详情页“限额参考”中独立展示；失败不会影响网关路由或模型调用。
- v0.12.5 将 OAuth 账号额度接入既有“限额参考”控件：直接复用 5 小时/周 `QuotaRing`、颜色状态、已用/剩余文本与刷新区域；OAuth 隐藏 CNY 配置/校准/月度卡片，API Key 供应商行为不变。
- v0.12.6 新增 OAuth 额度快照（保留 90 天）与套餐周期推算：当前模型价格重新计算 Token 计费，与同一重置周期内账号百分比增量匹配，结果仅展示为推算值/下界，不修改限额配置或网关行为。
- v0.12.7 打开 OAuth 供应商详情时先显示最近一次成功保存的额度快照，再执行实时刷新；实时刷新失败保留旧额度并提示状态，API Key 供应商行为不变。
- v0.12.8 从其他页面进入供应商详情、托盘恢复窗口和供应商列表打开详情时都会重新获取额度；OAuth 重置时间按剩余间隔自适应显示天/小时/分，API Key 流程不变。
- v0.12.9 将 OAuth 倒计时向下显示到分钟（例如“2小时30分”），并把左侧 NavigationView 展开宽度从 220 DIU 缩小到 190 DIU。
- v0.12.10 将左侧 NavigationView 展开宽度进一步缩小到 170 DIU。
- v0.12.11 在 Codex OAuth 账号模型目录未提及新发布模型时补入 GPT-6 Sol/Luna；账号目录明确隐藏或标记 API 不支持时仍遵从该结果。新增独立 `max` 思考强度，避免与 `xhigh` 混淆。Release 全量编译 0 错误、3 条既有警告；自包含包门禁通过（685 文件、3 XBF、5 PRI、运行时文件齐全，FileVersion 0.12.11.0）；本轮未运行测试。
- v0.12.12 移除 OAuth 模型目录的隐藏/不支持过滤与 GPT-6 Sol/Luna 静态兜底：目录返回的所有有效模型 ID 均展示；Release 编译 0 错误、3 条既有警告，自包含包门禁通过（685 文件、3 XBF、5 PRI、运行时文件齐全，FileVersion 0.12.12.0）；单元测试未运行。
- v0.12.10 验证：Release 强制重编译 0 个错误、3 个既有警告；全量测试 **307 项，298 通过、9 项既有基线/本机环境失败**；版本门禁通过。
- v0.12.9 验证：Release 强制重编译 0 个错误、3 个既有警告；全量测试 **307 项，298 通过、9 项既有基线/本机环境失败**；自包含发布包门禁通过。
- 当前完整测试结果应以本轮命令输出为准：v0.19.3 正常本机权限下全量 **371/371 通过**；受限环境因无法启动本机 `HttpListener` 有 1 项 OAuth 回环测试失败。v0.19.2 全量 **364/364 通过**；v0.19.1 灵感内容/卡片排序 **14/14 通过**，v0.18.0 灵感内容/RTF/自动评审选择策略 **11/11 通过**，v0.17.0 To Do 账号服务定向测试 **5/5 通过**，v0.16.2 Fast/OAuth 定向回归 **12/12 通过**，v0.16.1 灵感内容/SQLite/To Do 定向回归 **35/35 通过**。未进行桌面 UI、真实 Microsoft OAuth/Graph、真实剪贴板接收端或远端 GPT OAuth 验收。

## 命令速查（全部在 `E:\07Code\LLM gateway`）

```powershell
$env:MSBUILDDISABLENODEREUSE = '1'
$env:DOTNET_CLI_USE_MSBUILD_SERVER = '0'
dotnet restore LLMGateway.slnx -p:EnableMsixTooling=false
dotnet build LLMGateway.slnx -c Release -p:EnableMsixTooling=false --no-restore --no-incremental -m:1 -nodeReuse:false
dotnet test tests/LLMGateway.Tests -c Release --no-build --no-restore -m:1
dotnet run --project src/LLMGateway.Server
pwsh -File eng/Build-Installer.ps1
# 兼容入口：输出同一版本绑定安装器，而非散装应用目录
pwsh -File eng/Publish-App.ps1
```

安装器只编译、不自动运行；不要替用户执行或安装 setup。不要再将 loose publish 文件夹作为本项目交付物。

冒烟：隔离启动后 `GET /` 应返回当前版本；`/v1/models`、`/mcp` 无 Key 应返回 401。不要用开发探针直接触碰正在运行的 8317/3080，除非明确进行线上验收。

## 架构要点（改动前必读）

- **单一入口**：`GatewayHost.CreateHost()` 是唯一 host 构建点（Server 独立进程与 App 内嵌共用）。
  新端点/新 DI 注册都加在这里；`MapResponsesEndpoint` 等按此模式扩展。
- **配置加载**：`GatewayRuntimeConfiguration`（单例）持有 `GatewayCatalog` 内存快照 + 热重载。
  App 保存后写 `reload.requested` 信号文件 → `GatewayReloadWatcher`（1.5s 轮询）→ `ReloadAsync()`。
  新设置项 = app_settings 表加 Key + ReloadAsync 里读 + 属性暴露。
- **模型可见性**：`GatewayCatalog.GetEnabledModels()` 返回「显式映射（Direct/竞争池）+ 所有已启用供应商模型（天然暴露）」。
  天然暴露 ID 首选 **`供应商名称/模型名称`**；若与显式或其他天然 ID 冲突，稳定追加 **`[供应商 ID/模型 ID]`**，旧 ID 仍兼容匹配（`FindEnabledByPublicModelId` 双路径）。
- **下游协议**：`/v1/chat/completions`（完整统计/竞争/测试；GPT OAuth 与 Responses 上游进入 Chat→Responses 适配器）+ `/v1/responses`（0.5.0，按供应商/模型协议直连或 Responses→Chat 适配，跟随网关生命周期）+ **MCP `/mcp`**（0.8.0，Streamable HTTP，`ModelContextProtocol.AspNetCore` 2.2.0；前置鉴权 middleware 复用 `GatewayAuthenticator`；工具类在 `Server/Mcp/`，`GatewayHost` 里 `AddMcpServer().WithHttpTransport().WithTools<T>()` 注册，`WithTools<T>` 要求**实例类**不能是 static）。
- **MCP 识图**：`describe_image(image, prompt?)` → 结构化 JSON；识图模型 = app_settings `Mcp.VisionModel`（UI「模型选择器」页 ComboBox，空 = 自动第一个已启用 Vision 模型）；图片输入 `MediaInput`（data URL/http URL/本地绝对路径，白名单扩展名 + 20 MiB，相对路径拒绝）；内置提示词内嵌自根目录「辅助视觉模型提示词.md」（`{message}` 由 prompt 替换）；记账 RequestId 前缀 `mcp-`。未来 Video/Audio 能力按同模式扩展（`Mcp.VideoModel`/`Mcp.AudioModel` + 工具类 + 能力卡片）。
- **统计**：`SqliteUsageLedger` 写 `logical_requests` / `upstream_attempts`；聚合在 Core `UsageAggregator`。
  `SumOrUnknown` 语义：**跳过 null 只求已知部分**（0.5.0 修复，勿改回"任一 null 整体 null"）。
- **UI 8 页**：`MainPage.xaml` 单文件 8 个 StackPanel 区块 + NavigationView 切换；卡片类在 `MainPage.xaml.cs` 尾部。
  ListView 必须绑 `ItemsSource="{x:Bind ...}"`（历史上 3 次因漏绑导致页面空白）。

## 数据与安全（硬约束）

- SQLite `%LOCALAPPDATA%\LLMGateway\gateway.db`，**只用 EF Migrations**（现有 17 个：最新 `202609230017_Inspirations`），
  禁止回退 `EnsureCreated`；**SQLite 不支持 DROP COLUMN** → 删列必须重建表（migration 4 先例）。
- Provider API Key：DPAPI CurrentUser 加密（`dpapi:v1:` 前缀），**永不落明文**。
- Local API Key：始终保留 SHA-256 哈希用于网关鉴权；为支持已创建 Key 的显示，新增 `ProtectedRawKey`，仅保存当前 Windows 用户 DPAPI 密文，明文只在显示/复制时进入 App 内存。
- 价格/成本：**未知不伪造 0**（null 传播）；测试与统计沿用此原则。
- 明确不做的机制（设计指标 §53）：自动路由/Round Robin/最低延迟路由/普通模型自动 Failover——Direct 永远单映射。v0.38.0允许用户显式池内分阶段保底，不向其他模型隐式扩展。

## 已知陷阱（AI 最容易在这里翻车）

1. **publish 缺 xbf/pri 会双击即崩（0xc000027b）**：csproj `CopyWinUiXamlResourcesToPublish` Target 已固化，勿删。
2. **`PublishTrimmed` 必须 false**：裁剪破坏 WinRT/EF Core 反射，启动即崩。
3. **`FixRuntimeLibrariesAfterPublish` Target 勿删**：self-contained publish 时 NuGet 会用错误版本覆盖运行时库（System.Runtime.InteropServices 40KB 等）。
4. **WinUI 字符串 Icon 只认 Symbol 枚举内值**（`FavoriteStar`/`Star` 不在枚举 → 启动即崩 XamlParseException）；用显式 `<SymbolIcon Symbol="..."/>`。
5. **ContentDialog 必须在 UI 线程创建**：处理器里不要 `ConfigureAwait(false)` 后建对话框（0x8001010E 闪退）。
6. **OnLaunched 与 Page_Loaded 并发起网关**：已用 `SemaphoreSlim _gatewayLock` 防双 host，改动启动流程时保留。
7. **x:Bind 默认 OneTime**：卡片重建（ReloadAsync Clear+Add）才能刷新；需要监听变化用 OneWay 但要确保有通知源（否则 WMC1506 警告）。
8. **沙箱/后台进程会注入代理**：.NET HttpClient 报 `SocketException 11001 (undefined:80)` → handler 设 `UseProxy=false`（`ResponsesProxy` 先例）；出网 HttpClient 建议显式禁用代理。
9. **运行中的进程锁 DLL**：build 前先停占用 8317 / LLMGateway* 进程，否则 MSB3021 复制失败。
10. **.xbf/.pri 时间戳检查**：交付前确认 artifacts 目录有 3 个 xbf + pri（App.xbf/MainPage.xbf 等）。
11. **后台 build 不可靠**：build 必须在**前台**执行（后台任务里 build 失败不会报错到主流程）。
12. **ItemsControl 项的事件处理器内禁止全量重建集合**（v0.7.1 实测闪退）：ToggleSwitch `Toggled` 等项内事件处理期间调 `ReloadAsync()`（Clear+Add）会销毁正在交互的容器 → `Microsoft.UI.Xaml.dll` 原生访问违例 0xc0000005，且打断写库致状态丢失。项级开关只做「单行 upsert + RequestGatewayReload」，失败时先摘 Tag 再回拨开关防重入。
13. **项级开关后必须同步内存快照与卡片视觉**（v0.7.3）：既然不重建集合，`_snapshot` 和卡片数据源要手动同步（`_snapshot with { Providers = ... }` + 卡片 `ApplyEnabled`），否则测试/竞争池/计数读到过期 Enabled。
14. **卡片类若实现 INotifyPropertyChanged，用普通构造函数**（v0.7.3 排障）：WinUI XamlTypeInfo 对「主构造函数 + INPC 接口」组合曾连锁报 WMC9999/全部 Cannot resolve DataType（实为并行编辑丢 x:Name 的连锁，但普通构造函数 + INPC 是 RacePoolCard 验证过的安全模式）。**教训：对同一文件的多个 modify_file 并行调用会互相覆盖丢失，必须顺序执行并在每次后验证。**
15. **ContentDialog 打开期间禁止再弹 ContentDialog**（v0.7.4 实测）：测试中心/批量测试在 ContentDialog 打开期间执行，期间调用会弹窗的逻辑（如能力冲突询问 `AskKeepExistingValueAsync`、`ShowMessageAsync`）会抛 `Only a single ContentDialog can be open at any time.`。弹窗类逻辑要么在对话框关闭后执行，要么用参数关闭（`SaveTestResultsAsync(..., askOnConflict: false)` 先例）。
16. **MCP SDK（ModelContextProtocol.AspNetCore 2.2.0）**（v0.8.0）：`MapMcp("/mcp")` 前必须在 DI 注册 `AddMcpServer().WithHttpTransport()`（漏了运行时报 "You must call WithHttpTransport()"）；`WithTools<T>()` 要求**实例类**（静态类编译报 CS0718）；Streamable HTTP 请求必须带 `Accept: application/json, text/event-stream` 否则 406；`/mcp` 鉴权用自定义 middleware（`McpEndpoint.MapMcpEndpoint` 先例，不依赖 SDK 内置 auth）；MCP 工具抛异常由 SDK 转 JSON-RPC error，业务错误码放 `InvalidOperationException.Message` 供下游读取。
17. **ItemsControl 容器回收/重建时 x:Bind 批量更新 → Toggled 事件错位**（v0.8.1 发现、v0.8.5 彻底修复）：ListView 虚拟化回收/集合重建时，x:Bind 批量更新属性，`IsOn` 变化会**同步触发 `Toggled`**，而此刻 `Tag` 可能仍是旧数据源引用（**更新顺序不保证按声明顺序**，v0.8.1 的「Tag 声明在 IsOn 前」只对首次绑定可靠）→ 处理器用「旧 Tag + 新 IsOn」写库 → 启用中的项被错误停用（"刷新后最后供应商被停用"）。**铁律（v0.8.5 起）**：所有卡片 ToggleSwitch 的 `Toggled` 处理器**必须用 `DispatcherQueue.TryEnqueue` 延迟一帧**处理，并用 `ReferenceEquals(toggle.Tag, 事件触发时的 Tag)` 判断事件源于用户操作还是绑定切换——绑定切换直接跳过写库；再加幂等保护（`Source.Enabled == IsOn` 跳过）。4 个开关（供应商/模型/竞争池/API Key）均按此模式，新开关照抄。**声明顺序（Tag 在 IsOn 前）仍建议保留，但不能作为唯一防线。**
18. **成本/统计聚合禁用一票否决，一律 SumOrUnknown**（v0.8.9 双根因实锤）：`CostCalculator` 曾因「标价字段 token 未上报」（OpenAI usage **恒缺** `cache_write_tokens`）整次返回 null → 已标价模型日志/统计全显"成本未知"；缓存节省 `SummarizeCacheSavings` 曾因单个尝试缺价格快照（标价前的旧请求必然缺）整体未知。**铁律**：任何聚合（成本、节省、token）遇到部分未知时**跳过未知项只加已知项**，全部不可知才返回 null；"部分成本（下界）优于完全未知"。新增聚合逻辑时先写 SumOrUnknown 语义测试。
19. **NavigationViewItem 的 CanDrag 手势不可用，拖拽排序必须编程式启动**（v0.8.9~v0.8.11 三版实测）：给 NavigationViewItem 挂 `CanDrag="True"` + DragStarting，事件永远不触发——NavigationView 内部容器吞掉拖拽手势，非官方 bug 修复不了。**唯一可靠做法**：挂 PointerPressed/PointerMoved，手动检测按下后位移 >8px，调 `item.StartDragAsync(e.GetCurrentPoint(item))` 编程式启动 OLE 拖拽；DragStarting 会正常触发，后续 DragOver/Drop 照常。PointerPressed **不要设 e.Handled**（会打断点击导航）。
20. **modify_file 不指定 operation 默认 write（整体覆盖）**（v0.8.15 栽过、v0.8.16 再栽）：想改 `<Version>` 时漏传 `operation: replace_all`，工具把整个 csproj 写成一行纯文本；覆盖 AGENTS.md 同理。**铁律**：凡对已有文件做局部修改，必须显式传 `operation`（replace/replace_all/replace_lines）；只新建文件或完全重写才用 write；发现误覆盖后立即用最近读过的完整内容重写恢复，并立刻 `dotnet build` 验证项目文件完整（XML 结构 + 引用都在）。21. **insert_after_line / replace_lines 行号会因同文件前一次插入而漂移**（v0.8.17 栽过）：先给导航插了 1 行（行号整体 +1），再用旧行号插「关于」区块 → AboutSection 被嵌进 SettingsSection 内部（父容器 Collapsed 隐藏子项）→ 点击「关于」页面空白；SelectionChanged 里的行替换同理残留旧代码（`else if` 后接重复 `if`）。**铁律**：同一文件多次行号类修改必须**顺序执行，每插入/替换一次后重新 read 确认最新行号**再动下一次；大段插入优先用文本锚点（insert_after_text/replace 按内容定位）；替换后立即 read 验证结构（结束标签闭合、嵌套关系、方法括号配对）。
22. **增量编译会掩盖源码错误（obj 缓存「假绿」）**（v0.9.1 实测）：`MetasoSearchAdapter.cs` 存在 2 处真实 CS1503，但源码未变时 `CoreCompile` 被 up-to-date 检查跳过、复用旧 obj 产物 → `dotnet build` 显示 0 错误「成功」，直到某次触发真实重编译（如测试链路默认输出路径构建）才爆出来。**铁律**：看到与历史基线矛盾的编译结果（0 错误但测试链路报错）时，用 `--no-incremental` 强制全量重编译甄别「真错误 vs 脏缓存」；修完源码错误后也必须全量 Rebuild + 测试确认无其他被掩盖的问题。
23. **WinUI 3 日期/时间格式模板：代码里禁止带 XAML 的 `{}` 转义前缀**（v0.9.12 实锤崩溃）：XAML 属性里 `YearFormat="{}{year.full}"` 合法（`{}` 是 XAML markup 转义），但 C# 代码里 `dateBox.YearFormat = "{}{year.full}"` 会让底层 `DateTimeFormatter` 抛 E_INVALIDARG（WER 特征 combase.dll + 80070057，模块 Microsoft.UI.Xaml.dll 0xc000027b）——发生在事件处理器/async void 中即**直接崩进程**。代码正确写法不带前缀：`"{year.full}"`、`"{month.integer(2)}"`（两位填充合法，输出 `09`）。**验证模板合法性**：验证控制台临时切 `net10.0-windows10.0.26100.0` TFM，直接 `new Windows.Globalization.DateTimeFormatting.DateTimeFormatter(template)` 逐个探测（PowerShell 加载 WinRT 类型不可靠）。
24. **WinUI 3 DatePicker/TimePicker 的事件参数类型在 C# 中不可引用**（v0.9.11 实锤 CS0246）：`DatePickerDateChangedEventArgs`/`TimePickerTimeChangedEventArgs` 在 WinUI 3 投影下不存在，XAML `DateChanged="..."` 属性写法连带处理器签名一起编译失败。**做法**：不在 XAML 挂事件，代码里用 lambda 订阅让编译器推断签名：`picker.DateChanged += (_, _) => ...;`。
25. **UIA `set_value` 不提交 WinUI NumberBox.Value**（v0.9.10 自动化实测）：computer-use 的 set_value 只写入编辑框文本，`NumberBox.Value` 要焦点离开才提交 → 脚本随后 Invoke 按钮会读到旧值/NaN（表现为校验弹窗误弹）。真实用户点别处即正常提交，不是产品缺陷。脚本场景先触发一次焦点切换（开/关任一对话框）再点按钮。
26. **能力门：`Unknown` ≠ `Unsupported`，一律不得直接拒绝**（v0.10.1 实锤成功率事故）：`/v1/chat/completions` 直连路径曾用 `CapabilityMatchResult.Evaluate(caps, reqs)`（默认 `allowUnknown=false`）把「没测过（Vision=Unknown）」与「明确不支持」同等 422。数据库里**绝大多数模型的能力项都是 Unknown**（只有被测试过/配置过的才是 Supported），因此任何带图请求（用户粘贴的截图，或 computer-use / read_image 等工具结果里的截图）都会被网关在**联系上游之前**拒掉；而真实上游（实测 DeepSeek 官方 `deepseek-flash` 直连发 `image_url` 得 HTTP 200 并正确描述图像）其实支持图片。用户侧表现为「通过网关调用的成功率骤降」+ 客户端重试（DSH `mode: always`）把一次失败放大成 5~8 次。**铁律**：新增任何能力门一律传 `allowUnknownCapabilities: true`，只拒绝显式 `Unsupported`；拒绝时的错误信息必须点名具体能力（`... required capabilities: Vision.`）便于自查。同类位置：`ChatCompletionProxy`（直连，已修）、`RaceSelection`（竞投池按池开关 `AllowUnknownCapabilities`，UI 可配，注意默认 0=严格会拒掉以 Unknown 成员组成的池）、`Mcp/ImageRecognitionTools`（识图，已同口径）。取证套路：`select ... from logical_requests where FinalStatusCode=422` 看成簇时间戳（几秒间隔=重试）+ DSH 会话日志里的 `llm/retry`，再用 DPAPI 仅内存解密供应商密钥直连上游复现真值。
27. **本机沙箱里 dotnet 构建/测试的正确姿势**（2026-09-13 实测，省排查时间）：`dotnet build` 在 workspace-write 下可能**无任何输出直接 exit 1**（实为 MSBuild 复用节点/命名管道被沙箱拒），加 `MSBUILDDISABLENODEREUSE=1` + `DOTNET_CLI_USE_MSBUILD_SERVER=0` + `-m:1 -nodeReuse:false` 即可在隔离副本正常 restore/build；`dotnet test` 仍需 `danger-full-access`（testhost 与 vstest.console 建链被拒，报 "vstest.console 进程未能在 90 秒后连接到 testhost"）。**基线注意**：本机全套 212 项中恒有 13 项环境相关失败（CodexResponsesClient / CostCalculator / CompositeModelCost / ProviderQuota / OAuthCredentialRepository 等，与改动无关），判断是否引入回归必须与 `HEAD` 基线**逐条比对失败清单**，不能只看通过数。
28. **端到端验证不必碰运行中的 8317**：`GatewayHost.CreateHost(listenUrl, IDataDirectoryProvider)` 支持注入独立端口 + 独立数据目录；再用 `sqlite3 <live>.db ".backup '<probe>/gateway.db'"` 复制一份含真实供应商配置的库（DPAPI 密钥同用户可解密），即可用新构建在 8399 等端口打真实上游做前后对比。注意：沙箱内该子进程出网 TLS 会被拦（日志 `SSL connection could not be established` → 网关侧 502 `upstream_request_failed`），需要 `danger-full-access`；且 `Start-Process` 起的进程会在该次 pwsh 调用结束时被回收，长驻验证要用受管后台作业（并在结束后 kill + 删除探针数据目录）。另：`src\LLMGateway.App\artifacts\` 是历史隔离发布的残留目录（已 gitignore），publish 会被当成内容带进输出，交付前需删除以免污染发布包。
29. **DeepSeek 思考模式：工具循环必须回传 `reasoning_content`（网关已兜底）**（v0.10.2 实锤）：请求带 `tools` 时，工具循环里的每条 `assistant`（含 `tool_calls`）都必须把上一轮 `reasoning_content` 回传，否则 DeepSeek 直接 `400 The reasoning_content in the thinking mode must be passed back to the API.`；末尾是 `user` 消息时不强制。**分水岭**：DeepSeek 自己签发的 `tool_call id` 缺该字段仍可能 200（服务端有兜底缓存），但**外来 tool_call id（切换模型后残留的其它厂商工具调用）必然 400**，且 `reasoning_content: null` / 空 `reasoning_details: []` / assistant 完全没有 `content` 字段同样 400（空串反而被接受）。**网关侧已修**：`Server/DeepSeekThinkingReplay.cs` 在转发前补齐（缓存命中用真实推理，否则空串），直连与竞投路径都接入，主机判定默认 `api.deepseek.com` 及子域，`app_settings: Upstream.ThinkingReplayHosts` 可追加镜像主机。**排查手法**：先用最小形状在真上游二分（改一个字段重发），不要猜；每轮实验只动一个变量。**注意**：不经网关的直连客户端（DSH 内置 `deepseek-official`）网关管不到，需要客户端自己带该字段——DSH 侧三种改法见 `HANDOFF.md` v0.10.2 段落。
30. **Codex OAuth 浏览器回调必须使用注册 URI**：授权 URL 的 `redirect_uri` 必须是 `http://localhost:1455/auth/callback`，1455 被占用时只允许回退到 `http://localhost:1457/auth/callback`；不得改回随机端口、`127.0.0.1` 主机或 `/oauth/callback/` 路径，否则 OpenAI 授权页会直接返回 `invalid_authorize_request`。token exchange 必须复用同一个 canonical redirect URI；本机监听仍只绑定 localhost/127.0.0.1 回环地址。

30. **不要直接启动 `bin\Release` 下的 WinUI apphost 作为交付程序**（2026-09-21 实测）：普通 `dotnet build` 输出的 `LLMGateway.exe` 默认 `SelfContained=false`，在未安装 .NET Desktop Runtime 的机器上会弹出“you must install .NET Desktop Runtime”。从 v0.13.0 起正式交付通过 `eng\Build-Installer.ps1`（或兼容入口 `eng\Publish-App.ps1`）输出版本绑定的 self-contained setup EXE；脚本在系统临时目录校验 `coreclr.dll`、`hostfxr.dll`、`hostpolicy.dll`、`*.xbf` 和 `*.pri` 后打包。构建脚本绝不运行安装器；需要用户手动安装时才运行 setup。

## 历史版本状态（部署状态需以实际端口版本为准）

- ✅ v0.10.2：**DeepSeek 思考模式 reasoning_content 回传兼容**（详见陷阱 29）——新增 `DeepSeekThinkingReplay` / `DeepSeekReasoningCache`，直连与竞投路径转发前给「带 tool_calls 缺 reasoning_content」的 assistant 消息补齐（缓存命中用真实推理，否则空串）；`tests/LLMGateway.Tests/DeepSeekThinkingReplayTests.cs` 14 项；隔离实例打真实 DeepSeek A/B：旧构建 400 → 新构建 200。同一交付包含 v0.10.1 的能力门修复，**v0.10.1 交付目录已被 v0.10.2 取代**。
- ✅ v0.10.1：**能力未知不再误拒请求**（详见陷阱 26）——`ChatCompletionProxy` 直连路径与 MCP `describe_image` 的能力门改为只拒绝显式 `Unsupported`，`Unknown` 放行交上游裁决；422 错误信息点名具体能力。新增 `tests/LLMGateway.Tests/ChatCompletionCapabilityGateTests.cs`（3 项，含真 Kestrel 端到端）；隔离实例打真实 DeepSeek 上游验证图片请求 422 → 200。交付包 staged 于 `artifacts/LLMGateway-App-0.10.1`（685 文件 / 3 xbf / 5 pri / `FileVersion 0.10.1.0`），同步默认 bin 后即生效（运行中进程锁 bin，需先退出托盘）。
- ✅ v0.9.5~v0.9.19 已全部集成进 `main` 并部署：搜索兼容入口、OAuth/ProviderKind、响应式详情、首页/统计性能优化、限额参考、调用启动、当前用量校准、剩余量圆环、使用统计供应商/模型名称展示均已上线。
- ✅ v0.10.0：使用统计页新增搜索请求独立区块（摘要 + 日期/搜索供应商分组）；`/v1/search`、`/v1/search/messages`、MCP `web_search` 统一写入 `search_requests` 元数据账本，不保存 query 正文。
- 测试基线：本机实测全套 **226 项**（2026-09-14；`HEAD` 基线 208 项）——213 通过 / 13 失败，13 个失败为**环境相关旧失败**且与 HEAD 基线逐条一致（见陷阱 27）；v0.10.1 新增 4 项（能力门 3 + 识图 1）、v0.10.2 新增 14 项（DeepSeek 回传兼容）全部通过。沙箱内 `dotnet test` 仍需 `danger-full-access`（同陷阱 27）。
- 下条 v0.9.5 段落为当时快照，保留作历史；与上方冲突以本段为准。

- ⏳ v0.9.5：**DSH 原生搜索兼容入口开发中**（历史快照，现已集成部署）——在保留 v0.9.4 全部功能的基础上，新增 `POST /v1/search/messages`，将 DSH Anthropic Messages 搜索请求转换为统一 SearchQuery，并将搜索结果转换为 `web_search_tool_result` + citations；兼容 Bearer/x-api-key、query 前缀、max_uses、URL 去重和稳定错误码。当前隔离副本源码/测试项目编译 0 错误；测试宿主连接受本机限制；尚未部署运行网关，也未修改 127.0.0.1:3080。

- ✅ 完成：8 页 UI + **「搜索中转」管理页**、供应商/模型/竞争池管理、模型测试中心（Text~Context Attention 全项）、统计（缓存命中/节省）、
  请求日志、Local API Key（显示/复制/改名）、系统托盘、开机自启、价格预设（30+ 模型）、Responses 协议、热重载、
  **MCP 识图（/mcp + describe_image）**、**搜索工具中转聚合（/v1/search HTTP + /mcp web_search MCP 工具 + 6 大额度调度策略）**。
- ✅ v0.9.3：**修复「关闭窗口后不留托盘」回归**——根因：托盘驻留依赖 TrayIcon 对主窗口 HWND 子类拦截 `WM_CLOSE`，而 WinUI 3 标题栏关闭按钮在部分路径下直接触发 `AppWindow.Closing`→`Window.Closed`，绕过 Win32 拦截 → `OnWindowClosed` 误判为真实退出，托盘被 Dispose、网关随进程退出。修复：`OnLaunched` 中对 `_window.AppWindow.Closing` 挂 `OnAppWindowClosing`——非退出且 `CloseToTrayEnabled` 时 `args.Cancel = true` 并 `HideToTray()`（SW_HIDE）；保留原 `WM_CLOSE` 子类拦截作兜底；`OnWindowClosed` 语义不变（仅显式退出/关闭托盘设置时清理）。设置页「关闭窗口后最小化到系统托盘」开关仍生效（关闭=点 X 真退出）。版本 0.9.3，隔离副本 `--no-incremental` 全量编译 0 错误（3 既有警告），自包含发布 511 文件 + includedFrameworks 验证后镜像部署。
- ✅ v0.9.2：**使用统计/请求日志性能优化**——① 汇总与分组合并为单次数据库读取（`GetUsageSnapshotAsync`），消除同一窗口被 `GetSummaryAsync`+`GetGroupsAsync` 各扫一遍；② 竞争统计改按当前统计窗口 SQL 过滤后取上限（`GetRecentAsync(maximum, from)`），不再每次进页拉全部历史 10_000 条；③ 无竞争池时直接跳过竞争统计读取；④ 页面加载版本号守卫丢弃过期加载（快速切页不再叠加全量读取与 UI 重建）；⑤ `requestIds.Contains` 改 `Chunk(900)` 分批，规避 SQLite 变量数上限；⑥ 新增迁移 `20260831_008_UsageLedgerPerformance`（`logical_requests` 复合索引 `(StartedAtUtc, PublicModelId)`）。聚合语义（SumOrUnknown/CNY 折算/缓存节省）不变。
- ✅ v0.9.1：**防止重复启动（单实例保护）**——① 新增 `App/SingleInstanceGuard.cs`：`OnLaunched` 最先创建 `Local\LLMGateway.SingleInstance.Mutex` 命名互斥体（`WaitOne(0)` 抢占，`AbandonedMutexException` 视为获得所有权自愈上个异常退出实例）；② 第二实例通过 `Local\LLMGateway.SingleInstance.Activate` 命名事件唤醒第一实例 → 复用 `ShowMainWindow()`（SW_RESTORE + SetForegroundWindow + 二次 Activate）把主窗口带到前台，随后 `Exit()` + `Environment.Exit(0)` 立即退出（事件不可用兜底 Win32 MessageBox「已在运行」）；③ 激活请求先于窗口创建的竞态用 `_pendingActivate` 窗口就绪后补弹；④ 退出路径（托盘退出/真实关窗）Dispose 释放句柄，监听线程 IsBackground 不阻塞进程退出；⑤ 顺手修复预置编译错误（用户确认）：`MetasoSearchAdapter.cs` 两处 CS1503（`out DateTimeOffset?` 与 `DateOnly` 两参构造），全量 Rebuild + 108/108 测试绿。版本 0.9.1。
- ✅ v0.9.0：**搜索工具中转与多源聚合调度**——① 上游支持接入 Tavily、阿里云百炼 WebSearch、秘塔 AI、Serper、Brave、SearXNG、自定义 HTTP 与外部 MCP 搜索服务；② 下游统一暴露 `POST /v1/search` HTTP 端点与 `/mcp` 下 `web_search` MCP 工具；③ 提供优先级降级（Priority Failover）、配额轮换（Quota Rollover）、权重随机分配（Weighted Random）、免费/低成本优先（Cost First）、并发竞速加速（Race Speed）等 5 种额度调度策略；④ 完善配额扣减、每日/每月自动重置、连续失败智能熔断冷却机制；⑤ WinUI 3 新增「搜索中转」页面，支持搜索源增删改查、连接测试、MCP 配置一键复制与即时搜索调试面板；⑥ 新增 10 项单元与集成测试（总测试数提升至 108/108 全绿）。
- ✅ v0.8.22：**托盘单击兼容性修复**——`NOTIFYICONDATAW` 使用正确的 `szInfoTitle[64]` 原生布局，注册后设置 `NOTIFYICON_VERSION_4`（失败回退 v3），兼容 `NIN_SELECT`/传统鼠标通知及 v4 的低字通知编码并对重复通知去重；托盘回调经 `DispatcherQueue` 调度，窗口使用 `SW_SHOW` + `SW_RESTORE` + `BringWindowToTop` + `SetForegroundWindow` + 二次 `Activate` 恢复。隔离副本 App 编译通过（0 错误，2 个既有警告）；当前运行进程仍为旧版，待允许短暂停机后发布验收。
- ✅ v0.8.21：**点击托盘图标打开窗口**——托盘消息循环新增响应 `WM_LBUTTONUP`（左键单击），与既有双击保持一致直接恢复并激活主窗口；`ShowMainWindow` 升级为 `SW_RESTORE` + `SetForegroundWindow`，确保从最小化或后台失焦状态点击托盘图标时可靠置顶激活。
- ✅ v0.8.20：**竞争模型重复公开 ID 修复**——已有 `auto-fast-model` 时新增竞争模型自动建议 `auto-fast-model-2`、`-3` 等未占用 ID；保存前进行大小写不敏感的重复校验，避免 EF Core 唯一索引异常。
- ✅ v0.8.19：**分组列表/竞争统计布局修复 + 首页空白修复**——① 分组行与竞争统计行 `ListView`→`ItemsControl`，四列全 `*` 等宽（跨行列边界一致，随窗口缩放），修复列间距不均与半屏时卡片高度异常（ListView 嵌套外层 ScrollViewer 的测量拉伸）；② 首页空白根因 = 导航菜单重排 `items.Clear()` 触发 SelectionChanged(null) 全区折叠——`ApplySectionVisibility` 抽取 + null 兜底首页 + 构造函数/Page_Loaded 双重刷新；③ 删除 `LoadUsageAsync` 遗留的重复嵌套 foreach（分组行重复添加 N 次）；④ 竞争统计成本 1 位小数。
- ✅ v0.8.18：**使用统计分组列表精度 1 位小数**（输入/输出/成本）；分组行列间距 12→8、键列 140→120，星号列按窗口自适应。
- ✅ v0.8.17：**请求日志失败卡片变红**（日志页卡片绑定 `CardBackground`，失败/4xx/5xx 整卡淡红底，与首页一致）；**新增「关于」页面**（导航项 `Icon="Help"`，版本号动态读取 InformationalVersion，本地端点/数据目录/固定汇率信息卡片）。- ✅ v0.8.16：**请求日志卡片布局对齐首页**——调用结果（成本/失败）移到卡片右侧第一排，第二排为从缓存开始的用量明细；删除第二行「供应商/模型」前缀（模型名已在第一排）；删除 `DetailText`/`DetailPrefix` 死代码。
- ✅ v0.8.15：**首页「最近请求」卡片右侧成本/失败文字放大**（Caption 12px → Subtitle 20px，与卡片高度相称）；顺带修正上轮 XAML 模板缩进。
- ✅ v0.8.14：**首页「最近请求」卡片两行布局**（第一排：时间·模型名+✓200·成本；第二排：从缓存开始的用量明细）；「输入」只显示非缓存命中部分（OpenAI prompt_tokens 含 cached_tokens，减去后显示）；失败状态码改 ✗ 前缀。
- ✅ v0.8.13：**首页一键复制 API Base URL + 修改端口**——端口持久化 `app_settings: Gateway.Port`，`StartGatewayAsync` 首次启动前读取（此前 `LoadGatewayPortAsync` 无人调用，端口恒 8317）；修改端口自动安全重启+失败回滚；首页/MCP/API Key 提示/日志空态/设置页地址全部动态刷新。
- ✅ v0.8.12：侧边导航拖动排序改编程式启动（陷阱 19）；失败日志卡片淡红底 +「失败」；用量标签中文（缓存/输入/输出）+ 时间 1 位小数。
- ✅ 测试基线 98/98（本轮测试宿主受沙箱 `OpenProcess` 权限限制，未能复跑）；Core/Server 与独立输出目录的 App Release 编译 0 错误（默认 App 输出被运行中的 LLMGateway 进程锁定，未终止该进程）。
- ✅ 竞争池成员卡片支持拖拽排序，拖拽结束不重建卡片容器以避免重影。
- ✅ v0.7.1 恢复「添加供应商」按钮（v0.6.x 轮误移除导致 UI 无新建供应商入口，处理函数一直保留未删）。
- ✅ v0.7.2 修复停用供应商闪退（项级开关不再全量重建集合）。
- ✅ v0.7.3 恢复停用卡片变红（卡片 INPC + ApplyEnabled）、开关同步内存快照、详情页隐藏添加入口、托盘菜单 3 项 + 深色适配。
- ✅ v0.7.4 修复测试功能：测试期间不再嵌套弹 ContentDialog（能力冲突保留现有值）；Reasoning 测试 429/401/403 不再误报为参数问题。
- ✅ v0.8.0 MCP：`describe_image`（data URL/http/本地路径输入、结构化 JSON 输出、能力校验、usage 记账）、
  UI「模型选择器」页（竞争池卡片 + 识图模型卡片，`Mcp.VisionModel` 热重载）、`Capability.Audio` 枚举预留、
  `GatewayHost.CreateHost` 可选 `dataDirectories` 注入（测试隔离）。
- ✅ v0.8.1：修复详情页返回「添加供应商」消失（Back 未恢复按钮）；修复开关概率性错写状态（Tag 声明顺序 + 幂等保护，陷阱 17）；
  识图卡片新增 MCP Server 开关（`Mcp.Enabled`，关 → /mcp 403）+「查看 MCP 配置」弹窗；价格编辑器删 Cache Write 字段、货币改 RMB/USD 下拉；竞争池卡片删「编辑」、启停改右侧 ToggleSwitch 停用变红。
- ✅ v0.8.2：**ContentDialog 内只读 TextBox 渲染 bug 修复**（TextBlock 替换）；识图卡片**点击卡片本身**查看 MCP 配置；MCP 服务名改 `Image-Recognition`（Dictionary 构造）；Key 生成弹窗加「Key 名称」；Key 卡片停用改右侧 ToggleSwitch。
- ✅ v0.8.4：**模型测试中心记账**（`ModelTestService` 注入 `IUsageLedger`，RequestId `test-` 前缀）；识图卡片开关去 Header 改同行垂直居中、「点击卡片查看 MCP 配置」提示移位、点卡片**先选 Local API Key 再生成配置**；MCP 诊断日志 `%TEMP%\mcp-debug.log`。**实测结论：Tokeny 调 describe_image 卡在火山方舟 Seed-2.1-Turbo >100s（HttpClient 100s 超时实锤），非代码缺陷——建议换更快的 Vision 模型。**
- ✅ v0.8.5：**开关错位彻底修复**（4 个开关改 DispatcherQueue 延迟 + ReferenceEquals 校验）；**测试记账解析真实 usage**；测试运行中禁用「运行测试」；测试结果合并不确定+失败为「未通过」；TTFT 单位 s + 性能测试轮数 3→1；统计/日志页删刷新键进页自动刷新；竞争统计只统计 Race 请求；Key 选择器只显示名称。
- ✅ v0.8.6：**Vision 测试图 BMP → PNG**（手写 PNG 编码器，修复 DeepSeek 等 API 的 HTTP 400）；**思考强度多选下拉**（none~xhigh）；**TokenSpeed 复用 TTFT 测量数据**；识图模型选择可靠性（mcp-debug.log 记录实际模型 + 配置失效自动清除回退自动）。
- ✅ v0.8.7：**多币种成本统一按 CNY 统计**（固定 `1 USD = 6.8 CNY`；USD/CNY 混合成本与缓存节省可聚合；原始价格快照仍保留）；未知货币不擅自换算。
- ✅ v0.8.8：**程序注册名改为 LLMGateway**（exe/进程/任务管理器从 `LLMGateway.App` 改为 `LLMGateway`）；开机自启 Run 键自愈迁移；publish 清理旧入口残留。
- ✅ v0.8.9：**成本「未知」双根因修复**——`CostCalculator` 改 SumOrUnknown 部分累加（OpenAI usage 恒缺 cache_write 不再一票否决）；缓存节省跳过缺价格快照的尝试；总览/统计四卡片 1 位小数；侧边导航支持拖动排序（`Nav.ItemOrder` 持久化）。
- ✅ v0.8.10：统计展示精修——缓存节省 1 位小数；「输入/输出」卡片数值去 `token` 后缀；「平均 TTFT / 耗时」1 位小数；请求日志行未知段整段跳过。
- ✅ v0.8.11：请求日志失败请求（上游 4xx/5xx 无 usage）标注「失败，无用量」，与「成本未知」区分；日志行成本改 2 位小数。
- ✅ v0.8.12：侧边导航拖动排序改编程式启动（陷阱 19）；失败日志卡片淡红底 +「失败」；用量标签中文（缓存/输入/输出）+ 时间 1 位小数。
- ⏳ 已知可推进项：
  - 竞争池在 Responses 协议下 501 → 可支持（透传第一个成员或完整实现）
  - MCP 视频/音频识别（`Mcp.VideoModel`/`Mcp.AudioModel` + 工具类 + 能力卡片，v0.8 已留扩展点）
  - 请求日志正文查看 UI（已有落盘开关，无查看入口）
  - 真实多 Provider 竞争压测、能力"测试结论"来源区分（P2）
  - **改动后版本号必须递增**（App 与 Server 两个 csproj 同步 `<Version>`，`GET /` 读程序集版本）

## 接手第一步（推荐顺序）

1. `dotnet build LLMGateway.slnx -c Release -p:EnableMsixTooling=false` + `dotnet test` 确认基线绿
2. 读 `设计指标.md` §63 完成标准清单，对照 `HANDOFF.md` 最新版本段落确认现状
3. 小步推进：每改一个切片跑相关测试，完成时全量 build + test + 递增版本

## v0.6.4 响应边界、目录冲突与桌面设置修复（2026-08-12）

- 上游非流式、SSE 和 Responses 透传统一限制响应体为 20 MiB；超限返回稳定的 `upstream_response_too_large`，Race 候选超限会作为失败并允许其他候选获胜。
- Race 赢家现在沿用详细请求日志开关记录请求/响应摘要；日志仍默认关闭，并保留 1 MiB 正文截断与现有隐私边界。
- 天然模型 ID 冲突改为稳定后缀，不再静默丢模型；`GetEnabledModels` 与 `FindEnabledByPublicModelId` 共用同一生成顺序。
- App 供应商拉取 HttpClient 显式禁用代理；开机自启注册表失败会反馈 UI，只有注册表成功后才持久化开关。
- 版本已同步提升为 0.6.4；交付目录需重新 publish，并确认 `App.xbf`、`MainPage.xbf`、`MainWindow.xbf`、`LLMGateway.App.pri` 存在且无 `LLMGateway.Server.exe`。

## v0.6.3 测试、竞争池和模型目录补充（2026-08-12）

- 模型测试中心已支持 Video：使用 `Server/Testing/VideoTestAsset.cs` 内置确定性 MP4，不读取本地文件、不调用摄像头、不下载用户素材。
- `ModelTestService` 通过 OpenAI-compatible Chat Completions `video_url` data URL 发送测试；明确返回 `VIDEO_FRAME_READ` 才判定 Passed，拒绝协议、无法读取、超时或语义不明确均为 Inconclusive，异常请求/JSON 才为 Failed。
- `MetricJson` 仅保存 `assetBytes`、HTTP 状态和 judge，不保存视频、prompt 或 response 正文；回归测试包含 MP4 原子结构校验。
- 版本已同步提升为 0.6.3；交付目录需重新 publish，并确认 `App.xbf`、`MainPage.xbf`、`MainWindow.xbf`、`LLMGateway.App.pri` 存在且无 `LLMGateway.Server.exe`。
- 测试入口统一为"基础测试/详细测试"两档；单模型测试结果按项目使用 Expander 展开显示接口返回的 Detail、Source、时间、耗时和 MetricJson。
- 竞争池页按成员模型拆分为独立卡片；编辑/启停/删除仍作用于所属竞争池。
- `ModelCatalogPresets` 提供主流模型架构展示；模型价格和运行时价格均支持 `ModelPricePresets` 回退，因此已有但未保存 PricingJson 的 DeepSeek V4 Flash 也能显示内置价格。

## Git 并行开发协议（2026-09-02 起，硬约束）

- **并行机制（既成事实，勿另起炉灶）**：多会话并行用 DSH 协作任务——`dsh-collab/task-*` 分支 + 兄弟目录 worktree（`E:\07Code\LLM gateway.worktrees\task-*`），任务登记在 `.dsh-collab/tasks.json`（运行时状态，已 ignore）。
- **分支模型**：`main` = 集成/发布线（只进已验证版本）；`dsh-collab/task-*` 与 `feat/<主题>` = 工作流分支。
- **角色分工**：
  - **主开发/集成窗口**（root 目录 checkout）：拥有 `main` 合并权；负责合并所有任务分支、隔离构建+测试、**统一递增/校准版本号**、隔离 publish、部署默认 bin。
  - **并行会话**：只在登记的 task 分支/worktree 内开发；**禁止直接提交 main**；csproj 版本号并行期不各自 bump（必然冲突），集成时由主窗口统一 reconcile。
- **纪律**：
  - 只提交源码/测试/文档/配置；`bin/obj`、`artifacts/`、`.isolated-*/`、`.deploy-*/`、`.bridge/`、`.dsh-collab/`、`.worktrees/`、`tmp/` 均已 ignore。
  - 任务分支开工前与合并前先 merge 最新 main（热点冲突文件：`MainPage.xaml.cs`、两个 csproj、`AGENTS.md`/`HANDOFF.md`）。
  - `AGENTS.md`/`HANDOFF.md` 只**追加**自己的段落/版本记录，禁止重写他人内容（防整体覆盖互删）。
  - 任何分支构建都不得触碰运行中的网关（8317）与默认 bin；部署只走主窗口「隔离 publish → 验证 → 同步 bin」流程。
  - root 目录当前 checkout 以 `git branch --show-current` 为准（主窗口维护；现为 `main`——`feat/search-messages` v0.9.5 工作流与 collab 任务均已集成）。
  - **基线注意（2026-09-03）**：4 个 collab 任务（Main/搜索中转/OAuth 登录/UI）基于 `main@cfbe8ea`，不含 `feat/search-messages` 的 v0.9.5 改动；集成顺序 = 先把 feat/search-messages 验证合并进 main，各任务分支 merge main 后再逐个合并。

## GitHub 同步与本地安装包保留规则

- 敏感本机配置和凭据必须被 `.gitignore` 排除；可提交的模板使用 `.example` 后缀。若某个敏感文件此前已被 Git 跟踪，仅添加忽略规则无效，须用 `git rm --cached` 解除跟踪并保留本地文件。
- 完成新版本后，先把版本源码和交接记录推送到目标 GitHub 分支，并确认 GitHub 分支指向已上传的提交；只有远端校验成功后，才允许清理本地旧安装包。推送失败、网络不可用或远端提交无法核实时，保留全部安装包。
- 安装包保留、归档和清理统一执行下方“双架构安装包交付与保留规则”；不得沿用历史上仅识别 `artifacts/LLMGateway-Setup-X.Y.Z.exe` 的单一产物规则。使用 `eng/Prune-Installers.ps1` 时仍须先预览；只有确认对应版本已上传后，才传入对应分支及精确提交 SHA 并加 `-Apply`。
- 该规则不删除源码工作区、Git 分支、提交或历史记录；`artifacts/` 仍不纳入 Git。源码历史继续由私有 GitHub 仓库保存。

## 双架构安装包交付与保留规则

- 本项目每次产品版本更新或用户可见功能/修复更新，必须同时生成 x64 与 ARM64 两个原生安装包：`artifacts/LLMGateway-Setup-<version>-x64.exe` 和 `artifacts/LLMGateway-Setup-<version>-arm64.exe`。缺少任意一个均视为该产品更新未完成，不得只交付 x64 或 ARM64 其中一个。仅文档、规则、开发脚本的维护提交不构成产品更新，不触发安装包构建。
- ARM64 安装包必须包含原生 ARM64 程序和原生依赖，不能以在 ARM64 Windows 上模拟运行的 x64 程序或 x64 安装包替代“ARM64 原生交付”。
- “只保留最近两个版本安装包”按产品版本族执行：最新两个版本各保留该版本下的全部受支持架构安装包，因此新命名下通常为 4 个 `.exe`；更早版本族的全部安装包均移入回收站。历史未带架构后缀的 `LLMGateway-Setup-X.Y.Z.exe` 归入同版本族，不单独增加保留名额。
- 新版本必须先完成构建、验证、提交、推送，并确认远端分支已指向已上传提交，才允许清理旧版安装包。推送失败、网络不可用或远端提交无法核实时保留全部安装包。
- 更新保留/清理脚本时必须同时识别新命名规则；不得按单一文件名清理，不得误删同版本另一架构包，也不得在没有明确授权时删除非本产品产物。
- 免安装 ZIP、便携包和其他分发文件不自动占用上述“两个版本”安装包名额；除非另行制定了专门保留规则。




## v0.60.0 Codex 连接设置与上下文声明（2026-10-25）

- 新增共享原生 `Controls/CodexConnectionPanel.xaml`，主页面通过 `MainPage.CodexConnectionControls.cs` 接回既有连接、标题、子代理、额度保护处理器；订阅在完整 XAML 初始化后执行。连接状态与操作置顶，配置分区，低频说明折叠；窄窗口的操作和子代理字段自动改为单列。
- “统一上下文长度”默认关闭、默认档位 400k，选项引用 `ModelContextWindowTiers.Options` 的 128k–1024k 子集。`CodexContextWindowSettings` 两键一次读取、事务保存、runtime 锁内替换不可变快照。只在 Codex 目录生成时按 `min(实际长度, 上限)` 统一 context/max/90% compact，直连、OAuth、竞争池一致，原始模型元数据不变。
- `MainPage.CodexContextWindow.cs` 沿用既有热重载与自动目录同步。首读完成前禁止编辑；保存与手动同步/恢复互斥；revision 丢弃晚到的旧读取。写失败恢复原值；写成功后同步失败保留设置并提示重试。关闭开关保留已选档位。
- 回归与交付证据记录在 `CHANGELOG.md` 0.60.0；`eng/Validate-CodexConnectionUi.ps1` 使用共享真实控件及链接的真实保存方法，依赖端口由测试宿主替身提供。它不加载生产 MainPage、不读取实际用户数据库或 Codex 配置，不作为完整安装版/Codex端到端验收证据。
- 开工基线为 `codex/sidebar-files@25cad13`，工作区已有 0.59.2/0.59.3 与子代理等未提交/已暂存改动。本轮保留原索引及既有改动，不把其混入本任务提交。任务自身增量将独立留存为 `artifacts/codex-connection-0.60.0.patch`；提交/推送需先由原任务完成提交或明确授权整合这些重叠改动。未安装或覆盖现场版本，未调用真实上游。
- 最终验证：1854/1854 全量、46/46 定向、60 项 WinUI；全解决方案 Release 0 错误，独立截图复核 ship。
- x64 / ARM64 自包含安装器均仅构建、未安装或运行，通过版本、运行时、XBF/PRI、资源与原生 PE 架构门禁：`artifacts/LLMGateway-Setup-0.60.0-x64.exe`（82572180 字节，SHA-256 `302D99814E2C9D5FA28AD10E0D78E7BEF823AAD5CDA25414694614D902E19614`）；`artifacts/LLMGateway-Setup-0.60.0-arm64.exe`（77724858 字节，SHA-256 `47329BC4CFBB050ED51586A2CD1DB8941E9D163E1F007CBA79B4DC8A2A110327`）；FileVersion 均为 0.60.0.0。


0.67.21 双架构安装器已通过版本、资源、运行时和标题功能门禁，仅构建未安装。x64 SHA256 EBDD461694DFA3E4E64BBDFCDA8690CAD164346C115C167448A8A8EE624BE2A0；ARM64 SHA256 354590F6F598CC8323D4EE5B64D4C5E35567D9CAC28BA1771682050DE84F97F6。源码提交18ef717，产物已复制至主目录artifacts，既有产物未删除。

0.70.8 双架构安装器已生成并通过 FileVersion、自包含运行时、XBF/PRI、资源和 PE 架构门禁；LLMGateway-Setup-0.70.8-arm64.exe：62398033 字节；LLMGateway-Setup-0.70.8-x64.exe：67255361 字节。均 0.70.8.0，仅构建、未安装；已复制至主工作区 artifacts。OpenList 目录查询及 x64、ARM64 两份安装器上传均返回工具错误，远端归档尚未确认。

0.70.9 双架构安装器均通过版本、自包含运行时、XBF/PRI、资源和 PE 架构门禁，FileVersion 0.70.9.0。x64 67,260,697 字节；ARM64 62,403,517 字节，已保存在主工作区 artifacts。两份 OpenList 上传均返回工具错误，远端归档未确认；没有上传校验材料、账号或验收数据。按用户选择仅保留安装包，未安装。

0.70.10 完整 Release 构建 0 错误、版本及双架构发布门禁通过；x64 67,309,332 字节、ARM64 62,415,908 字节。安装器已复制至主 artifacts，仅构建未安装。OpenList 两份上传均失败，远端归档未确认。
