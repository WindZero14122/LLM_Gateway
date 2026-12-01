# LLM Gateway

当前源码版本：`0.88.2`。通用 OpenAI 兼容供应商支持多 API Key 批量粘贴和本机管理，默认为主备，轮询需显式启用；仅明确的 401 最多切换一次，原生 Responses 续聊绑定原 Key，多 Key 不通过 WebDAV 同步。主窗口“项目记忆”页在无记忆时让筛选与空态使用完整内容宽度，有结果时按可用空间切换列表和详情；详情正文在自身区域内滚动。主窗口“使用统计”按系统本地日历汇总请求、成本与 Token，提供按范围适配粒度的小时／日／月趋势、可排序且每页 20 项的分组明细、全年 Token 热力图，以及独立的竞争池和搜索统计视图。主窗口“技能”页支持 Codex、Antigravity 与 DSH 三端 Harness 的用户级技能启用控制，采用自适应窗口高度的两级钻取工作台（技能卡片网格 + 全宽技能详情、文件浏览与 `SKILL.md` 编辑区）；操作结果在右下角以吐司提示并于 3 秒后自动消失，详情诊断仍显示在页面内。Token 用量达到 1 亿后使用“亿”显示单位。新建供应商默认最大并发为 20、请求超时为 30 秒；已有供应商和 ACP 配置中已保存的值保持不变，供应商详情页清空超时仍表示不限时。本版还包括 Codex 网关目录上下文优先级、侧栏项目文件树虚拟化与大文件区间浏览，以及 OAuth 额度显示开关：Codex 连接期间以网关目录声明的上下文容量为准；文件树按展开目录后台读取直属条目，大文本与 Markdown 可滚动浏览全文。

主窗口“设置 → 窗口与启动 → 外置侧边栏额度显示”可分别控制 OpenAI OAuth 与 Google OAuth 额度卡片；更改后立即作用于已打开的侧边栏，并在重启后保留。关闭一类卡片时，侧边栏不再为该类账号刷新额度。

## 供应商多 API Key

在“供应商”中打开通用 OpenAI 兼容供应商，可手动添加单把 Key，或粘贴多行（每行一把 Key）并在同一对话框预览去重结果。两处均可设置别名和“添加后启用”；首把默认启用，后续默认停用。设置别名、启用需要的 Key、调整顺序或主 Key 后，点详情底部“保存”一次提交供应商和全部 Key。

主备模式优先用主 Key，轮询需手动选择。仅上游明确返回 401 时允许换用同供应商的另一把 Key，最多一次；403、429、超时和断连不会换 Key。Responses 原生续聊仍使用原 Key；若原 Key 已停用、删除或替换，请恢复原 Key 或开启新会话。API Key 只在本机加密保存，多 Key 不通过 WebDAV 同步。

ACP 纯文本请求使用独立 CLI 配置，旧共享配置需重新保存并认证。普通 Chat Completions / Responses 仍可使用 ACP；Codex 可选模型目录暂不列出 ACP。MCP 管理的四组工具与旧 `/mcp` 配置保持兼容。

外置侧边栏项目菜单将“主窗口”和“锁定布局”放在同一行，“添加项目”和“未绑定事项”放在下一行；锁定后记住当前窗口位置与尺寸，并阻止拖动、拉伸和最大化，解锁后恢复自由调整。锁定状态与窗口边界一起持久化。

| MCP 分组 | 端点 | 凭据 |
| --- | --- | --- |
| 识图 | `/mcp/vision` | Local API Key |
| 网页搜索 | `/mcp/search` | Local API Key |
| 灵感库 | `/mcp/inspiration` | Local API Key |
| 项目记忆 | `/mcp/project-memory` | 项目凭据（桌面导出时绑定所选工作区） |

## Project Context 0.75.6

New Harness sessions can open a registered workspace by absolute root path and receive the approved core standards, active objective, latest checkpoint summary, and handoff instructions in one MCP call. See the [Project Context specification](docs/project-context-spec.md) for setup and the starter prompt.

在已发布的 0.75.1 供应商并发限制和 0.75.2 Responses 续轮终态修复之上，新增桌面端“项目记忆”管理页和设置页直达入口，可浏览、筛选、搜索、新增及归档项目共享与工作区记忆；空库时会引导创建项目并绑定工作区，项目规范可通过“作为开发规范”标记进入新 Harness 的启动包。0.75.6 进一步把侧边栏项目与项目记忆项目通过稳定映射同步到同一数据库，并在新建项目时以单事务建立两侧记录。版本详情见 [CHANGELOG.md](CHANGELOG.md)。

