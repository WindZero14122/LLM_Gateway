# ACP API 接入：0.72.0

## 已交付范围

新增独立的 `ProviderKind.AcpAgent`，对下游仍提供 `/v1/chat/completions` 与 `/v1/responses`。网关作为 ACP v1 客户端，使用官方 `agy acp` 子进程，不读取或转用原有 Antigravity OAuth Token。旧供应商保持独立。

支持文字单轮、完整文字历史、流式和非流式输出、模型精确选择、超时、客户端取消、并发限制与上游实际报告的 token。未知用量及未配置价格保持未知；不套用模型 API 的默认价格。

角色通过带标签的 JSON 会话上下文输入 Agent。它不等同于底层模型的 system/developer 消息优先级。当前版本不使用未经验证的私有 systemPrompt 扩展。

## 使用

1. 在供应商页选择“添加 ACP 供应商”。填写已经安装的官方 CLI 的完整路径，参数保持 `["acp"]`。网关不会安装 CLI。
2. “测试握手”只发送 `initialize`，不登录、不创建会话、不调用模型。实际 CLI 返回协议版本 1 才算通过；通过不代表账号、推理或工具隔离验收通过。
3. 保存后，在供应商详情的“ACP 本机配置”读取独立 profile 路径。默认使用 `gemini-api-key`，不会自动尝试个人账号登录。`cached` 会使用官方 CLI 缓存认证，系统密钥环是否按 profile 隔离未完成验证，不能保证与日常 CLI 账号独立；仅在明确确认官方 CLI 所用账号后选择。需要登录时，手动以官方 CLI 的 `--gemini-dir <profile>` 进行。网关不自动打开浏览器或切换账号。
4. API Key 方式选择 `gemini-api-key`，从启动网关进程的 `GEMINI_API_KEY` 环境变量读取；Key 不填入启动参数，不存入网关 JSON。`agent-platform` 使用官方 CLI 支持的应用默认凭据。此功能不保证任何个人订阅转 API 用法获得允许。
5. 手动添加官方会话实际提供的精确模型 ID，并运行“文字”或“流式”模型测试。模型切换必须被 Agent 确认，不存在时返回错误，不悄悄使用默认模型。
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

## 与确认方案的调整

按照方案中的能力门禁，工具桥和有状态工具续答未实现、未开放。原因：本机 1.5.4 initialize 未声明 HTTP MCP 能力，官方权限文档同时说明既有 allow 规则可以跳过审批；仅靠客户端拒绝权限回调不足以证明全部工具由下游执行。后续必须先验证官方版本的工具隔离、MCP 接入、挂起和恢复行为，再增加跨 HTTP 工具续答存储。

本版也不自动读取需认证的模型目录、不保留活跃聊天会话、不替换现有 OAuth 账号。对其他 ACP Agent，需要另行验证启动配置和权限策略，当前管理的 profile/flags 是 Antigravity CLI 配置。

## 验证与限制

- 官方 CLI 1.5.4：使用隔离 `--gemini-dir` 完成真实 `initialize`，返回 protocolVersion=1、Antigravity ACP Server 1.5.4。未发送 authenticate、session/new 或 session/prompt。
- 本地 .NET 模拟 ACP 进程覆盖双 API 四种文字形态、精确正文、用量、思考过滤、权限拒绝、认证失败、非 v1 协议、缺失模型、断流、超时、意外工具、取消、并发释放、持久化、历史隔离与 store=false。模拟程序不联网、不使用账号。
- 最终全量 Release：2640/2640，通过且 0 跳过，其中 ACP 定向 26 项。
- 完整解决方案 Release 构建通过；版本门禁通过 0.72.0 / 0.72.0.0。构建存在既有 WMC1506，测试重新编译存在既有三项 CS8602。vstest 需要在沙箱外运行以使用回环通信；WinUI 资源构建使用工作树内临时目录。
- 新增对话框已按 winui-code-review 审查：复用 ContentDialog/ScrollViewer、默认焦点和异步 deferral，新增交互入口有 AutomationId，没有硬编码颜色；未运行实时 UI 自动化。
- 未进行真实模型推理、真实原生工具隔离、安装后桌面交互和真实下游客户端验收。构建/模拟通过不能代替这些验收。

## 官方参考

- [Antigravity ACP](https://antigravity.google/docs/cli/acp)
- [编辑器集成、权限与认证](https://antigravity.google/docs/ide/extensions/acp)
- [Agent 权限](https://antigravity.google/docs/permissions)
- [ACP v1 初始化与能力协商](https://agentclientprotocol.com/protocol/v1/initialization)
- [ACP v1 取消](https://agentclientprotocol.com/protocol/v1/cancellation)

## 安装器交付

最终安装器已通过自包含运行时、资源、PE 架构与 FileVersion 0.72.0.0 门禁，仅构建、未安装：

| 架构 | 文件 | 字节数 |
| --- | --- | ---: |
| x64 | LLMGateway-Setup-0.72.0-x64.exe | 67,379,846 |
| ARM64 | LLMGateway-Setup-0.72.0-arm64.exe | 62,499,772 |

两份安装器均已上传 OpenList `/天翼家庭盘/WindowsSoftware/LLM Gateway` 并复核名称与大小；没有上传哈希清单或校验数据。x64 最初临时包已被最终修正版替换。修正版使桌面模型测试与 API 请求复用同一个 ACP 适配器和并发限制，桌面 Release 再编译通过。

本机打包需要沙箱外执行现有脚本，沙箱内多节点 MSBuild 会静默退出。x64 第一次发布的构建临时清理报告分析器文件占用，未强删临时文件；安装器生成和验证均成功。未删除任何历史安装器或用户文件。
