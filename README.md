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

---

## 哪些能做

- **多协议转发**：提供 OpenAI Chat Completions（`/v1/chat/completions`）、OpenAI Responses（`/v1/responses`）和 Anthropic Messages（`/v1/messages`）等接口。协议支持不等于特定客户端已适配。
- **模型路由与竞争池**：支持按规则进行模型路由，以及基于竞争池的多路调度。
- **请求统计**：记录与汇总网关请求数据，便于观察使用情况。
- **搜索中转**：提供搜索请求的中转能力。
- **项目、技能与 MCP 管理**：在应用内集中管理项目、技能（Skills）与 MCP 相关配置。
- **可选桌面侧边栏**：提供可选的桌面侧边栏形态，便于日常快速操作。
- **界面元素标记**：在「设置 → 诊断」启用后，按 `Ctrl+Shift+Z`，点击控件即可复制它的位置和控件路径；按 `Esc` 取消。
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
