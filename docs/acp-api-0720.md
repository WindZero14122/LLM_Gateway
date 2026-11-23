# ACP API 接入：0.73.3

> 自 0.78.1 起，模型目录与推理强制使用网关管理的独立 profile。升级后旧的共享配置必须在“ACP 本机配置”中重新保存；使用缓存登录时，请用该页面显示的 `--gemini-dir` 路径认证，不复制日常 CLI 凭据。ACP Direct 模型仍可用于普通 Chat Completions / Responses，但不再列入 Codex 可选目录。本文下方的历史验收记录保留原状。

## 已交付范围

新增独立的 `ProviderKind.AcpAgent`，供应商列表提供 `Antigravity ACP` 内置入口，也允许手动添加其他 ACP Agent；对下游仍提供 `/v1/chat/completions` 与 `/v1/responses`。网关作为 ACP v1 客户端，使用官方 `agy acp` 子进程，不读取或转用原有 Antigravity OAuth Token。旧供应商保持独立。

支持文字单轮、完整文字历史、流式和非流式输出、模型精确选择、超时、客户端取消、并发限制与上游实际报告的 token。未知用量及未配置价格保持未知；不套用模型 API 的默认价格。

角色通过带标签的 JSON 会话上下文输入 Agent。它不等同于底层模型的 system/developer 消息优先级。当前版本不使用未经验证的私有 systemPrompt 扩展。

## 使用

1. 在供应商页选择内置的 `Antigravity ACP` 卡片，或选择“添加 ACP 供应商”配置其他 ACP Agent。内置入口会自动探测 `agy`。网关不会安装 CLI。
   启动参数、可执行文件、并发、超时和独立配置目录位于“高级设置”。未检测到 CLI 时可在高级设置中浏览选择；自定义 ACP Agent 仍会显示名称与可执行文件选项。内置 `Antigravity ACP` 使用固定供应商 ID 独立去重；已添加其他 ACP Agent 时仍会显示，保存后也不会重复出现占位卡。
2. “测试握手”只发送 `initialize`，不登录、不创建会话、不调用模型。实际 CLI 返回协议版本 1 才算通过；通过不代表账号、推理或工具隔离验收通过。
3. 保存后，在供应商详情的“ACP 本机配置”读取独立 profile 路径。内置 `Antigravity ACP` 默认使用 `cached`。需要登录时，手动以官方 CLI 的 `--gemini-dir <profile>` 进行；网关不自动打开浏览器、复制登录状态或切换账号。仍需确认官方 CLI 实际使用的账号，系统密钥环的账号隔离未验收。自定义 ACP Agent 的 Core 默认仍为 `gemini-api-key`。
4. API Key 方式选择 `gemini-api-key`，从启动网关进程的 `GEMINI_API_KEY` 环境变量读取；Key 不填入启动参数，不存入网关 JSON。`agent-platform` 使用官方 CLI 支持的应用默认凭据。此功能不保证任何个人订阅转 API 用法获得允许。
5. 打开“添加模型/同步模型”，网关会从 ACP `session/new` 自动读取模型目录；勾选后导入。若目录读取因未登录、空目录或协议差异失败，仍可在手动输入中填写精确模型 ID。模型切换必须被 Agent 确认，不存在时返回错误，不悄悄使用默认模型。
6. 在现有下游选择该模型，继续使用网关 Local API Key。示例：

```json
{
  "model": "你的公开模型ID",
  "messages": [{"role":"user","content":"解释二分查找"}],
  "stream": true
}
```

```json
{
  "model": "你的公开模型ID",
  "input": "解释二分查找",
  "stream": true,
  "store": false
}
```

启动路径、参数和 CLI profile 在网关数据目录 `acp/<供应商ID的SHA256>/` 下。只同步便携供应商和模型定义，另一台机器需重新配置并认证。配置并发数变更后重启网关。

## 执行和兼容边界

