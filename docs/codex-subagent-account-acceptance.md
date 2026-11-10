# Codex 加密子代理账号匹配修复验收

版本：0.70.11；日期：2026-11-10。

## 根因与修复

现场失败请求通过 Codex 客户端 Token 认证，但竞争池原生恢复记录 `account_provenance_mismatch`、零个候选、未发送上游。只读核对发现，池内有一个启用的 Codex OAuth 保底成员；其账号元数据匹配客户端 ChatGPT 账号。

`CodexOAuthLoginService.PersistAsync` 使用 `provider.Id` 作为 `OAuthAccount.Id`，把上游账号放入 `MetadataJson.chatgptAccountId`。旧的 `ResolveExactAsync` 直接用客户端 ChatGPT 账号 ID 查询本地账号，从而误判。恢复路径还把该上游 ID 传给凭据执行器，构成第二个错误。

现在先读取供应商的本地账号，精确匹配元数据中的 ChatGPT 账号和已有 subject 约束；返回本地主键。元数据缺失时仅兼容旧主键本身就是上游账号 ID 的记录。损坏元数据、不同账号、不同供应商、禁用账号继续拒绝。解析结果随原生候选进入路由身份与执行器。候选唯一性、认证分区、来源路由和密文保护保持不变。

## 本地验证

- 新增 13 项参数化身份边界测试和 1 项 SQLite 持久化/凭据主键测试。
- 已有 4 项竞争池流式/非流式、portable 开/关测试改用真实登录持久化形状，并验证执行器使用本地主键和后续续聊。
- 全量 Release：2543/2543 通过，零跳过；完整解决方案 Release 构建：零错误，既有 WMC1506 警告。测试编译保留既有三项 CS8602。
- `eng/Validate-Project.ps1` 和 `git diff --check` 通过。

## 真实上游验收

用户明确授权重发原失败子代理上下文。使用独立数据库、独立端口、当前同账号 Codex OAuth 凭据的受保护副本和原加密消息；不修改运行中网关、用户配置或原有数据库。

1. 原加密任务以 `stream=true` 发送至唯一原生成员，返回 HTTP 200、`response.completed` 和针对解密任务的正文。由于最初验收指令禁止工具，该轮明确表示无法读取任务提及的 README，因此只证明解密与转发成功。
2. 增加固定函数工具，明确说明它只提供合成 README fixture，不读取实际文件。真实上游返回 HTTP 200/完成事件和一条该函数调用。
3. 按 Codex 完整历史格式保留原加密消息、原生 reasoning、调用及合成工具结果，回传至同一原生路由；HTTP 200/完成事件，正文精确为 `SUBAGENT_NATIVE_CONTINUATION_OK`。

额外读取并上传真实 README 的试验被自动审批拒绝，没有执行；后续使用固定合成结果完成协议闭环，不将其描述为真正读取项目文件。

边界：验收发现原生 Codex 上游要求 `stream=true`，且不接受 `previous_response_id`。本次修改只修复原事件中的账号映射，不扩展这两项契约；真实工具续答采用完整输入历史。模拟测试中的非流式和 previous_response_id 验证不等于上游支持这些请求形状。

原会话、原始响应、受保护凭据副本和验收工具仅存本地忽略的 artifacts，不提交或上传。

## 交付状态

- x64：`artifacts/LLMGateway-Setup-0.70.11-x64.exe`，67,304,513 字节。
- ARM64：`artifacts/LLMGateway-Setup-0.70.11-arm64.exe`，62,409,506 字节。
- 两份 FileVersion 均为 0.70.11.0，通过自包含运行时、XBF/PRI、资源、PE 架构门禁；仅构建，未安装或运行安装器。
- OpenList 目录查询与两个安装器上传返回工具错误，未确认远端归档；保留本地安装包，不上传校验数据。
- 运行中的旧版网关和桌面 Codex 新一轮子代理验收仍需在安装后执行。