此前版本（截至 `0.74.5`）：修复 Codex 原生 Responses 续聊中，`web_search_call`、`local_shell_call`、`local_shell_call_output` 和 `item_reference` 携带合法 opaque 字段时被本地校验误判为畸形项的问题；这些不参与语义回放的项会在原生校验前被丢弃，而真正需要原生续跑的 opaque 工具项仍会严格拒绝。OpenAI / Codex 登录账号的内置目录与推理兼容版本同步到官方 Codex `0.169.1`，满足 GPT-6.2 Sol / Astra 的最低客户端版本 `0.166.0`；更新后需在供应商模型导入页重新获取并导入。Codex 连接页的模型选择器顺序采用可拖动卡片，上移/下移保留为键盘回退；调整后保存会同步到 `/v1/models/codex` 与 Codex 的 `models.json`，重启 Codex 后生效。已认证 Codex 的原生 Responses 请求采用 64 MiB 有限传输与解压预算；其他路径仍为 20 MiB。本地请求体超限统一返回 413 `request_too_large`，真实模型上下文超限保留原语义。修复第一方 Responses 工具历史在一条调用带有多条有序结果时被误判为不完整并返回 `409 native_tool_context_unavailable`；所有结果、穿插消息和原生 reasoning 的来源路由边界保持不变。编辑模型页面的模型类型使用单选下拉菜单，图片输入使用开关；思考改为折叠菜单，展开后首行控制思考总开关，关闭时思考强度保持可见但锁定为灰色。文本生成能力由所选模型类型隐式写入，不再单独展示。在 0.72.0 独立 ACP 文字 API 与 0.73.0 MCP 工具桥基础上，将 `Antigravity ACP` 作为可见的内置供应商入口，并简化本机配置：自动发现 CLI、默认复用已登录账号、高级参数折叠、从 ACP 会话自动读取模型目录。保留 0.71.2 的远程 compact 超时保护；ACP 工具仍保持关闭，配置与边界见 [ACP 接入说明](docs/acp-api-0720.md)。

0.70.14 引入：将供应商并发与超时设置移至供应商详情页“请求限制”，随供应商配置保存；“测试所有模型”弹窗仅选择测试范围。修复 Chat Completions 转 Responses 流在供应商超时或传输中断后缺失失败终止事件：发送明确的 `response.failed`，超时记录为 504，保留已完成输出及客户端取消行为。保留 0.70.11 的加密子代理账号来源匹配修复。

Windows 本地 LLM 供应商聚合与 OpenAI 兼容 API 网关。管理 UI 与 Kestrel 网关以内嵌方式运行在同一个 All-in-One 程序中，下游只需使用一个本地端点和 Local API Key。

当前源码包含跨 Harness 项目记忆系统与 Project Context MCP 集中上下文服务，支持多 Agent 工具隔离与上下文漫游交接。


## 跨 Harness 项目记忆系统 (Project Context)

- **中心化项目上下文**：网关在 SQLite 中统一管理项目工程、工作区目录、工作流焦点、规范文档索引、不可变检查点快照与变更提案，彻底解耦 Agent 记忆与单一 Harness 宿主绑定；
- **标准 MCP 协议服务**：在 /mcp 端点开放项目上下文、交接、提案及长期记忆工具；
- **项目专用凭据与隔离**：支持 sk-project- 专用凭据，结合 ProjectContextMcpAccessFilter 拦截工具发现与调用，仅向外部 Agent 暴露项目上下文工具，有效保护宿主私有资源；
- **多 Harness 无缝漫游**：附带通用 Skill 模板、AGENTS.md 规则注入片段及主流工具（Codex、OpenCode、Claude Code、Cursor）接入配置；
- **管理 CLI 工具**：交付 `tools/LLMGateway.ProjectContext.Cli` 命令行工具，支持工程初始化、工作区绑定、文档管理、凭据发放、状态查询以及 `memory list/store/forget`；
- **项目长期记忆**：`project_memory_store` 和 `project_memory_search` 使用已配置的 Embedding 模型自动向量化，`project_memory_forget` 可归档记忆；数据按项目隔离，可选限制到当前工作区，向量不可用时按关键词回退。
- **桌面管理入口**：主窗口“项目记忆”页和设置页“管理记忆”按钮使用同一内嵌管理服务，支持项目共享、指定工作区、全部工作区筛选，以及新增、搜索和归档；GUI 写入与 CLI 均复用现有项目记忆存储和 Embedding 能力。

