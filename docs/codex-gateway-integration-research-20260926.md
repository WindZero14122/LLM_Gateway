# Codex 模型选择器与 LLM Gateway 集成调研

日期：2026-09-26

## 目标与关键约束

目标是在同一个 Codex provider 身份和会话中，让 Codex 模型选择器上的每个 Gateway 模型 ID 决定上游路由。官方 GPT 模型也经由 Gateway，并由 Gateway 的 Codex OAuth 供应商处理；其他模型则按 Gateway 的直接映射交给相应 API Key 供应商。不能要求用户通过切换 Codex provider 才能在 GPT 与第三方模型之间切换。

本方案以 OpenCodex 的单 provider / 多模型目录思路为参考：[OpenCodex 项目](https://github.com/lidge-jun/opencodex)。选择统一 Responses provider，是为了让模型选择变化只影响请求里的模型 ID，而不改变 Codex 会话所属的 provider。Gateway 目录只发布当前已启用、可被 `/v1/responses` 识别的直接模型 ID；竞争池不作为 Codex 模型条目。

## 配置与模型目录

- Codex 使用一个名为 `llm_gateway` 的自定义 `responses` provider，Base URL 指向本机 Gateway。选择器中的模型 slug 与 Gateway `/v1/models/codex` 返回的公共模型 ID 完全一致。
- `/v1/models/codex` 复用 Gateway 鉴权，只返回启用的直接映射，不暴露 API Key，也不虚构上下文窗口或能力。
- Codex 当前安装版本的模型目录通过本机 `codex debug models --bundled` 获取；Catalog 合并器保留精确匹配的原生模型项，并从一个安全原生模板生成 Gateway 路由项。Gateway 未声明的上下文长度和特性不会从模板继承；模板中 Codex 的通用工具使用指令保留，以维持 coding-agent 工作流。
- 已安装 Codex CLI 的命令会在单独的 `CODEX_HOME` 下运行，不读取或更改真实 Codex 配置。目录同步是显式操作；静态 `model_catalog_json` 更新后需要重新启动 Codex 才能看到新的选择器条目。
- 配置更新仅由用户显式触发。原 `config.toml` 由带校验标记的最小 managed blocks 扩展，先创建原始备份；外部改动或歧义会阻止覆盖/恢复。Local API Key 只以当前 Windows 用户 DPAPI 密文存放，Codex `auth.command` 按需解密到标准输出，不写入 TOML 或环境变量。

Codex 桌面版对自定义目录项的展示受其自身 renderer 版本影响。CLI 配置能力与桌面模型选择器是否实际显示第三方模型是两项不同的验收；本项目未在真实用户配置或桌面会话中预先应用配置。

## 同会话跨上游续接

Responses 的 `previous_response_id` 可用来延续多轮对话，但调用方不能把一个上游的响应 ID 交给另一家上游。官方 Responses 文档还明确说明：使用 `previous_response_id` 时，上一响应的 `instructions` 不会自动带入下一次请求。因此 Gateway 必须在上游发生变化时自行重放语义历史，而不能只改模型字段并透传响应 ID。[Responses API 参考](https://developers.openai.com/api/reference/cli/resources/responses/methods/create)

Gateway 采用进程内、有界、限时缓存保存每轮请求与已完成响应的可移植内容。路由保持不变时，Responses 原生上游可继续使用其 ID；改到 Chat Completions 或不同 Responses 路由时，将文本消息和 function call / output 按顺序展开，移除 `previous_response_id` 后提交完整语义上下文。路由身份包含供应商、Gateway 模型记录、实际上游模型、Base URL 摘要、协议及 OAuth 账号。

不跨供应商重放加密 reasoning 内容；已知、过期、淘汰、过大或含不支持项目的历史无法安全重放时，Gateway 明确返回冲突错误，要求新会话/重试，不会静默退化为只发送最后一轮。缓存只驻留内存，不写入 SQLite 或日志。工具调用 ID 与对应工具结果需一起保留，避免模型切换造成工具重复执行。

## 验收边界

自动化回归验证目录鉴权/过滤、Codex catalog 合并、配置文本编辑往返、Responses 语义重放、工具调用续接和缓存限制。构建/测试通过不等同于真实供应商或 Codex Desktop 验收。最终还需在用户显式应用配置后，以新会话验证模型选择器条目、GPT OAuth 请求、Chat-only 第三方模型请求、同一会话切换及跨上游工具往返；桌面端若过滤第三方模型，需按其实际版本重新评估 renderer 限制。
