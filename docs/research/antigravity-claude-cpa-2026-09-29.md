# Antigravity 非 Gemini 模型失败：CPA 对照记录

日期：2026-09-29。问题：Gateway 0.32.0 中 Claude 模型批量测试均返回 HTTP 400；本机数据库只保存了状态码和“未完成”，未保存上游具体错误。Gemini 也为 HTTP 400，但用户已指出其账号地区限制，不能把 Gemini 的失败归为同一协议问题。

## 搜索日志

- 网页检索查询：`site:github.com/router-for-me/CLIProxyAPI antigravity claude requestType generateContent userAgent thinking` 等三组；网页工具返回 404，未取得结果。
- GitHub 仓库代码检索：`claude generateContent antigravity`、`model claude requestType userAgent antigravity`、`antigravity executor request claude thinking`，定位到下列三个 CPA 原始文件；随后读取具体实现。

## 关键发现

- CPA 的 `resolveAntigravityRequestBaseURL` 对普通账号推理默认使用 `https://daily-cloudcode-pa.googleapis.com`；`cloudcode-pa.googleapis.com` 用于 `loadCodeAssist` 等控制面。网关 0.32.0 把推理发往后者。[请求构造实现](https://github.com/router-for-me/CLIProxyAPI/blob/a270e7b9e57aaecd8f82555f44c2108518ad2330/internal/runtime/executor/antigravity_executor_request.go)
- CPA 的 OpenAI Chat→Antigravity 转换器构造请求 envelope 时不添加顶层 `stream` 字段；流式选择由 URL 决定。网关 0.32.0 在顶层添加该字段，可能触发协议校验失败。[请求转换实现](https://github.com/router-for-me/CLIProxyAPI/blob/a270e7b9e57aaecd8f82555f44c2108518ad2330/internal/translator/antigravity/openai/chat-completions/antigravity_openai_request.go)
- CPA 对 Claude 模型即使在客户端请求非流式结果，也使用 `streamGenerateContent?alt=sse`，收集 SSE 事件后合成为非流式结果；请求构造时将 Claude 工具调用模式设为 `VALIDATED`。网关 0.32.0 原来使用 `generateContent` 和通用工具模式。[Claude 执行实现](https://github.com/router-for-me/CLIProxyAPI/blob/a270e7b9e57aaecd8f82555f44c2108518ad2330/internal/runtime/executor/antigravity_executor_execute.go)、[请求构造实现](https://github.com/router-for-me/CLIProxyAPI/blob/a270e7b9e57aaecd8f82555f44c2108518ad2330/internal/runtime/executor/antigravity_executor_request.go)

## 数据缺口与验证边界

- 本机保存的测试结果只有 HTTP 400，没有 Google 上游错误体；因此无法从现有记录断言每个请求分别因哪个差异失败。上述差异均由 CPA 源码直接确认，修复按协议一致性实施。
- 没有真实 Google 账号完成新版本的 Claude 推理验收；模拟上游测试只证明网关发出的 URL/JSON、SSE 聚合和下游响应符合预期。Gemini 地区限制不在本次修复范围，亦不通过切换代理或隐藏地区来规避。

## 来源列表

1. [CPA Antigravity 请求构造](https://github.com/router-for-me/CLIProxyAPI/blob/a270e7b9e57aaecd8f82555f44c2108518ad2330/internal/runtime/executor/antigravity_executor_request.go) — 默认推理域名、路径和 Claude 工具模式。
2. [CPA Antigravity 执行器](https://github.com/router-for-me/CLIProxyAPI/blob/a270e7b9e57aaecd8f82555f44c2108518ad2330/internal/runtime/executor/antigravity_executor_execute.go) — Claude 非流式请求的 SSE 执行与合并。
3. [CPA OpenAI 请求转换](https://github.com/router-for-me/CLIProxyAPI/blob/a270e7b9e57aaecd8f82555f44c2108518ad2330/internal/translator/antigravity/openai/chat-completions/antigravity_openai_request.go) — 请求 envelope 字段。