- 每次请求使用新进程、新 ACP 会话、空的专用工作目录；历史由网关准备，不使用全局“最近一次会话”。
- 网关管理独立 profile 的 permission deny 规则：文件读写、终端、URL 和 MCP 均拒绝；不加载默认 customizations，不向 ACP 声明文件或终端客户端能力。权限请求返回 cancelled；意外工具事件使 API 请求失败。
- 上述规则尚未在真实模型工具尝试中验收。它们是防御措施，不能据此宣称对任意版本 Agent 有 OS 级隔离保证。
- 函数工具、工具历史、图片、音频、视频、结构化输出、reasoning 控制、温度、输出 token 上限、多候选、竞争池暂不支持。显式控制参数无法映射时返回 422，不静默丢弃。
- 当前不适合带完整工具定义的 Codex/OpenCode 编程会话；适用纯文字客户端或关闭工具的请求。模型能力在运行时受文字配置约束，手动标注工具支持也不会越过限制。
- Chat 流在请求 `stream_options.include_usage=true` 时提供已知用量；Responses 在终态携带已知用量。只有已知上游 token 才记账，不估算冒充官方值。
- 没有可信 ACP 终态的 EOF、崩溃和取消不作为成功；已开始的 Responses 流发送 `response.failed`，超时记录为 504，传输失败为 502。
- 取消先通知 ACP，再释放进程树；不在执行中自动重试或切换供应商。
- 请求体仍受既有 20 MiB 限制；转换后 ACP 会话文本另有 8 MiB 上限。stdout 单行 1 MiB，回答文本 4 Mi 字符，诊断流缓存有界；不输出 stderr、凭据或思考内容。
- Responses 的 `previous_response_id` 沿用网关原有调用方隔离和缓存时限。ACP 的 `store=false` 不写网关完成历史；**这不控制官方 CLI 自身的会话和日志留存**，CLI 可能将请求存入独立 profile。


## ACP 工具桥基础设施

- 新增独立 `LLMGateway.AcpMcpBridge` stdio MCP 进程。它只声明提供给当前 ACP 会话的工具，`tools/call` 必须匹配已声明名称，并把调用回调到网关；桥不自行执行文件、终端或网络工具。
- 短期会话回调令牌只通过子进程环境变量 `LLMGATEWAY_ACP_BRIDGE_TOKEN` 传递，不进入命令行。回调端点必须是回环 HTTP URL；工具清单限制为 1 MiB、最多 128 个唯一合法名称，每个工具必须有对象类型 `inputSchema`。
- 协议输入限制单行 2 MiB，输出响应限制 2 MiB；解析错误 `-32700`、无效请求 `-32600`、未知方法 `-32601`、无效参数 `-32602` 均按 JSON-RPC 返回。下游回调非 2xx、返回格式不合法或超限时，以 MCP `isError=true` 返回给 Agent，进程继续服务。
- 上述桥自身测试仅证明本地 stdio MCP 协议、白名单与失败关闭。生产 ACP 适配器仍发送空 `mcpServers`，任何函数工具或工具历史继续返回 `acp_tools_unverified`。开放工具前仍必须在已认证且明确允许的测试账号上证明：官方 Agent 启动外部 MCP、禁用内置工具、在 MCP 调用处挂起、跨 HTTP 请求提交结果并在同一 ACP 会话续答。
- 本机隐藏回调位于 `POST /internal/acp/tool-call`，只允许回环请求和 `X-Acp-Bridge-Token`；公开 Local API Key 不能替代桥令牌。回调 body 使用统一有界读取器限制为 2 MiB，等待超时会取消 invocation，迟到结果不能形成续答。
- 认证分区对 Local API Key 与已验证的 Codex 客户端令牌使用不同来源前缀；同一身份可稳定复现，跨来源与跨账号不可复用。认证失败或重新认证会清理上一身份在 `HttpContext` 的状态。

## 与确认方案的调整

按照方案中的能力门禁，生产 ACP 工具接入和有状态工具续答未实现、未开放；独立 stdio MCP 桥、回环回调与本机 pending 基础设施已交付且保持 fail-closed。原因：本机 1.5.4 initialize 未声明 HTTP MCP 能力，官方权限文档同时说明既有 allow 规则可以跳过审批；仅靠客户端拒绝权限回调不足以证明全部工具由下游执行。后续必须先验证官方版本的工具隔离、MCP 接入、挂起和恢复行为，再增加跨 HTTP 工具续答存储。

模型目录读取只执行 `initialize` 与 `session/new`，不发送 `session/prompt`；目录读取失败不会阻止手动模型 ID。本版不保留活跃聊天会话、不替换现有 OAuth 账号。对其他 ACP Agent，需要另行验证启动配置和权限策略，当前管理的 profile/flags 是 Antigravity CLI 配置。

## 验证与限制

