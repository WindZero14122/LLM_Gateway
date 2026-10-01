# Codex重连、商汤input与日志标题修复依据

日期：2026-10-01。范围：网关Responses执行路径、严格供应商input字段、Codex模型别名。使用OpenAI Docs与web-search技能；后者列举的专属MCP工具不可用，本轮实际使用内置web搜索和抓取。

## 查询与来源

- 查询：Responses stream response.completed Codex；internal_chat_message_metadata_passthrough；stream closed before response.completed；商汤Responses官方文档。
- [OpenAI流式文档](https://developers.openai.com/api/docs/guides/streaming-responses)：语义SSE事件包括response.completed，HTTP成功或EOF不能替代终结事件。
- [Codex官方流读取源码](https://github.com/openai/codex/blob/main/codex-rs/codex-api/src/sse/responses.rs)：Responses终结判断。缺终结错误本身不能区分网络、上游和网关取消。
- [Codex官方消息schema](https://github.com/openai/codex/blob/main/codex-rs/app-server-protocol/schema/json/v2/RawResponseItemCompletedNotification.json)：input message/reasoning等对象可能带internal_chat_message_metadata_passthrough；用户截图明确商汤拒收该字段。
- [商汤速率说明](https://www.sensecore.cn/help/docs/model-as-a-service/nova/pricing)：RPM或TPM超出返回429，不能据此推断本账号具体额度数值。
- [商汤Responses官方页](https://platform.sensenova.cn/docs#api-responses)本轮抓取超时；沿用既有研究确认的官方token主机。本轮flash-lite真实流和真实CodexCLI完成支持该路径，deepseek-flash429不能当作成功。

## 本机证据

- 生产0.36.1；OpenAI保存TimeoutSeconds=10；最近20条请求10.015～10.338秒504。提高CodexOAuth执行超时下限300秒、取消HTTP客户端120秒独立超时，null与更长配置保持，不修改保存配置。
- 原生SSE逐段FlushAsync；模拟11秒响应在保存10秒超时下端点回归通过，缺终结仍失败。真实Sol两次流完成，首段在结束前到达。
- 商汤仅清理input直接对象私有字段，不递归删除content或arguments中的同名业务字段；strict模拟上游和真实flash-lite/CodexCLI通过。
- 新账本保存规范公开模型ID；历史alias经配置与attempt展示可读名称，不迁移或写回历史数据。

## 数据缺口

- deepseek-flash本轮上游429未恢复；flash-lite通过不能替代该模型验收。不自动切模型或循环重试掩盖供应商拒绝。
- 新版生产桌面未安装、未截图；真实CodexCLI短文本与协议回归不等同所有长会话和完整工具往返验收。