## 用户级技能管理

- 主窗口“技能”页读取 `%USERPROFILE%\.agents\skills`，采用自适应可视高度的两级钻取结构：目录视图提供实时搜索、Harness 目标筛选（全部 Harness / Codex / Antigravity / DSH）与分段状态筛选（全部 / 已启用 / 已禁用 / 存在问题）、响应式 1–4 列卡片网格、卡片底部三端快捷启停开关与空状态引导；点击卡片钻取进入全宽详情与编辑工作区。技能格式为带 YAML front matter 的 `SKILL.md`，`agents/openai.yaml` 是可选项。
- 详情页支持三端 Harness 独立启用开关与状态说明、按层级浏览技能目录文件（目录分组不可误选，代码与文本只读展示、Markdown 渲染预览并支持安全外部打开）、编辑与修复格式异常的 `SKILL.md`（含实时 front matter 校验、实时效果预览、`Ctrl+S` 保存与未保存更改确认）、复制路径/内容、在资源管理器中打开、新建、本地导入、导出完整目录，以及确认后送入 Windows 回收站。导入不覆盖已有技能；文件预览限制 256 KiB，技能目录总大小限制 256 MiB；链接与重解析点不跟随。
- 三端启用机制均遵循最小修改与安全边界，不改变原技能正文或无关用户设置，且网关不会执行技能内脚本：
  - **Codex**：读写 `%CODEX_HOME%\config.toml`（默认 `%USERPROFILE%\.codex\config.toml`）中的 `[[skills.config]]` 条目，保留其他设置与 UTF-8 BOM/换行格式；重启 Codex 后生效。
  - **Antigravity**：读取 `%USERPROFILE%\.gemini\config\skills.json`。若 `%USERPROFILE%\.gemini\config\skills` 已链接到 `%USERPROFILE%\.agents\skills` 或技能已存在于全局目录中，通过顶层 `exclude` 隐藏/恢复单个技能；未链接环境按技能路径维护 `entries` 并保留 `inherits` 等其他字段，下一轮对话起自动生效（若 `%USERPROFILE%\.gemini\skills` 或 `antigravity-cli\skills` 中存在同名 CLI 覆盖路径，会显示提示）。
  - **DSH（DeepSeek Harness）**：由于 DSH 默认自动扫描 `%DSH_HOME%\skills`（Rank 400）与 `%USERPROFILE%\.agents\skills`（Rank 500）且无内置 per-skill `exclude` 配置，网关在禁用时会在 `%DSH_HOME%\skills\<name>` 写入带托管标记的最小占位 `SKILL.md`（`disable-model-invocation: true` 且 `user-invocable: false`），并在启用时仅清理经校验的网关占位目录；若 `%DSH_HOME%\skills` 已存在同名非托管技能、链接或额外文件，会只读保护为“存在同名覆盖”，绝不覆盖或删除用户文件。

## 项目文件页

- “文件”标签与“灵感”“成本”并列，未绑定项目时提示先选择项目；支持刷新、在资源管理器中打开项目根目录、复制路径。
- 文件树展开时在后台读取并排序直属条目，由虚拟列表按视窗呈现。滚动即可浏览全部条目，收起目录会移除其后代行。
- 文本与代码以只读等宽字体显示，Markdown 复用评审渲染器，图片支持 PNG / JPEG / BMP / GIF（GIF 为静态首帧）；编码或格式不支持时显示文件信息，不猜测 GBK。
- 大文本和大 Markdown 切换到只读纯文本视图：滚轮或方向键可跨区间，位置滑块可跳到文件任意位置，复制只复制当前区间。图片编码上限仍为 20 MiB。
- 外部打开仅覆盖文本、代码、图片、PDF、Office 和压缩文件；可执行文件、脚本、快捷方式与未知类型仅提供复制路径和资源管理器定位。
- 图标按类型区分：目录、Markdown、纯文本、源代码、配置、脚本、图片、PDF、Office 文档、表格、演示文稿、压缩包、字体、可执行/二进制、未知类型分别使用不同字形。
- 文件树右键菜单为只读操作：目录可展开 / 折叠 / 在资源管理器中打开 / 复制路径 / 刷新此目录；文件可打开 / 预览 / 定位 / 复制路径 / 查看文件信息；链接与不可访问条目按规则禁用并说明原因。