- 官方 CLI 1.5.4：使用隔离 `--gemini-dir` 完成真实 `initialize`，返回 protocolVersion=1、Antigravity ACP Server 1.5.4。未发送 authenticate、session/new 或 session/prompt。
- 本地 .NET 模拟 ACP 进程覆盖双 API 四种文字形态、精确正文、用量、思考过滤、权限拒绝、认证失败、非 v1 协议、缺失模型、断流、超时、意外工具、取消、并发释放、持久化、历史隔离与 store=false。模拟程序不联网、不使用账号。
- 0.73.1 全量 Release：2662/2662，通过且 0 跳过；内置供应商目录定向 3/3，覆盖 Antigravity ACP 存在、已有自定义 ACP 时仍可见、保存内置项后不重复。ACP 工具桥、pending、回调端点与认证分区的定向测试全部通过。
- 0.73.2 简化配置定向：自动发现、未知认证保留、暂存提交、删除回滚、目录所有权与失败补偿等 46/46 通过；隔离 Release 应用的 UIA 截图确认首屏默认显示“使用已登录的 CLI 账号（推荐）”，高级设置展开后自动填入本机 `agy.exe`、参数和请求限制。
- 0.73.3 闪退与模型目录定向：ACP、内置供应商及工具桥相关 68/68 通过，完整 Release 2688/2688；隔离 Release 应用实际打开首次配置与已保存供应商详情页配置，未产生新的 WER 崩溃；`session/new` 返回 23 个模型，`gemini-4-argon-medium` 成功导入且重复导入未增加重复项，手动输入框保持可用。
- stdio 桥通过真实子进程覆盖 initialize、tools/list、tools/call、未声明工具、错误 JSON-RPC、回调非 2xx 后继续服务；回调端点通过实际 HTTP 网关覆盖成功结果、错误令牌、跨分区、过期、chunked 超限、非法 JSON 与短超时取消。
- 构建存在既有 WMC1506，测试重新编译存在既有三项 CS8602。vstest 需要在沙箱外运行以使用回环通信；WinUI 资源构建使用工作树内临时目录。
- Release 版本使用隔离数据目录启动并通过 UIA 验收：供应商页显示 `Antigravity ACP`，滚动后 `isOffscreen=false`；未安装安装器。
- 新增对话框已按 winui-code-review 审查：复用 ContentDialog/ScrollViewer、默认焦点和异步 deferral，新增交互入口有 AutomationId，没有硬编码颜色；未运行实时 UI 自动化。
- 未进行真实模型推理、真实原生工具隔离、安装后桌面交互和真实下游客户端验收。构建/模拟和运行态 UIA 通过不能代替这些验收。

## 官方参考

- [Antigravity ACP](https://antigravity.google/docs/cli/acp)
- [编辑器集成、权限与认证](https://antigravity.google/docs/ide/extensions/acp)
- [Agent 权限](https://antigravity.google/docs/permissions)
- [ACP v1 初始化与能力协商](https://agentclientprotocol.com/protocol/v1/initialization)
- [ACP v1 取消](https://agentclientprotocol.com/protocol/v1/cancellation)

## 安装器交付

最终安装器已通过自包含运行时、资源、PE 架构与 FileVersion 0.73.3.0 门禁，仅构建、未安装：

| 架构 | 文件 | 字节数 |
| --- | --- | ---: |
| x64 | LLMGateway-Setup-0.73.3-x64.exe | 67,410,612 |
| ARM64 | LLMGateway-Setup-0.73.3-arm64.exe | 62,564,625 |

两份安装器的 FileVersion 均为 `0.73.3.0`，SHA-256 分别为 `11BE69A0F195E0555441F98C36F6B5A8EC16D5D2A7BBEF20EA9C6E0E493971B4`（x64）和 `36222BA6F7DA29EC1C4314BF6EA79BEA64957F3F4764CDFD559B7FA30ECB5337`（ARM64），校验清单为 `LLMGateway-Setup-0.73.3-SHA256SUMS.txt`。安装器位于当前工作树的 `artifacts/`，仅构建、未安装；真实模型推理、真实官方工具隔离、安装后桌面交互和真实下游客户端验收仍待执行。

本机打包需要沙箱外执行现有脚本。沙箱内 `dotnet` 和 vstest 在初始化或回环连接阶段受限；正式构建按单 RID 依次还原和打包，避免最后一次还原覆盖另一架构的项目资产。未删除任何历史安装器或用户文件。
