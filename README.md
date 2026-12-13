# LLM Gateway

> Windows 原生本地 LLM 供应商聚合与多协议 API 网关（WinUI 3 桌面管理端 + 内嵌 ASP.NET Core / Kestrel 服务）。

![Platform](https://img.shields.io/badge/Platform-Windows%2010%2F11%20(x64%20%7C%20ARM64)-0078D4)
![Stack](https://img.shields.io/badge/.NET-10.0%20%7C%20WinUI%203-512BD4)
![License](https://img.shields.io/badge/License-Apache--2.0-blue)

**LLM Gateway** 在一个 Windows 桌面程序里同时提供管理界面与本地网关。当你在电脑上同时使用多种编程助手、CLI 或兼容客户端（如 Codex、Claude Code、OpenCode、Cursor、DSH 等）时，不必在每个工具里重复填写供应商地址与密钥——统一接入这一个本地地址与密钥，即可集中管理模型路由、本机用量统计、技能与项目上下文，并把凭据留在本机。

[工作原理](#工作原理) · [核心能力](#核心能力) · [快速开始](#快速开始) · [安全与边界](#安全与边界) · [文档导航](#文档导航) · [开源协议与第三方声明](#开源协议与第三方声明)

---

## 工作原理

```text
  本地客户端 / 编程 Agent（Codex · Claude Code · OpenCode · Cursor · SDK）
                 │  http://127.0.0.1:8317（Local API Key / sk-project-）
                 ▼
  ┌─────────────────────────────────────────────────────────────────────┐
  │  LLM Gateway（WinUI 3 桌面端 + Kestrel 网关 + SQLite / Windows DPAPI） │
  └──────────────┬────────────────────────────────────┬─────────────────┘
                 │ 显式 Direct / 显式 Race / 协议转换  │ 仅回环本机工具
                 ▼                                    ▼
     上游供应商、OAuth 与搜索源               本机管理能力（Skills · 项目记忆 ·
     （OpenAI 兼容 · Gemini · OAuth ·         Basalt 托管 · 灵感 / 剪辑工作区）
       Antigravity · WorkBuddy · 等）
```

- **显式路由优于隐式兜底**：Direct 模型固定绑定单一供应商模型，不做隐式轮询或自动故障转移；仅在显式配置的竞争池中执行并发竞速与保底策略，首个有意义输出胜出且流式不中途换路。
- **协议透明与明确拒绝**：优先保留请求语义结构，无法在 OpenAI Chat、Responses、Anthropic Messages 或决策协议间等义转换的能力返回结构化错误，不静默丢弃工具历史、推理签名或缓存控制。
- **默认隐私与凭据分区**：供应商凭据按账号、端点与来源严格隔离并用 Windows DPAPI（CurrentUser）加密保存，默认不记录请求与响应正文。

---

## 核心能力

### 统一供应商、模型与显式路由
- **下游多协议入口**：提供 OpenAI Chat Completions（`/v1/chat/completions`）、OpenAI Responses（`/v1/responses`）、Anthropic Messages（`/v1/messages`）、判断模型入口（`/v1/systemone`）与统一搜索中转（`/v1/search`、`/v1/search/messages`）。
- **广泛的供应商与凭据模式**：支持通用 OpenAI 兼容供应商（单 Key 与主备/轮询多 Key）、OpenAI/Codex OAuth（PKCE / Device Code）、Google Gemini 原生文本 API、Antigravity（OAuth 与 ACP）、WorkBuddy、商汤日日新及 [Basalt 本机托管推理](docs/basalt-managed-provider.md)。
- **模型目录测试与本机用量统计**：内置连接、流式、Reasoning、工具调用与多模态测试；按本地时区汇总请求、Token、缓存命中率与估算成本，缺失数据时保持未知而非伪造为 `0`。

### 编程助手与 CLI 集成
- **即用模型目录与 MCP 端点**：通过 `/v1/models`、`/v1/models/codex` 与 Streamable HTTP `/mcp`（含 `/mcp/vision`、`/mcp/search`、`/mcp/inspiration`、`/mcp/project-memory`）对接各类 CLI 与 IDE；开箱模板位于 [`templates/harness-configs/`](templates/harness-configs/)。
- **配置与技能统一管理**：支持 Codex 目录同步、模型顺序调整、子代理配置与 OAuth 额度保护开关，支持 DSH `cordis.patch.yml` 思考强度同步，以及跨 Codex、Antigravity 与 DSH 的用户级 Skills 集中开关与本机库迁移。

### 桌面项目工作台与跨工具记忆
- **项目与多目录记忆**：在主窗口「项目」页统一创建、编辑与归档项目并绑定多个本机目录；通过 SQLite 持久化工作流、文档索引、检查点与向量/关键词记忆，可签发隔离的 `sk-project-` 凭据并配合 [`tools/LLMGateway.ProjectContext.Cli/`](tools/LLMGateway.ProjectContext.Cli/) 使用（详见 [Project Context 规范](docs/project-context-spec.md)）。
- **外置灵感侧边栏与可选加密同步**：提供独立可置顶侧边窗口，集成灵感卡片（优先级、剪贴板图片、AI 评审）、项目文件树、PowerShell 终端与 WebView2 浏览器；支持基于不可变对象与三方冲突保留的端到端加密 WebDAV 同步（不同步本机物理路径、OAuth 账号与设备 DPAPI 密钥）。

- **界面元素标记**：在设置中启用后，按 `Ctrl+Shift+Z` 进入标记模式，悬停查看控件名称，向上滚动选择父级，向下滚动返回原路径中的子级。单击复制控件路径、外观和坐标并退出，按 `Esc` 取消。标记信息不采集输入内容、网页正文或终端输出。
- **窗口外观**：主窗口与侧边栏共享背景和材质设置。液态彩虹随时间流动，液态玻璃在悬浮操作栏和菜单边缘显示随指针变化的高光。开启系统高对比度后恢复系统配色。

### 可选媒体与辅助工具
- **阿里云百炼 Token Plan 媒体接口**：按需配置后提供 [本地转写](docs/bailian-token-plan-transcription.md)、[配音合成](docs/bailian-token-plan-speech.md)、[文生图](docs/bailian-token-plan-image.md) 与 [异步文生视频](docs/bailian-token-plan-video.md) 端点（与普通百炼配置隔离保存）。
- **离线本地剪辑工作区**：基于本机 FFmpeg 提供素材管理、时间线编辑、导出与 MCP 操作（见 [本地剪辑工作区](docs/local-media-workspace.md) 与 [本地剪辑 MCP](docs/local-media-mcp.md)）。

---

## 快速开始

### 1. 下载与安装（Windows 10 / 11）
1. 前往 [GitHub Releases](https://github.com/WindZero14122/LLM_Gateway/releases) 下载对应架构的独立安装器：`LLMGateway-Setup-<version>-x64.exe` 或 `LLMGateway-Setup-<version>-arm64.exe`。
2. 运行安装程序并启动 **LLM Gateway**。
3. 在「供应商」页添加上游 API Key 或完成 OAuth 登录，启用需要暴露的模型。
4. 在左侧「Key」页创建或复制 Local API Key（`sk-local-...`）。

### 2. 接入客户端
本地网关默认监听 `http://127.0.0.1:8317`：
- **OpenAI 兼容接口**：Base URL 为 `http://127.0.0.1:8317/v1`，请求头携带 `Authorization: Bearer sk-local-your-key`。
- **Anthropic 兼容接口**：Base URL 为 `http://127.0.0.1:8317`，支持 `Authorization: Bearer` 或 `x-api-key` 请求头。
- **MCP 与客户端模板**：参考 [`templates/harness-configs/`](templates/harness-configs/) 配置 `http://127.0.0.1:8317/mcp`（项目上下文可使用受限的 `sk-project-...` 凭据）。

```powershell
Invoke-RestMethod -Method Post -Uri "http://127.0.0.1:8317/v1/chat/completions" `
  -Headers @{ Authorization = "Bearer sk-local-your-key" } `
  -ContentType "application/json" `
  -Body '{"model":"<从 /v1/models 获取的模型 ID>","messages":[{"role":"user","content":"Hello!"}]}'
```

### 3. 从源码构建
需要 Windows 10 / 11（x64 或 ARM64）与 [`global.json`](global.json) 固定的 .NET SDK 版本；完整的编译、测试、版本门禁与双架构安装器打包命令请查阅 [构建、版本与发布手册](docs/build-and-release.md)。

---

## 安全与边界

- **本地数据与访问控制**：默认数据目录位于安装路径下的 `data\`（兼容既有 `%LOCALAPPDATA%\LLMGateway`，可用 `LLMGATEWAY_DATA_DIRECTORY` 隔离覆盖）；`/admin/*` 管理接口仅接受回环地址与 Local API Key，SQLite 仅通过 EF Core Migrations 演进。详情见 [本地存储布局](docs/storage-layout.md)、[诊断系统说明](docs/diagnostics.md) 与 [SECURITY.md](SECURITY.md)。
- **已知能力与上游边界**：Direct 模型不做隐式自动故障转移；具体的协议转换边界、竞争池适用范围与 MCP 工具能力限制请参阅 [架构基线](docs/project-architecture.md) 与 [文档索引](docs/README.md)；网关不保证上游供应商的额度、速率、可用性或实际账单计费。

---

## 文档导航

| 文档 | 用途 |
| --- | --- |
| [docs/README.md](docs/README.md) | 完整文档索引（架构、模型、MCP、上游机制与研究归档） |
| [docs/project-architecture.md](docs/project-architecture.md) | 项目定位、宿主构建、协议转换、回放与安全分区基线 |
| [docs/build-and-release.md](docs/build-and-release.md) | 工具链、测试命令、版本门禁与双架构安装器构建流程 |
| [docs/project-context-spec.md](docs/project-context-spec.md) | 跨 Harness 项目记忆（Project Context）与 MCP/CLI 规范 |
| [CHANGELOG.md](CHANGELOG.md) | 按版本记录的功能变更、已知限制与验证层级 |
| [CONTRIBUTING.md](CONTRIBUTING.md) · [SECURITY.md](SECURITY.md) · [AGENTS.md](AGENTS.md) | 贡献流程、安全边界与协作研发规范 |

## 开源协议与第三方声明

- 本项目基于 [Apache License 2.0](LICENSE) 开源。
- 安装器简体中文语言文件复用仓库内 [`installer/ChineseSimplified.isl`](installer/ChineseSimplified.isl)（MIT），许可与来源见 [`installer/ChineseSimplified.LICENSE.txt`](installer/ChineseSimplified.LICENSE.txt)。
- 桌面端依赖组件第三方声明见 [`src/LLMGateway.App/ThirdPartyNotices/`](src/LLMGateway.App/ThirdPartyNotices/)。
