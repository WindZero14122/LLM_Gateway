# OpenCode Go free 请求头适配

仅 OpenCodeGoApiKey，按实际上游 model 的 -free 后缀或精确 big-pickle 启用。默认 User-Agent 为 opencode/1.19.5（2026-10-28 正式发布），合法 OpenCode >=1.17.0 标识保留。Zen、其他供应商和 Go 付费模型保持原策略。

会话 ID 保留 ses_ + 12 hex + 14 base62 格式；其余通过供应商 ID、端点、原会话或请求 ID 的 SHA-256 键建立内存映射。上限 10000 条，滑动闲置期限 24 小时。无会话时按请求区分，重试沿用 requestId。重启、容量淘汰和过期后映射更新。编码遵循官方 48 位时间与计数结构；验证不推断截断时间的完整 Unix epoch。

方案偏差：Provider 不包含凭据，映射按供应商与端点隔离，不额外传递密钥。凭据轮换不清除亲和性映射；这里只缓存上游会话标识，不缓存认证、正文或 Responses 原生续聊状态。

覆盖 Chat、Responses、相互转换、模型测试、Race 每候选及 MCP 图片识别共用头入口。Anthropic Messages 和上游模型目录没有套用生成请求策略。模型可用性与协议仍以实际 Go 目录和账户权限为准，不自动改发 Zen 或付费模型。

证据：
- https://github.com/anomalyco/opencode/releases/tag/v1.19.5
- https://github.com/anomalyco/opencode/blob/7945de208964a49300d7f770d1a71d078db9a4c4/packages/opencode/src/session/llm/request.ts
- https://github.com/anomalyco/opencode/blob/7945de208964a49300d7f770d1a71d078db9a4c4/packages/opencode/src/id/id.ts
- https://github.com/anomalyco/opencode/issues/49433#issuecomment-5713703565

上游门禁不是稳定公开契约，错误也可能受工具列表、压缩形态影响。测试只用模拟/本地数据，未调用真实 free 上游。部署后需分别验收最小文本、连续两轮、流式、工具调用与压缩；头适配通过不代表真实服务承诺可用。不改变用户工具权限或注入虚假工具，不增加免费层错误重试。