0.70.2

## 核心原则

- **Explicit over Automatic**：Direct 模型只固定绑定一个 ProviderModel；不做隐式轮询、最低延迟路由或自动故障切换。
- **Race 必须显式配置**：每池一个下游 ID；竞争组首个有效输出获胜，全组失败后才启动按串行或竞争规则配置的保底组。内部复用由每池独立开关控制，已交付流式不切换供应商。
- **Transparent First**：除公开模型 ID 与必要的兼容修复外，尽量保持下游请求 JSON 形状。
- **Privacy by Default**：Provider API Key 使用 Windows DPAPI 加密；Prompt/Response 正文默认不保存；搜索统计不保存查询词正文。

## 项目结构

- `LLMGateway.App`：WinUI 3 Windows 桌面端和内嵌网关宿主。
- `LLMGateway.Server`：本地 ASP.NET Core/Kestrel API 与 MCP 端点。
- `LLMGateway.Core`：领域模型、路由、搜索协议和能力规则。
- `LLMGateway.Providers`：OpenAI-compatible、OpenCode、商汤日日新、搜索与 OAuth 上游适配器。
- `LLMGateway.Infrastructure`：SQLite EF migrations、DPAPI、账本和配置仓储。
- `LLMGateway.Tests`：单元、Kestrel 集成和协议回归测试。

## API

所有受保护接口使用 Local API Key：

```text
Authorization: Bearer <local-api-key>
```

搜索兼容入口和 `/v1/messages` 也支持 `x-api-key`；同时提供两种 header 时值必须一致。

- `GET /`：版本和网关元数据。
- `GET /healthz`：健康状态。
- `GET /v1/models`：启用的模型目录。
- `POST /v1/chat/completions`：OpenAI Chat Completions，支持非流式、SSE、Direct 与显式 Race；请求 OpenAI OAuth 或配置为 Responses 的供应商模型时，网关会转换为上游 Responses 并把 JSON/SSE 响应转换回来。
- `POST /v1/messages`：Anthropic Messages，支持原生透传、Chat/Responses 上游双向转换、SSE 工具调用和竞争池；原生请求保留 `anthropic-version` 与 `anthropic-beta`，转换请求使用固定默认版本并明确拒绝无法无损表达的结构化输出、thinking 签名等语义。
- `POST /v1/messages/count_tokens`：当前在认证后明确返回 `501 unverified_count_unsupported`，不伪造精确 token 计数；Claude Code 等客户端可使用本地估算回退。
- `POST /v1/responses`：OpenAI Responses；Responses 上游直连，Chat Completions 上游自动双向转换（JSON/SSE），网关进程运行时可用，Race 模型目前固定返回 501。
- `POST /v1/search`、`GET /v1/search`：统一搜索中转入口。
- `POST /v1/search/messages`：DSH Anthropic Messages `web_search` 兼容入口，返回 `web_search_tool_result`、结果摘要和 citations。
- `GET /admin/providers/{providerId}/balance`：本地管理员接口，按供应商官方接口获取账户余额；仅回环地址和 Local API Key 可访问，余额接口目前适配 DeepSeek、Kimi/Moonshot、硅基流动、OpenRouter 与 MiniMax。
- `GET /v1/models/codex`：Gateway 模型目录。模型编辑页的思考挡位、图片模态、上下文窗口与按窗口 90% 计算的自动压缩阈值会同步到 Codex 模型目录；上下文选项只声明给客户端，不限制上游请求本身。编辑窗口后需刷新目录并重启 Codex；全局窗口/压缩配置可能覆盖模型默认值。
- **设置页 → DSH 思考强度同步**：选择 `%USERPROFILE%\.dsh\profiles\<profile>\cordis.patch.yml` 和 `llm-pi-ai` 下的 provider 路由 ID，预览后把网关模型档位写入匹配模型的 `reasoningEfforts`。只更新已存在模型，写入前校验文件哈希，并保留 `cordis.patch.yml.bak-llm-gateway`；不新增或删除模型，不修改 URL、密钥与兼容参数。目录声明只代表网关配置，不证明上游已实测接受每个档位。

