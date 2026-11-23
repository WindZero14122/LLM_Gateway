# Codex 原生 web_search_call 回放修复（0.74.5）

## 现场与根因

追溯码 `GW-7e68d04e91444d38a57f66d04ee9f83e` 记录于 0.74.4：请求在本地 `replay_prepare` 阶段以 HTTP 400 `invalid_native_input_item` 拒绝，参数为 `input[16]`，并且 `UpstreamSent=false`。输入共 33 项，其中一项为 `web_search_call`。

第一方 Codex 的 Responses schema 允许 `web_search_call` 携带可选的 `encrypted_content`。该字段是上游托管搜索状态，不是可跨供应商回放的语义内容。旧实现先对原生工具项统一调用 `ResponsesNativeItemPolicy.Validate`，而该校验会拒绝任何非空 `encrypted_content`；因此合法但不可移植的搜索历史在更早的可丢弃判断之前就被误报为畸形。

## 修复与边界

- `web_search_call`、`local_shell_call`、`local_shell_call_output` 与 `item_reference` 通过 `ResponsesNativeItemPolicy.IsReplayOnlyDroppable` 统一识别。
- 语义回放、响应快照、原生输入校验和增量 continuation 过滤路径都先丢弃这些回放专用项，再进入原生工具严格校验。
- 这些项只在当前历史转换中移除，不会成为可跨路由复用的响应状态；可见消息和其他可移植内容仍按原顺序保留。
- `shell_call`、`shell_call_output` 等必须依赖原生状态的项继续执行 `encrypted_content` 拒绝、格式校验和来源路由检查。竞争池、子代理、认证分区和响应 winner 规则均未改变。

## 验证

- `ResponsesNativeReplayTests` 定向 Release 回归：44/44 通过。
- 回归覆盖三种带 `encrypted_content` 的回放专用项被丢弃，同时确认带 opaque 状态的 `shell_call` 仍以 `invalid_native_input_item` 失败。
- 完整 Release 构建 0 错误（既有 WMC1506 与 3 条 CS8602 警告），版本门禁通过；带 TRX 的完整 Release 测试复跑 2735/2735 通过。首次全量 2734/2735，唯一失败仍是 0.74.4 已记录过的 64 MiB chunked 本地回环发送连接重置，该项随后单跑及完整复跑均通过。
- x64 与原生 ARM64 自包含安装器均通过版本、运行时、XBF/PRI、资源和 PE 架构门禁，仅构建、未运行安装器；文件名、大小与 SHA-256 记录于 `CHANGELOG.md`。

本次修复针对本地回放准备误判，不尝试把托管搜索密文转发给不兼容的上游；真实账号续聊和安装后运行仍需以实际发布包验收。