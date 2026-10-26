# Codex 自动标题模型路由修复

日期：2026-10-26。基线：074360f / 0.61.4。

## 证据与边界

- 现场安装 `D:\LLM Gateway\LLMGateway\LLMGateway.exe` 为 0.61.4.0；只读查询设置确认 `Codex.PortableContextEnabled`、`Codex.SessionTitlePrefixEnabled` 均为 `true`。
- 只读查询请求账本，2026-10-26 04:39:16 与 04:40:53 UTC 的 `gpt-5.6-luna` 请求均为 404；不采集用户提示、凭据或响应正文。用户反馈为新会话有自动标题、没有 `G:`。账本能证明存在标题模型路由缺口，不能单独证明每个可见标题的来源。
- [Codex 官方自动标题源码](https://github.com/openai/codex/blob/main/codex-rs/tui/src/app/thread_title.rs) 使用 `gpt-5.6-luna` 和 `ThreadSource::Feature("thread_title")`。上游 main 会变化，本次查阅日期如上。
- 本机桌面版只读 ASAR 检查确认 `thread_title` 通过临时结构化任务生成；携带 sourceThreadId 的路径绕过普通公开模型候选选择。桌面 schema 同时包含 title 与 description，必须保留后者。
- 本机 `codex 0.164.0-alpha.11.1` app-server 在独立 CODEX_HOME、仅连接回环 stub 的探针中，确实发出 `client_metadata.x-codex-turn-metadata.thread_source=thread_title`，请求头也有同一元数据。没有调用真实模型上游。
- 旧 ResponsesEndpoint 仅对 `codex-auto-review` 使用内部路由，其余请求必须具有公开映射。原生标题模型未公开映射时提前 404，尚未进入 G: 响应改写。新增八项开关/流式矩阵用例在旧端点全部重现 `Expected:200 / Actual:404`。

## 实现

- `CodexInternalModels.ThreadTitle` 精确匹配 `gpt-5.6-luna`；不把它加入全局保留模型判定，不改变模型目录或选择器。
- ResponsesEndpoint 只在非压缩、明确 `thread_title`、精确模型且没有显式公开映射时启用隐式路由。显式映射优先；普通请求与其他模型继续使用原有目录路由。
- `ResolveThreadTitleAsync` 与审批路由共用同一账号选择实现：第一方 Codex OAuth、启用的直连模型、认证 workspace/subject 匹配、账号可用、凭据或刷新材料有效，多账号歧义拒绝。不会把标题偷偷交给其他公开模型或竞争池。
- 路由可用性不依赖显示前缀开关；G: 仍要求跨模型上下文兼容与标题标记同时开启，沿用原有 JSON/SSE 改写、Unicode 长度与失败透传。
- 发布门禁要求 Server 同时具有 `ResolveThreadTitleAsync` 与 `IsThreadTitleModel`，防止旧标题逻辑通过存在性门禁。

## 验收限制

本地端点回归使用真实 Host/目录/运行时与假上游，证明路由、鉴权边界和 JSON/SSE 改写；它不能证明真实账号可访问该上游模型，或当前桌面每条自动标题都经过网关。安装与真实新会话标题需部署后验收。