Codex 网关合成压缩返回单一续跑检查点，优先保留任务阶段、下一步、用户约束与验证门禁。摘要无效、超预算或上游暂时不可用时，只要已有可读历史，就自动生成更短的检查点，不额外发送摘要请求。回放正文预算与 Codex 压缩后的总输入大小不同。旧网关摘要仍可读；原生 Codex OAuth 压缩与原生加密状态的来源约束保持不变。已经压缩的原始全文不会因切换到更大窗口而恢复。

“跨模型上下文兼容”沿用上述明确失败边界，并把语义历史回放统一应用于所有 Responses 路由。会话快照保存在网关进程内，按认证凭据分区，容量与有效期有界；关闭选项时继续使用原有路由相关上下文策略。此选项不会解密或转发第一方原生摘要，也不会把第一方原生 reasoning 状态泄露给第三方。
- `/mcp`：Streamable HTTP MCP Server，包含 `describe_image`、`web_search` 与只创建不删除的 `create_inspiration` 工具。
- `GET /admin/oauth/codex/configuration`：仅接受 loopback + Local API Key，返回脱敏的 OAuth/Device Code/身份/Responses 配置布尔状态，不返回端点、client_id 或 secret。
- `GET /admin/oauth/codex/models`：仅接受 loopback + Local API Key，使用已登录的 Codex OAuth 账号自动刷新凭据并获取可用模型目录；不返回 access token 或上游原始错误正文。
- `POST /admin/oauth/codex/test`：仅接受 loopback + Local API Key，使用已登录 OAuth 账号通过 Responses 执行模型测试；桌面端只提交供应商/模型/测试项并接收脱敏测试结果。
- `/admin/oauth/codex/browser/start`、`GET/DELETE /admin/oauth/codex/browser/{transactionId}`：仅接受 loopback + Local API Key 的浏览器授权码 + PKCE 登录管理接口。启动后自动打开系统浏览器，OpenAI 回调固定使用 `http://localhost:1455/auth/callback`（1455 被占用时回退 1457），UI 轮询事务状态并保存加密凭据。
- `/admin/oauth/codex/device/start`、`GET/DELETE /admin/oauth/codex/device/{transactionId}`：仅接受 loopback + Local API Key 的 Codex Device Code 备用登录管理接口；设备码端点作为可选高级覆盖，浏览器登录不依赖它。未配置、上游不可达等情况返回稳定 OAuth 错误码，不伪装成未分类 500。

商汤内置供应商的模型目录优先读取配置的 OpenAI-compatible `/v1/models`。如果精确官方兼容主机 `token.sensenova.cn:443` 返回 401/403，网关会使用同一供应商 API Key 请求商汤官方 `api.sensenova.cn/v1/llm/models`；此回退不会用于自定义 Host。

`/v1/search/messages` 的 Anthropic `max_uses` 用作最多尝试搜索源的调度提示，不会错误地限制每个上游返回的结果数量。搜索源支持优先级、配额轮换、权重、成本优先和竞速策略；每个源可配置每日、每月、总量及每分钟请求限制。

