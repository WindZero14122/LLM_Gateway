# LLM Gateway

> Windows 原生本地 LLM 供应商聚合与多协议 API 网关（WinUI 3 桌面管理端 + 内嵌 ASP.NET Core / Kestrel 服务）。

![Platform](https://img.shields.io/badge/Platform-Windows%2010%2F11%20(x64%20%7C%20ARM64)-0078D4)
![Stack](https://img.shields.io/badge/.NET-10.0%20%7C%20WinUI%203-512BD4)
![Version](https://img.shields.io/badge/Version-1.2.8-green)
![License](https://img.shields.io/badge/License-Apache--2.0-blue)

**LLM Gateway** 将管理界面与本地 HTTP/MCP 网关打包在同一个 All-in-One 桌面程序中，默认监听 `http://127.0.0.1:8317`。下游应用、CLI 与编程 Agent（如 Codex、Claude Code、OpenCode、Cursor、DSH 等）只需接入一个本地端点与 Local API Key，即可统一调用多家上游供应商、OAuth 账号与本地辅助工具。

### Google Gemini 原生文本

添加「Google Gemini（原生 API）」供应商，填入 Google AI Studio API Key，再导入或添加 Gemini 模型。网关向 Google Developer API 发送原生文本请求，下游继续使用网关接口。首版不支持 Vertex AI、工具调用或非文本内容。

### Basalt 本地推理

添加 [Basalt（网关托管）](docs/basalt-managed-provider.md) 供应商，选择已安装的 Basalt 和本机模型文件，通过现有 Gateway 地址推理。不连接已有 Basalt 实例。

### 界面元素标记

在 LLM Gateway 主窗口、原生侧栏或应用内弹窗按 **Ctrl+Shift+Z** 进入标记模式。鼠标悬停到控件看到高亮框后，左键点击即可立即复制 JSON 并退出标记模式（不会触发底层按钮）：包含控件边界的窗口逻辑坐标、屏幕像素坐标、中心点和 DPI 缩放。按 **Esc** 或切换到其他应用可取消。不会读取控件文字、输入值、凭据、网页 DOM 或其他应用。设置页的「界面元素标记」默认开启，仅保存在此设备；关闭会退出正在使用的标记模式，重新开启无需重启。

### 统计与请求日志

在主窗口左栏打开 **统计**，可在「总览」「竞争池」「搜索」和「请求日志」之间切换。诊断查询和请求明细仍在「请求日志」内，首页的「最近请求」也能直接跳过去。版本、运行状态、数据目录和项目链接集中在 **关于**。

### 供应商多 API Key

供应商详情自动保存：文本和 API Key 输入在离开字段后保存，开关、排序和调度等操作完成后自动生效。单 Key 模式可直接填写或替换 API Key，无需启用多 Key。启用多 Key 后可切回单 Key，切换时保留主 Key 并确认移除其他 Key。启用多 Key 后才显示调度、列表和导入操作；迁移保留原 Key 和凭据身份。已保存的 Key 可以从列表检查能否读取模型列表；结果显示在该行，不代表推理请求已验证。

通用 OpenAI 兼容供应商支持手动添加单把 Key，或粘贴多行并预览去重结果。两处均可设置别名和“添加后启用”；首把默认启用，后续默认停用。有多把 Key 时，拖动行左侧的抓手调整顺序：主备模式下首位为主 Key，轮询模式下排序不改变主 Key。删除 Key、让启用中的供应商失去最后一把可用 Key，或改绑现有 Key 的目标，仍须确认。

主备模式优先使用主 Key，轮询需显式选择。仅上游明确返回 401 时允许换用同供应商的另一把 Key，最多一次；403、429、超时和断连不会换 Key。Responses 原生续聊绑定原 Key；若原 Key 已停用、删除或替换，请恢复原 Key 或开启新会话。API Key 只在本机加密保存，多 Key 不通过 WebDAV 同步。

ACP 纯文本请求使用独立 CLI 配置，旧共享配置需重新保存并认证。普通 Chat Completions / Responses 仍可使用 ACP；Codex 可选模型目录暂不列出 ACP。MCP 管理的四组工具与旧 `/mcp` 配置保持兼容。

[功能特性](#功能特性) · [快速开始](#快速开始) · [API 与 MCP 端点](#api-与-mcp-端点) · [跨 Harness 协同与桌面工作台](#跨-harness-协同与桌面工作台) · [从源码构建](#从源码构建) · [文档导航](#文档导航)

---

阿里云百炼 Token Plan 可通过网关的 [本地转写接口](docs/bailian-token-plan-transcription.md) 接收短 WAV；也可通过 [本地配音接口](docs/bailian-token-plan-speech.md) 将文案合成为 WAV 或 MP3。[本地文生图接口](docs/bailian-token-plan-image.md)可用万相生成封面或镜头首帧。[异步文生视频接口](docs/bailian-token-plan-video.md)可提交、查询并获取万相静音短片。普通百炼配置独立保存，不作自动回退。

[本地剪辑工作区](docs/local-media-workspace.md)可导入已保存的素材、编辑时间线，并用 FFmpeg 预览或导出；不依赖云端调用。[本地剪辑 MCP](docs/local-media-mcp.md)可让 Agent 操作同一工作区，并按需调用网关转写。

## 核心设计原则

- **显式优于自动（Explicit over Automatic）**：Direct 模型固定绑定单一 `ProviderModel`，不做隐式轮询、最低延迟切换或自动故障转移。
- **显式竞争池（Explicit Race Pools）**：仅在用户显式配置的竞争池中执行并发竞速与保底策略；首个有意义输出胜出，已向下游交付的流式内容不会中途切换供应商。
- **协议透明（Transparent First）**：除公开模型 ID 与必要的兼容转换外，尽量保持下游请求 JSON 形状；无法等义转换的能力明确拒绝，不静默丢弃语义。
- **默认隐私（Privacy by Default）**：供应商 API Key 与 OAuth Refresh Token 使用 Windows DPAPI（CurrentUser）加密存储；默认不记录请求/响应正文；搜索统计不保存查询词。

---

## 功能特性

### 多协议网关与上游聚合
- **下游协议兼容**：支持 OpenAI Chat Completions（`/v1/chat/completions`）、OpenAI Responses（`/v1/responses`）、Anthropic Messages（`/v1/messages`）及统一搜索中转（`/v1/search`、`/v1/search/messages`）。
- **广泛的上游适配**：支持标准 OpenAI-compatible 供应商、OpenAI/Codex OAuth（浏览器 PKCE / Device Code）、Antigravity（OAuth 与 ACP）、WorkBuddy、商汤日日新等，支持每供应商独立配置最大并发与请求超时。 添加自定义 Antigravity ACP 供应商时，在「供应商 → 添加供应商」中选择「Antigravity ACP」，点击「继续」进入本机配置。
- **模型目录与测试**：支持从上游同步或手动配置模型，内置基础连接、流式、Reasoning、工具调用及多模态测试。

### 用量账本与统计分析
- **本地日历汇总**：主窗口「使用统计」按系统本地时区汇总请求量、成本与 Token 消耗，支持小时 / 日 / 月自适应趋势图、每页 20 项可排序分组明细、年度 Token 热力图，以及独立的竞争池和搜索统计视图。
- **严谨的缺失语义**：未知的 Token、单价或成本保持未知（`null`），绝不伪造为 `0`；缓存命中率仅在具有配对已知值的样本上计算。

### 多设备加密同步
- 支持通过 WebDAV 进行端到端加密同步（基于不可变对象与三方冲突保留机制），同步配置与灵感等允许范围的数据，不同步本机物理路径、OAuth 账号与设备 DPAPI 密钥。

---

## 快速开始

### 方式一：安装发行版（推荐）

1. 前往仓库的 [GitHub Releases](https://github.com/WindZero14122/LLM_Gateway/releases) 下载对应架构的 Windows 安装包：
   - `LLMGateway-Setup-<version>-x64.exe`（64 位 x86）
   - `LLMGateway-Setup-<version>-arm64.exe`（原生 ARM64）
2. 运行安装程序，选择安装目录并启动 **LLM Gateway**。
3. 在桌面端「供应商」页添加 API Key 供应商（或点击「OpenAI OAuth」完成浏览器登录）并启用所需模型。
4. 在「API Key / 设置」中复制或生成你的 Local API Key（`sk-local-...`）。

### 方式二：客户端接入示例

默认本地地址为 `http://127.0.0.1:8317`，所有受保护接口均需携带 Local API Key：

```http
Authorization: Bearer sk-local-your-key
```

> `/v1/messages` 与搜索兼容入口同样支持 `x-api-key` 请求头；若同时提供两种鉴权头，其值必须一致。

#### OpenAI SDK / 兼容客户端

```bash
export OPENAI_BASE_URL="http://127.0.0.1:8317/v1"
export OPENAI_API_KEY="sk-local-your-key"
```

```bash
curl http://127.0.0.1:8317/v1/chat/completions \
  -H "Content-Type: application/json" \
  -H "Authorization: Bearer sk-local-your-key" \
  -d '{
    "model": "provider/model-name",
    "messages": [{"role": "user", "content": "Hello!"}]
  }'
```

#### Anthropic 兼容客户端（如 Claude Code）

```bash
export ANTHROPIC_BASE_URL="http://127.0.0.1:8317"
export ANTHROPIC_API_KEY="sk-local-your-key"
```

#### MCP 客户端接入（Codex / Claude Code / Cursor / OpenCode）

网关内置 Streamable HTTP MCP 服务端点，已在 [`templates/harness-configs/`](templates/harness-configs/) 提供开箱即用的配置模板。例如 Claude Code 可配置：

```json
{
  "mcpServers": {
    "llm-gateway-project": {
      "type": "http",
      "url": "http://127.0.0.1:8317/mcp",
      "headers": {
        "Authorization": "Bearer ${LLM_GATEWAY_PROJECT_KEY}"
      }
    }
  }
}
```

---

## API 与 MCP 端点

| 端点 | 用途 | 鉴权 |
| --- | --- | --- |
| `GET /` · `GET /healthz` | 网关版本元数据与健康检查 | 无（公开只读） |
| `GET /v1/models` | 当前启用的下游模型目录 | Local API Key |
| `GET /v1/models/codex` | 面向 Codex 的模型目录（含思考档位与上下文窗口） | Local API Key |
| `POST /v1/chat/completions` | OpenAI Chat Completions（支持 Direct 与显式 Race） | Local API Key |
| `POST /v1/responses` | OpenAI Responses（支持 Direct 与 Chat 上游双向转换） | Local API Key |
| `POST /v1/messages` | Anthropic Messages（原生透传或双向转换） | Local API Key |
| `POST /v1/systemone` | System One 判断模型（原生 JSON，Direct，非流式） | Local API Key |
| `POST /v1/search` · `GET /v1/search` | 统一网页搜索中转（支持多搜索源与配额调度） | Local API Key |
| `POST /v1/search/messages` | Anthropic `web_search` 工具兼容搜索入口 | Local API Key |
| `POST /mcp` | 完整 Streamable HTTP MCP 服务 | Local API Key / Project Key |
| `/mcp/vision` | 识图工具组 | Local API Key |
| `/mcp/search` | 网页搜索工具组 | Local API Key |
| `/mcp/inspiration` | 灵感库只增创建工具组 | Local API Key |
| `/mcp/project-memory` | 项目记忆工具组 | Project Key（`sk-project-`） |
| `/admin/*` | 供应商余额、OAuth 管理与本地诊断接口 | 仅限回环地址 + Local API Key |

> 注：`POST /v1/messages/count_tokens` 当前在鉴权后返回 `501 unverified_count_unsupported`，不伪造精确 token 计数；`POST /v1/responses` 下的 Race 池当前返回 `501`。

---

### System One 判断模型

通过「供应商 → 添加供应商」填写名称、完整 System One 地址和 API Key：`https://{WorkspaceId}.cn-beijing.maas.aliyuncs.com/compatible-mode/v1/systemone`。地址匹配后会自动选择 System One 协议。每条供应商记录对应一个工作空间；模型类型选为“判断 / 决策”后可选择 `System One` 或 `OpenAI Decisions`。System One 使用北京工作空间地址，默认上游模型 ID 为 `decision-model`。当前不包含 Token Plan 或其他地域端点。升级前已保存的供应商、Key、模型和公开模型 ID 会保留在供应商列表中。

客户端调用 `POST /v1/systemone`，请求头使用 Gateway 的 Local API Key。`model` 填 `/v1/models` 中显示的公开 ID；上游 API Key 保存在对应供应商：

```json
{
  "model": "供应商名称/decision-model",
  "state": { "event": "The package was delivered." },
  "questions": {
    "status": {
      "type": "choice",
      "instructions": "Classify the delivery status.",
      "criteria": { "delivered": "Delivered", "pending": "Not delivered" }
    }
  }
}
```

System One 原生支持 `choice`、`noul` 和 `score`。决策模型不接受 Chat Completions、Responses 或 Anthropic Messages。灵感设置可选择已配置的 System One 模型执行文字判断；不支持的题型和输入会明确报错。

### 判断 / 决策模型的上游协议

在供应商详情里编辑模型，把模型类型选为“判断 / 决策”后，会出现“决策协议”下拉框。`System One` 使用符合要求的 System One 地址；`OpenAI Decisions` 使用该供应商 Base URL 下的 `/decisions` 端点。两种协议均使用供应商 API Key，客户端统一调用 `POST /v1/systemone`。网关当前仅把 `choice` 问题转换到 OpenAI Decisions；System One 的 `noul` 和 `score` 会返回明确的不支持错误，不会改道聊天端点。

## 跨 Harness 协同与桌面工作台

除了基础 API 转发，LLM Gateway 还围绕个人与多 Agent 协同研发提供了完整的本地工作台：

- **跨 Harness 项目记忆（Project Context）**：在 SQLite 中统一管理工程、工作区、工作流焦点、规范文档索引、不可变检查点与长期向量记忆；支持发放 `sk-project-` 隔离凭据，让 Codex、Claude Code、OpenCode、Cursor 等客户端在切换时通过 `project_context_open` 一键加载开发规范与当前上下文。另提供独立命令行工具 [`tools/LLMGateway.ProjectContext.Cli`](tools/LLMGateway.ProjectContext.Cli/)。详见 [Project Context 规范](docs/project-context-spec.md)。
- **用户级技能管理（Skills）**：默认继续使用 `%USERPROFILE%\.agents\skills`。在技能页路径旁打开「管理技能库」，可改用自定义本机目录，在确认迁移前查看将移动的技能、原有开关和备份位置。自定义库保留一份 `SKILL.md` 及附属文件，可独立添加或移除 Codex、Antigravity 和 DSH 各自的入口。Codex 按单个 `SKILL.md` 路径控制，配置中的名称规则仍可能影响同名技能；Antigravity 使用个人 `skills.json` 按名称排除，Antigravity CLI 的 `~/.gemini/skills` 与 `~/.gemini/antigravity-cli/skills` 专用根不受该规则控制；DSH 使用用户级禁用占位，工作区技能目录中的同名技能仍可能被发现。请查看技能详情和开关提示确认作用范围。迁移中断可以继续或回退，离线磁盘不会触发路径重置或入口清理。
- **外置灵感侧边栏**：从首页右上角的「打开外置侧边栏」按钮启动（位于端口设置和网关启停之间）。独立可置顶/锁定布局的侧边窗口，顶部采用固定宽度的可横向滚动标签索引（灵感、文件、成本、浏览器、终端，支持长按拖动调整顺序并在本地记住排序，项目菜单按钮固定在右侧），集成本地灵感库（支持 P0–P3 优先级、剪贴板图片、Markdown AI 评审与可选 Microsoft To Do 单向导出）、项目虚拟化文件树、PowerShell 终端与懒加载 WebView2 浏览器。浏览器支持主页/项目启动覆盖、快捷收藏、搜索地址栏、多标签、窄屏自动收纳工具栏、页内查找、缩放和移动版网页视图。
- **Codex 与 DSH 集成**：支持 Codex 目录同步、模型顺序拖拽、子代理配置同步、侧边栏 OpenAI OAuth 额度卡片的连接与额度保护快捷开关，以及 DSH `cordis.patch.yml` 思考强度同步。

---

## 项目结构

```text
├── src/
│   ├── LLMGateway.App/             # WinUI 3 桌面端与内嵌网关宿主
│   ├── LLMGateway.Server/          # ASP.NET Core Kestrel API 与 MCP 端点
│   ├── LLMGateway.Core/            # 领域模型、路由、协议转换与用量聚合
│   ├── LLMGateway.Providers/       # 上游供应商、OAuth、ACP 与搜索适配器
│   └── LLMGateway.Infrastructure/  # SQLite EF Migrations、DPAPI、账本与 WebDAV 同步
├── tools/
│   ├── LLMGateway.ProjectContext.Cli/  # 项目记忆与上下文管理 CLI
│   ├── LLMGateway.AcpMcpBridge/        # ACP MCP 测试桥
│   └── LLMGateway.AcpTestAgent/        # ACP 测试 Agent
├── tests/
│   ├── LLMGateway.Tests/           # 单元、集成与协议回归测试
│   └── *Smoke/                     # WinUI 与各模块隔离冒烟宿主
├── templates/                      # 各 Harness MCP 配置、Skill 与 AGENTS 片段模板
├── eng/                            # 构建、发布、安装器与 UI 验证脚本
├── installer/                      # Inno Setup 安装脚本与本地化文件
└── docs/                           # 架构基线、发布手册与专题设计文档
```

---

## 从源码构建

### 环境要求

- **操作系统**：Windows 10 / 11（x64 或 ARM64）
- **.NET SDK**：`10.0.302`（版本由 [`global.json`](global.json) 固定）
- **安装包构建（可选）**：[Inno Setup](https://jrsoftware.org/isinfo.php) `6.5.0+`（确保 `ISCC.exe` 在 `PATH` 或 `D:\Inno Setup\ISCC.exe`）

### 编译与运行测试

建议在 PowerShell 中禁用 MSBuild 节点复用并执行非增量构建：

```powershell
$env:MSBUILDDISABLENODEREUSE = '1'
$env:DOTNET_CLI_USE_MSBUILD_SERVER = '0'

dotnet restore LLMGateway.slnx -p:EnableMsixTooling=false
dotnet build LLMGateway.slnx -c Release -p:EnableMsixTooling=false --no-restore --no-incremental -m:1 -nodeReuse:false
dotnet test tests/LLMGateway.Tests -c Release --no-build --no-restore -m:1
pwsh -File eng/Validate-Project.ps1
```

### 打包 Windows 安装器

```powershell
pwsh -File eng/Build-Installer.ps1 -Architecture x64
pwsh -File eng/Build-Installer.ps1 -Architecture arm64
```

构建产物输出至 `Release\LLMGateway-Setup-<version>-<arch>.exe`。请不要直接运行 `src\LLMGateway.App\bin\Release\...` 下的开发输出（其为 framework-dependent 产物）。完整构建与发布门禁见 [构建、版本与发布手册](docs/build-and-release.md)。

---

## 安全与数据边界

- **本地数据目录**：默认位于安装目录下的 `data\`（若存在旧版 `%LOCALAPPDATA%\LLMGateway` 数据则保留兼容），亦可通过 `LLMGATEWAY_DATA_DIRECTORY` 环境变量隔离指定；详见 [本地存储布局](docs/storage-layout.md)。
- **凭据安全**：所有供应商密钥与 OAuth Refresh Token 均以当前 Windows 用户 DPAPI 加密落库；Local API Key 使用 SHA-256 哈希鉴权。
- **管理接口隔离**：`/admin/*` 等管理接口仅允许回环地址（`127.0.0.1` / `::1`）携带 Local API Key 访问。
- **数据库演进**：SQLite 仅通过 EF Core Migrations 演进，生产环境不回退 `EnsureCreated`。

更多安全约定与漏洞反馈方式请参阅 [SECURITY.md](SECURITY.md)。

---

## 当前非目标（Non-Goals）

- Direct 模型的隐式自动 Failover、Round Robin 或最低成本路由。
- Responses 协议（`/v1/responses`）下的完整 Race 竞争池执行器。
- Anthropic `/v1/messages/count_tokens` 的精确计数与 `/v1/models` 的 Anthropic 分页协商。
- MCP 视频或音频直接识别。

---

## 文档导航

- **[docs/README.md](docs/README.md)**：完整文档索引（架构基线、构建发布、MCP 规范与专题研究）
- **[CHANGELOG.md](CHANGELOG.md)**：各版本变更详情与验证记录
- **[CONTRIBUTING.md](CONTRIBUTING.md)**：参与贡献与本地开发规范
- **[SECURITY.md](SECURITY.md)**：安全架构边界与漏洞报告指引
- **[AGENTS.md](AGENTS.md)**：面向协作开发者与 AI Coding Agent 的工程规范

## 开源协议

本项目采用 [Apache License 2.0](LICENSE) 开源协议。

## 第三方许可声明

- 安装器简体中文语言文件复用仓库内 [`installer/ChineseSimplified.isl`](installer/ChineseSimplified.isl)（MIT），来源与许可详见 [`installer/ChineseSimplified.LICENSE.txt`](installer/ChineseSimplified.LICENSE.txt)。
- 桌面端依赖组件许可详见 [`src/LLMGateway.App/ThirdPartyNotices/`](src/LLMGateway.App/ThirdPartyNotices/)。
