# CommandCode Responses 兼容与重连修复依据

日期：2026-10-01。范围：Codex 经 LLM Gateway 的 CommandCode Provider API Responses 请求。

## 事件与查询

- 本机 Codex 会话出现 `invalid request error trace_id: d8215230...`，失败发生在工具调用结果回传后的下一轮。
- 网关账本只读查询确认 CommandCode 路由同时存在 HTTP 400 与约 10 秒后的 HTTP 504；失败请求后 Codex 出现 `stream disconnected before completion: stream closed before response.completed`。
- 查询：CommandCode `tool_choice` Responses、`stream closed before response.completed`、CommandCode Provider API 兼容约束。

## 已核对证据

- GitHub 公开兼容注册表 [oh-my-pi commandcode.kdl](https://github.com/can1357/oh-my-pi/blob/32e89b84b26a7cff649924a98e2f8eec052ede66/packages/catalog/src/compat/rules/providers/commandcode.kdl) 明确：CommandCode 的 `openai-responses` 端点拒绝对象形式的 `tool_choice`；厂商适配层应把命名选择降级为 `required` 或使用 `auto`，并声明 `supports-store false`、`supports-developer-role false`。同文件列出 `deepseek/deepseek-v4.1-flash` 的思考挡位为 `low/high/max`。
- 本机已安装的 codex-router 文档 `%LOCALAPPDATA%\codex-router\README.md` 与 `AGENTS.md` 记录：部分上游在 `tool_choice: "required"` 或对象形状下返回 HTTP 400，而在 `"auto"` 下可以正常调用工具；该限制按模型启用，不能笼统放宽其他供应商。
- 本仓库现有 `ResponsesEndpoint.ForwardAsync` 对除商汤外的第三方 Responses 供应商原样透传；`UpstreamRequestTimeoutPolicy` 也只对 OAuth 路径设置短超时保护。

## 修复结论

- 对精确主机 `api.commandcode.ai` 增加窄兼容层：`tool_choice` 为对象或 `required` 时改为 `auto`，移除 `store`，把 `input` 直接条目中的 `developer` 角色改为 `system`。
- 对同一主机把已保存的短推理超时按至少 300 秒执行；`null` 仍保持不限时，较长配置不被缩短。
- 最终 SSE 完整性仍由既有 `ResponsesDeliveryTracker` 判断，不以 HTTP 200/EOF 伪造 `response.completed`。
- 定向测试 23/23、本机回环权限下全量测试 797/797 通过；Release/自包含发布/版本门禁通过，安装器 `artifacts/LLMGateway-Setup-0.37.1.exe`（81,219,806字节，SHA-256 `60A6AAF102CE214322F62F5FF0D7537ED0BC40C6A453BB3B28957859775BB200`）已生成但未安装。

## 数据缺口

- 本轮未取得 CommandCode 官方文档页面，KDL 与本地 router 材料属于公开/本机兼容实现证据，不是厂商官方合同。
- 未在改动后的运行实例上重新发起真实 CommandCode 请求；需要部署新版本并用同一账号复验工具回合、长思考回合与完整 `response.completed`。
