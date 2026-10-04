# Antigravity Gemini 3 Thought Signature Research

日期：2026-10-04

## 结论

Gemini 3 的工具回合要求把上游返回的函数调用 part 原样续传。签名位于 `Part.thought_signature`，而不是 `FunctionCall` 内部；REST JSON 字段名为 `thoughtSignature`。网关如果只保留函数名和参数、丢弃签名，下一轮会收到：

`Function call is missing a thought_signature in functionCall parts.`

## 官方证据

1. Google APIs Protobuf 将 `thought_signature` 定义为 `Part` 上的可选 bytes 字段，和 `function_call` 同级：
   - https://github.com/googleapis/googleapis/blob/master/google/ai/generativelanguage/v1beta/content.proto
2. Google ADK Java 的 Chat Completions 兼容层将 `tool_calls[].extra_content.google.thought_signature` 中的 Base64 解码后写入 `Part.thoughtSignature`，并把 tool-call id 写入对应 `FunctionCall.id`：
   - https://github.com/google/adk-java/blob/main/core/src/main/java/com/google/adk/models/chat/ChatCompletionsCommon.java
3. Google Perfetto 的 Gemini 协议实现说明：加密 reasoning 状态附着在第一个 `functionCall` part 上，后续请求必须原样回传，否则 API 会拒绝：
   - https://github.com/google/perfetto/blob/main/ui/src/plugins/dev.perfetto.LlmProtocolGemini/gemini_protocol.ts

## 网关设计

- Antigravity 响应适配：把 part 级 `thoughtSignature` 保存为 Chat tool call 的 `extra_content.google.thought_signature`。
- Antigravity 请求适配：从该兼容字段还原 part 级 `thoughtSignature`；存在签名时同时回传 `functionCall.id`。
- Responses 桥接：流式和非流式均透传 `extra_content`，不把它写入函数参数或可见文本。
- 客户端兼容：网关按 provider、上游模型、OAuth 账号和 call id 做 24 小时有界内存缓存；即使 Codex 丢弃未知的 `extra_content` 字段，下一轮仍可只凭 call id 恢复真实签名。
- 安全边界：没有真实签名时保持缺失，不合成占位值；缓存不持久化，不保存凭据或完整请求正文。

## 验证缺口

自动化测试覆盖非流式、SSE、Chat/Responses 往返和客户端丢弃扩展后的服务端恢复。真实 Antigravity 账号的 Codex 工具续聊仍需要部署后验收。
