# LLM Gateway

**LLM Gateway** 是一款面向 Windows 10/11 的本地桌面应用，把本地 API 网关与图形化配置界面整合在一起，方便在同一入口管理多家模型供应商、分发本地网关 Key 并统一调度请求。

- **运行环境**：Windows 10 / 11（提供 x64 与 ARM64 架构 EXE 安装包）
- **获取方式**：前往 [GitHub Releases](https://github.com/WindZero14122/LLM_Gateway/releases) 下载对应架构的安装包
- **应用内更新**：打开「关于 → 检查更新」，下载正式版并通过 SHA-256 校验后，点击「退出并安装」。安装沿用原目录并保留设置和数据，完成后手动打开。可选的启动检查默认关闭，只提示新版本，不会自动下载或安装。

---

## 快速开始

1. **安装并启动**：从 [GitHub Releases](https://github.com/WindZero14122/LLM_Gateway/releases) 下载适用于本机架构（x64 或 ARM64）的 EXE 安装包并完成安装。
2. **添加供应商与模型**：在配置界面中添加上游供应商，并导入或手动填写已可用的模型。
3. **创建网关 Key**：打开「Key → Key 管理」创建一个新的网关 Key，用于本地客户端鉴权。
4. **配置客户端**：从「Key → 接入说明」复制**本地地址**，从「Key 管理」复制**网关 Key**，填入支持对应 API 协议的客户端，并将客户端的模型设置为对应的**网关公开 ID**。

> **说明**：部分适用供应商支持 OAuth 认证。供应商侧的 OAuth 登录与客户端侧的连接配置是两件事——客户端接入网关仍通过本地地址、网关 Key 与网关公开 ID 完成。

普通 API Key 供应商可在模型编辑页显式配置图像、视频、语音合成、语音识别、向量嵌入、重排或 System One 决策协议。供应商必须实际实现所选接口：网关不会把聊天模型转成媒体或决策模型。启用后用模型卡片里的调用 ID 和本地网关 Key 请求；示例见「Key → 接入说明」。原有百炼原生协议仍使用各自的入口。

专用协议不再按厂商域名过滤。在模型编辑页的协议下拉框选「自定义」时，可为该模型单独填写实际协议、目标地址和 API Key。支持 HTTPS 地址、端口和反向代理路径前缀（本机回环也可用 HTTP）；网关在同一地址上派生所选协议的标准路径。OAuth、ACP 和固定 Token Plan 的原凭据不参与自定义派发。切回原生选项后恢复原认证；自定义 Key 只保存在本机，不随 WebDAV 同步。视频需用提交时的同一网关 Key 查询，不支持跨网关重启续查。

直连百炼按量时使用该地域的百炼 Key 和业务空间域名；直连小米用 `https://api.xiaomimimo.com/v1` 和 MiMo Key。也可让支持对应报文的兼容代理提供这些协议；代理地址须绑定自己的 API Key。模型编辑页按模型类型列出专用协议；只看选项无法判断上游是否真正实现它。百炼 Token Plan 的固定模型、专用密钥和旧入口不变。

| 模型协议 | 网关入口（从服务根地址拼接） |
| --- | --- |
| 百炼原生文本向量 | `POST /api/v1/services/embeddings/text-embedding/text-embedding` |
| 百炼原生多模态向量 | `POST /api/v1/services/embeddings/multimodal-embedding/multimodal-embedding` |
| 百炼原生文本重排 | `POST /api/v1/services/rerank/text-rerank/text-rerank` |
| 百炼原生图片 / 千问兼容文生图 | `POST /v1/bailian/images` / `POST /v1/images/generations` |
| 百炼原生视频 | `POST /v1/bailian/videos`，用同一网关 Key `GET /v1/bailian/videos/{id}` 查询 |
| 百炼原生 TTS / ASR（Qwen3 系列） | `POST /v1/bailian/audio/speech` / `POST /v1/bailian/audio/transcriptions` |
| 百炼原生 TTS / ASR（Qwen-Audio-3.0 系列） | `POST /v1/bailian/audio3/speech` / `POST /v1/bailian/audio3/transcriptions` |
| 百炼原生 TTS / ASR（Qwen-Audio-4 系列） | `POST /v1/bailian/audio4/speech` / `POST /v1/bailian/audio4/transcriptions` |
| 小米 MiMo TTS / ASR | `POST /v1/mimo/audio/speech` / `POST /v1/mimo/audio/transcriptions` |
| 百炼 System One | `POST /v1/systemone` |

在有可用 API Key 的供应商模型上选择协议。原生请求使用供应商 JSON，`model` 填网关调用 ID。选择百炼原生或小米 MiMo 语音协议后，可在模型编辑卡片中配置默认上游参数（仅在下游未传入同名参数时补充，不覆盖下游传入值）。原生媒体和多模态向量请求需要 `X-LLMGateway-Allow-Cloud-Processing: true`，百炼视频提交另加 `X-DashScope-Async: enable`。当前支持非流式合成、单段内联 WAV 转写、文本与内联 PNG/JPEG 多模态向量、文生图和文生视频；不支持实时语音、远程输入素材、MiMo 复刻音色或视频回调。视频返回上游结果链接，网关不代下载。

---

## 哪些能做

在「设置 → 外观 → 界面语言」可即时切换简体中文、文言文和「GPT正宗防御性龙语」。防御性龙语模仿 GPT 的范围限定和免责声明，例如「暂无最近请求，不等于没有历史记录」。趣味语言先覆盖主导航、设置分类和首页部分标签，未覆盖的文案仍用简体中文；不会改写发送给模型的内容。

- **多协议转发**：提供 OpenAI Chat Completions（`/v1/chat/completions`）、OpenAI Responses（`/v1/responses`）和 Anthropic Messages（`/v1/messages`）等接口。协议支持不等于特定客户端已适配。
- **模型路由与竞争池**：支持按规则进行模型路由，以及基于竞争池的多路调度。
- **模型名称美化**：供应商模型卡片和自动生成的下游调用 ID 会显示为 `DeepSeek-Flash` 等易读形式。上游模型 ID 和手动配置的公开 ID 保持原样。
- **请求统计**：记录与汇总网关请求数据，便于观察使用情况。
- **搜索中转**：提供搜索请求的中转能力。
- **项目、技能与 MCP 管理**：在应用内集中管理项目、技能（Skills）与 MCP 相关配置。
- **可选桌面侧边栏**：提供可选的桌面侧边栏形态，便于日常快速操作。
- **侧栏项目终端**：在终端页通过菜单切项目，各项目保留自己的 PowerShell 会话和输出，正在执行的命令继续运行。从其他页面切项目时，只有停在初始提示符的终端才跟随。项目卡片的黄点表示运行中，绿点、红点表示成功或失败的结果未读；对应终端在前台可见后即清除未读。会话和输出不跨应用退出保存。安装 Antigravity CLI 后，在侧栏直接输入 `agy` 即可进入交互界面，退出后可切回原 PowerShell。独立的 `agy` 或 `agy.exe` 命令支持简单参数；带管道、变量等 PowerShell 表达式的命令仍由 PowerShell 执行。终端菜单仍可在 Windows 终端打开当前目录。
- **界面字体和字号**：在「设置 → 外观」可选系统默认字体、本机已安装字体或内置的 MiSans，并调整基础字号与字重。设置中可实时预览，重启应用后应用到界面。LLM Gateway 使用小米的 [MiSans 字体](https://hyperos.mi.com/font/zh/faq)，[许可协议](src/LLMGateway.App/ThirdPartyNotices/MiSans-LICENSE.pdf)随应用附带。
- **界面元素标记**：在「设置 → 诊断」启用后，按 `Ctrl+Shift+Z`，点击控件即可复制它的位置和控件路径；按 `Esc` 取消。
- **Gemini 桌面开发工具**：在「连接 → Gemini」单独启用（默认关闭），「在 Gemini 中接入」直接显示授权步骤，并提供目录路径和探针指令的复制按钮。支持通过官方 Gemini Windows App 的 Agent 读取授权项目、查看 Git 差异和对照测试报告；关闭不影响 Gemini 自带能力。[接入说明](docs/ai/gemini-capabilities.md#桌面-app-接入)
- **供应商 OAuth 支持**：为适用的供应商提供 OAuth 认证流程。
- **OpenAI 额度重置提醒**：在「设置 → 窗口与启动」可单独开关，默认开启，保存后立即生效。Windows 桌面网关运行时（包括托盘），根据已有的 Codex OAuth 用量记录，在已知的重置时间到达后发送系统通知。没有用量记录时可先刷新供应商的额度；退出或停止网关后不提醒。此功能不适用于普通 OpenAI API Key，也不额外向 OpenAI 查询；横幅和勿扰行为由 Windows 通知设置控制。
- **外置侧边栏最小宽度**：在「设置 → 窗口与启动 → 外置侧边栏尺寸与位置」输入 352–3840 DIP（逻辑像素）并应用。设置会在重启后保留；实际下限不超过当前屏幕可用宽度，锁定布局时等解锁后生效。填回 352 可恢复默认下限。

---

## 适用范围与隐私说明

### 平台与客户端边界

- **系统支持**：仅面向 Windows 10 / 11（x64、ARM64）。
- **Codex**：应用内置针对 Codex 的连接配置。
- **Claude Code**：没有专用接入配置，也未完成客户端兼容性验证。
- **通用客户端**：选择它实际支持的协议，再按上面的地址、Key 和模型 ID 配置。

### 日志与诊断边界

- **默认策略**：默认不记录请求正文。
- **可选诊断**：需要排查问题时可按需开启诊断能力，详见 [docs/diagnostics.md](docs/diagnostics.md)。

---

## 文档与参考

- **文档总览**：[docs/README.md](docs/README.md)
- **构建与发布**：[docs/build-and-release.md](docs/build-and-release.md)
- **Basalt 托管供应商说明**：[docs/basalt-managed-provider.md](docs/basalt-managed-provider.md)
- **诊断与排查**：[docs/diagnostics.md](docs/diagnostics.md)
- **更新记录**：[CHANGELOG.md](CHANGELOG.md)
- **许可证**：[Apache-2.0](LICENSE)