搜索源支持腾讯元宝搜索。选择“腾讯元宝搜索”类型后，默认调用 `https://api.wsa.cloud.tencent.com/SearchPro`，并在 API Key / Token 中填写腾讯云控制台创建的元宝搜索服务 API KEY；网关通过 Bearer 鉴权接入 SearchPro。详见[服务 API KEY 接入说明](https://cloud.tencent.com/document/product/1806/130615)与[SearchPro API 文档](https://cloud.tencent.com/document/api/1806/121811)。

### OpenAI OAuth 配置

正常使用不需要填写 OAuth 信息。在 WinUI「供应商」页点击右上角「OpenAI OAuth」，网关会创建或复用一个本机 OpenAI OAuth 账号供应商，使用内置的 OpenAI/Codex 授权地址、公开 client_id、PKCE、官方 scope 和 Codex Responses 参数打开系统浏览器；登录完成后通过本机 loopback 回调自动换取并 DPAPI 加密保存凭据。点击 OAuth 供应商卡片进入详情页后，可在详情页统一管理模型获取、手动添加、启用/停用、编辑和删除；列表卡片只保留账号状态、登录、账号管理和移除入口。OAuth 不要求填写 Base URL 或 API Key。详情页点击“获取模型”时，网关只为模型发现使用已保存的 OAuth access token 调用 OpenAI 官方 `GET https://api.openai.com/v1/models`；仅导入 `visibility == "list"` 的条目，以 `slug` 作为模型 ID、`display_name` 作为显示名称并保留服务端顺序。该目录请求与推理分离，OpenAI OAuth 推理路由未因此改变。账号身份优先从 ID token 解析，不要求额外的 User-info 端点。

OAuth 模型详情页的“测试”和“测试所有模型”现在也可直接使用 Responses 测试链路；基础测试支持文本、流式、reasoning 和工具调用，Responses 没有等价探针的高级项目会明确标记为“未判定”，不会伪装成不支持。账号专属模型目录按 [Sign in with ChatGPT 官方模型目录说明](https://developers.openai.com/siwc/token-sharing-open-source/models-and-inference)调用 `api.openai.com/v1/models`；OpenAI OAuth Responses 推理端点仍是单独的配置项。OAuth/Responses 参数仍可在「高级 OAuth 覆盖（可选）」中调整；高级对话框默认勾选「使用内置 OpenAI/Codex 参数」，因此旧版本遗留的手填值也不会劫持正常登录。只有主动取消该勾选并保存后，才会启用自定义覆盖。配置保存到 SQLite `app_settings`，网关通过现有 `reload.requested` 信号无重启热更新；`client_secret` 只以当前 Windows 用户 DPAPI 密文保存。应用不会读取浏览器 Cookie、Codex `auth.json` 或其他外部凭据文件；真实账号目录与调用仍须由用户安装后验收。

OAuth 供应商详情页的每个模型卡片底部新增“1.5x”开关，按模型单独保存；开启后 OAuth Responses 上游请求使用 `service_tier=priority`（OpenAI 文档中的 Fast tier 兼容值），包括 Chat→Responses 转换、原生 Responses 与模型测试。关闭时保留调用方原有 `service_tier`。该开关仅对 OAuth 模型显示；Fast tier 是否可用、实际速度及额度倍率取决于模型与账号，界面标签不代表所有模型都保证 1.5 倍速度或同一计费倍率。

### 外置灵感侧边栏

评审查看器和需求合并页使用同一套原生可选中文本渲染 Markdown，支持标题、加粗、斜体、行内代码、编号/项目列表、引用及代码块；“【可行性】”“【实施注意】”“【优化提示词】”作为分节标题显示。合并页每条灵感独立解析，空正文显示占位文字；评审原文和合并卡片原始正文均保持不变，右键可复制原文或选中文字。HTML/脚本仅显示文本，远程图片仅显示替代文字，不自动加载。仅明确的 HTTP(S) 链接允许由用户点击打开。超过 64K 字符或深度限制的内容回退完整纯文本；未评审与错误状态仍为纯文本。

主导航和系统托盘均可打开独立侧边栏。「灵感」支持本机 SQLite 保存、编辑、复制、P0–P3、归档/恢复与剪贴板图片附件。窄窗口中页签可横向滚动，项目菜单保持可见。关闭侧栏会隐藏窗口，窗口大小、位置和置顶选项保存在本机设置中。MCP 新建工具与侧栏共用同一灵感库，只创建条目，不提供远程改写或删除。

「浏览器」使用 Microsoft Edge WebView2 Runtime 打开 HTTP(S) 网页，支持后退、前进和刷新；网址未填写协议时默认使用 HTTPS。站点数据使用侧栏专用的本机浏览器配置。「终端」可手动启动 Windows PowerShell，从所选项目的绑定文件夹启动，未绑定时从用户目录启动。提示符、命令输入、命令回显和输出位于同一个滚动区域，按 Enter 执行命令，并在同一会话中保留变量和工作目录，适用于普通命令及非交互式工具。可在页内结束会话，退出 Gateway 时也会结束会话。

AI 评审通过 Local API Key 调用本地网关中选定的模型；手工评审会发送当前条目与最多 40 条摘要。自动评审默认关闭，只有用户明确开启后才会对新建/修改条目自动调用。评审建议单独保存，不覆盖原文或用户优先级；图片不会发送给评审模型。Microsoft To Do 是可选的单向任务导出，需要用户自己的 Microsoft Entra 公共客户端应用 Client ID，并在系统浏览器完成 PKCE 授权；刷新令牌用当前 Windows 用户 DPAPI 加密，没有 Client Secret、双向同步或自动删除远端任务。

## 构建、测试和发布

需要 .NET SDK `10.0.302`（见 `global.json`）。本机或 CI 建议禁用 MSBuild 节点复用并使用非增量构建：

```powershell
$env:MSBUILDDISABLENODEREUSE = '1'
$env:DOTNET_CLI_USE_MSBUILD_SERVER = '0'

dotnet restore LLMGateway.slnx -p:EnableMsixTooling=false
dotnet build LLMGateway.slnx -c Release -p:EnableMsixTooling=false --no-restore --no-incremental -m:1 -nodeReuse:false
dotnet test tests/LLMGateway.Tests -c Release --no-build --no-restore -m:1
```

可复现的 x64 / ARM64 原生安装包构建（需要 Inno Setup 6.5.0+，并确保 `ISCC.exe` 可用；本仓库构建脚本也检查 `D:\Inno Setup\ISCC.exe`）：

```powershell
pwsh -File eng/Build-Installer.ps1 -Architecture x64
pwsh -File eng/Build-Installer.ps1 -Architecture arm64
```

脚本在系统临时目录发布对应 RID 的 self-contained 应用，检查版本、XBF/PRI、.NET Runtime 和入口/原生 DLL 架构，再输出 `Release\LLMGateway-Setup-<version>-x64.exe` 或 `Release\LLMGateway-Setup-<version>-arm64.exe`。安装包默认按当前用户安装到用户选择的目录，并注册 Windows 卸载项；用相同安装器 AppId 构建的后续版本会更新现有安装。安装器只捆绑临时发布产物，不扫描或识别开发目录。构建不会运行安装器，也不会安装/启动程序；用户手动运行 setup 并选择安装位置。安装完成页的“启动 Gateway”默认勾选，用户可取消；静默安装不自动启动。`eng\Publish-App.ps1` 是兼容入口，现同样只生成安装器；`-Output` 只接受仓库 `Release` 下的 `.exe` 文件路径。不要直接运行 `src\LLMGateway.App\bin\Release\...` 下的开发构建 EXE，后者是 framework-dependent 输出，未安装 .NET Desktop Runtime 时会提示缺少运行时。

简体中文安装界面使用仓库内 `installer\ChineseSimplified.isl`（Inno Setup 6.5.0+ 翻译，MIT）；更新该文件时同步保留 `installer\ChineseSimplified.LICENSE.txt` 的来源与许可证说明。

## 数据与安全边界

- Provider API Key 只以 DPAPI CurrentUser 密文落库，永不保存明文。
- Local API Key 以 SHA-256 哈希鉴权；可显示/复制的原始 Key 仅保存为当前用户 DPAPI 密文。
- Codex Token 兼容鉴权默认关闭；开启后仅接受回环请求，Token 必须未过期且与本机 `$CODEX_HOME/auth.json`（默认 `%USERPROFILE%\.codex\auth.json`）的当前账号凭据，或网关中已启用、可用且未过期的 Codex OAuth 凭据精确匹配。JWT 自报账号和签名占位符不能授权。只使用系统凭据库而无本地凭据文件时，需使用已登记 OAuth 凭据或 Local API Key；不自动导出系统凭据库。
- 详细请求正文日志默认关闭；MCP 识图诊断日志只记录输入类型和元数据，不记录图片 data URL、base64、prompt 或完整路径/URL。
- 成本、Token 和价格未知时保持未知，不伪造为 0；聚合遵循部分已知可累加、全部未知才返回未知的规则。
- SQLite 只使用 EF migrations，禁止在生产代码中回退 `EnsureCreated`。

## 当前非目标

- Responses 协议下的 Race 完整执行器。
- Anthropic 精确 token 计数与 `/v1/models` 的 Anthropic 分页格式协商；当前分别返回明确 501，并继续提供 OpenAI 模型目录。
- MCP 视频/音频识别。
- 真实 OpenAI 账号登录、刷新、Responses 上游与额度验收；浏览器 PKCE 管理 API、「OpenAI OAuth」本机账号入口和内置 Codex OAuth 参数已完成，但尚未在本机进行生产账号登录与额度验收。
- Direct 模型的隐式自动 Failover、Round Robin 或最低成本路由。

