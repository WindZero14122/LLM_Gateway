# LLM Gateway

Windows 本地 LLM API Gateway：统一管理上游 Provider，并为 Agent 客户端提供一个 OpenAI Compatible 本地入口。

## 当前原则

- **Explicit over Automatic**：Direct 模型只固定绑定一个 ProviderModel；不做轮询、最低延迟路由或自动故障切换。
- **Transparent First**：OpenAI Compatible 请求除公开模型 ID 与用户显式覆盖字段外，保持原始 JSON 不变。
- **Gateway, not Agent**：负责 Provider、模型、协议、密钥与统计，不管理 Skills、MCP、Memory 或 Agent 工作流。

## 解决方案

- `LLMGateway.App`：WinUI 3 Windows 桌面端。
- `LLMGateway.Core`：无依赖领域模型、路由与能力规则。
- `LLMGateway.Server`：本地 Kestrel OpenAI Compatible API。
- `LLMGateway.Providers`：上游协议与流式传输适配。
- `LLMGateway.Infrastructure`：密钥保护、配置、审计和持久化边界。
- `LLMGateway.Tests`：单元与集成测试。

## 首版 API

- `GET /v1/models`
- `POST /v1/chat/completions`，同时支持普通返回和 SSE stream。

Provider API Key 绝不以明文写入数据库、配置或日志；请求和响应正文默认不保存。
