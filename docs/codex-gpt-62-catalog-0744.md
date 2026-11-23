# GPT-6.2 模型目录版本门槛修复（0.74.4）

## 证据与范围

2026-11-18 核对官方稳定版 [Codex rust-v0.169.1](https://github.com/openai/codex/releases/tag/rust-v0.169.1) 的 [models-manager/models.json](https://github.com/openai/codex/blob/rust-v0.169.1/codex-rs/models-manager/models.json)：`gpt-6.2-sol`、`gpt-6.2-astra` 均为 `visibility=list`，`minimal_client_version=0.166.0`。Gateway 0.74.3 内置兼容版本为 `0.159.3`，低于这两个条目的最低版本。

官方 [models endpoint](https://github.com/openai/codex/blob/rust-v0.169.1/codex-rs/codex-api/src/endpoint/models.rs) 仍将 `client_version` 附加到目录请求。此次同步内置目录和推理版本及 User-Agent 到 `0.169.1`，保持两者一致；不将新模型 ID 硬编码到生产模型列表。

## 调用链与兼容边界

桌面模型导入 → `/admin/oauth/codex/models` → `CodexAccountModelCatalogService`。未完成独立 SIWC 目录授权时，通过同账号 OAuth lease 请求 `/backend-api/codex/models?client_version=0.169.1`。请求 `Version` 与 `User-Agent` 一并更新。推理仍使用原有账号推理凭据和 Responses endpoint。

已单独授权的 SIWC 目录仍走 `https://api.openai.com/v1/models`，不带上述 Codex 版本参数。成功即返回的既有来源策略保持不变；本次没有证据证明该目录是否已返回 GPT-6.2。目录授权错误、账号不匹配与权限错误不增加静默 fallback。高级模式的显式自定义版本与 User-Agent 继续生效。

## 用户操作与验证限制

安装更新后，在 OpenAI 供应商的模型导入页点击“重新获取”，勾选并导入新模型；如供 Codex 使用，再执行原有目录同步并重启客户端。该操作不授予额外账号权限。

回归测试用模拟的最低版本门槛验证目录请求能返回两项 GPT-6.2，并验证 6.1 与 6.2 的推理请求保留准确模型 ID、匹配兼容请求头及推理凭据。完整构建、测试与安装器结果记录于 CHANGELOG。

本次未访问用户运行实例、数据库或系统凭据，也未对真实账号目录和 GPT-6.2 推理进行现场验收。因此，修复已确认的内置客户端版本门槛，不承诺每个账号或 SIWC 目录都会立即返回新模型。

## 验证记录

- Codex 定向回归：56/56。
- 完整 Release 构建：0 错误；既有 WMC1506 与 3 条 CS8602 警告。
- 最终全量：2731/2731。首次 2730/2731，唯一失败为 `Chunked_codex_request_over_64_mib_returns_structured_413`，在写入请求时发生连接重置。该项独立重跑和完整重跑均通过，未改动该测试或相关生产代码。
- 修改前 HEAD `ae9ec123ea729a771ed29d2fef0d3053a9506152`：隔离基线完整测试 2729/2729。失败清单已逐项比对；基线和最终重跑均无失败，首次连接重置未复现。
- 隔离数据目录与端口 18344 冒烟：`GET /` 返回 0.74.4，未授权 `GET /v1/models`、`GET /mcp` 均返回 401。
- 按 winui-code-review 检查本次 diff，未发现新增 UI、绑定或凭据边界问题；此次不涉及 XAML 控件改动，未另行安装 WinUI 分析器或执行桌面交互验收。
