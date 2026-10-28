# Codex 摘要重放与 include 兼容调查（2026-10-28）

截图中的两次请求都在发送上游前失败。诊断不保存正文，因此下面区分现场可确认的信息与代码复现证据。

- `GW-915c2b4d632342d4bdc54b88bdb387a5`：0.63.4，CodexOAuth / gpt-6-luna，HTTP 409，`replay_prepare` / `native_tool_context_unavailable`，`upstream_sent=False`。完整输入 344 项，含 reasoning 24 项、function_call / function_call_output 各 127 项及 compaction 1 项。
- `GW-6793ed01638a43418f6aab7069d740fc`：0.63.4，切换 Flash 后 HTTP 400，`unsupported_protocol_parameter`，无上游尝试。截图中的错误正文表明拒绝位置为 include 白名单；现有诊断没有记录具体 include 值，不能从该记录断言全部请求参数。

## 代码证据与修复

`OpenAiProtocolAdapter.ChatCompletionsResponseToResponses` 将第三方的文字 `reasoning_content` 转为只有 summary 的 reasoning item，不产生第一方密文。旧 `ReadReasoningAnchors` 却把所有 reasoning 与后续工具调用关联，再尝试来源校验；已有第三方工具快照使返回第一方时进入拒绝分支。`PrepareNativeFullInput` 也会将无密文摘要当作原生状态处理，或把部分摘要重新插回请求。

新逻辑仅在 `encrypted_content` 缺失、null 或空字符串时识别为无恢复状态的摘要。完整输入副本去除此类摘要，工具锚点不再引用它。非空密文与非字符串损坏值继续走原有守卫，未放宽路由、分区、过期或重启恢复规则。便携历史原有的语义项、调用结果、缓存字段和原生 sidecar 生命周期不变。

Codex 官方上游在启用 output token replay 且使用 OpenAI provider 时会请求 `output.encrypted_content`。当前 Chat include 白名单不认识该字段，可以复现第二条错误。因此仅在 Responses 转 Chat 的白名单增加该值，原生 Responses 无改动；未知和损坏项继续拒绝。

参考：

- [OpenAI reasoning models](https://developers.openai.com/api/docs/guides/reasoning)：说明无存储模式下的 encrypted_content 与跨工具轮次延续。
- [Codex 官方请求构建源码](https://github.com/openai/codex/blob/main/codex-rs/core/src/client.rs)：`build_responses_request` 中的 `output_token_replay_enabled` 与 `include.push("output.encrypted_content")`。这是上游实现证据，并非公开 API 文档对所有供应商的支持承诺。

## 验证与边界

- 修复前新增摘要回归 13 项中 10 项失败，复现相同 `native_tool_context_unavailable` 与摘要错误透传；3 项真实 / 损坏密文守卫通过。
- 修复后重放、原生隔离、include 和端点定向测试 100/100。
- 端点回归用临时 SQLite、真实 ResponsesEndpoint 与模拟 Codex executor，流式 / 非流式均保留 127 对工具调用与结果，并验证缓存键、顺序及后续便携快照。
- 全量、构建、安装器验证结果记录在 CHANGELOG 与 AGENTS 的本版本交付条目。

未调用真实模型上游，未修改真实用户配置或数据库，未安装或运行安装器。诊断不包含实际请求正文；此修复证明了可复现的兼容缺口，原截图会话与真实上游接受情况仍需部署后验收。
