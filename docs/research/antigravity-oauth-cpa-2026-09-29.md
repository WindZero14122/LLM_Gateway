# Antigravity OAuth / CLIProxyAPI 调研

调研日期：2026-09-29
参考实现：CLIProxyAPI（`router-for-me/CLIProxyAPI`，MIT）

## 结论

CLIProxyAPI 将 Antigravity 作为独立 OAuth 供应商处理，而不是普通 OpenAI-compatible API Key 供应商。浏览器授权、Google OAuth token 刷新、Cloud Code Assist 项目发现、模型目录和推理请求都需要专用适配。网关因此复用现有 OpenAI OAuth 的账户卡片、登录/状态/模型管理交互，但后端使用独立 Antigravity OAuth、请求封装和响应转换。

## CPA 的实现路径

1. 使用 Google OAuth authorization-code + PKCE 浏览器流程，申请离线访问权限以获得 refresh token；授权完成后读取 Google 用户资料。项目列出的 scope 包含 cloud-platform、userinfo.email/profile，以及 Cloud Code Assist 相关 scope。授权回调监听 `http://localhost:51121/oauth-callback`。
2. 取得 token 后调用 Cloud Code Assist `loadCodeAssist` 解析账号关联的 project。仅在服务端未返回可用 project 时，才进入 `onboardUser` 流程。CPA 选择顺序为 `allowedTiers` 中 `isDefault` 的 tier、`currentTier`、最后回退到 `free-tier`；网关沿用此默认逻辑，并且不自行挑选非默认档位。之后调用模型目录接口取得可用模型。
3. 推理走 Cloud Code Assist 专有端点，而不是标准 OpenAI Chat/Responses URL：非流式 `generateContent`，流式 `streamGenerateContent`（`alt=sse`）。请求体包含 project、model、user agent、request id/type、session id 等封装字段；Chat 工具、图片及内容块需映射到该格式，响应和 SSE 事件再转换回网关协议。
4. refresh token 由 OAuth 账户管理；遇到授权失效时刷新令牌并有限重试。项目标识需随账户凭据一并保存，否则无法构造后续 Cloud Code Assist 请求。

## 本网关适配范围

- 独立内置 Antigravity OAuth 供应商，沿用 GPT OAuth 的卡片、浏览器登录、授权状态、启停、模型列表和连接/模型测试交互；内置供应商不可删除。
- 令牌沿用现有 OAuth 事务、DPAPI 加密存储和统一续期协调器；Cloud Code Assist project id 放在账户元数据中并随刷新保留。
- 在供应商层转换 Antigravity 请求/响应；在服务层支持 Chat Completions 上游和 Codex Responses 下游的桥接，并覆盖流式、工具、图片及测试探针。
- `/v1/models/codex` 纳入该 OAuth 供应商模型，使模型编辑页声明的 context、reasoning effort、image 和 tool 能力可应用于 Codex 模型目录。

## 风险与验证边界

Cloud Code Assist 推理、项目加载和入驻接口来自 CPA 对官方客户端行为的实现，属于未在本次调研中找到稳定公开 API 合同的服务端点；不应承诺长期兼容。`onboardUser` 会按上面的服务端默认 tier 初始化项目，因此它不仅是 token 登录；用户应只在了解自己账号当前可用档位后继续授权。实现仅复用协议行为，没有复制 CPA 源代码。浏览器授权回调端口可能与本机其他程序冲突；登录被 Google OAuth 客户端/账号政策拒绝时，应显示授权错误而不能降级为普通 API Key。

本次没有使用真实 Google 账号授权，也没有发送真实 Cloud Code Assist 推理请求。构建和自动化测试只验证本地转换、令牌、目录和假 HTTP handler 行为，不代表 Google 端到端验收。不得把 OAuth 客户端凭据写入调研文档或普通日志。

## 参考资料

检索记录：先尝试公开网页检索 CPA 的 `allowedTiers` / `onboardUser` 代码，检索服务返回 404；随后通过 GitHub 仓库文件接口直接核对下列 `auth.go`、`constants.go` 与请求执行器，并固定到具体提交。资料缺口：本次未找到这些 Cloud Code Assist 内部端点的稳定公开协议文档，也未使用真实账号完成授权或推理验证。

- [CLIProxyAPI Antigravity OAuth 实现](https://github.com/router-for-me/CLIProxyAPI/blob/316ae583e391a08ea0aa66c8ff9faf1d1644a5a1/internal/auth/antigravity/auth.go)
- [CLIProxyAPI Antigravity OAuth 常量与端点](https://github.com/router-for-me/CLIProxyAPI/blob/2ba464d44bf77cf6d24a93dd15078df21284c28f/internal/auth/antigravity/constants.go)
- [CLIProxyAPI Cloud Code Assist 请求实现](https://github.com/router-for-me/CLIProxyAPI/blob/574b16d5b7439ed91497ad9ced21c51db5ea1eb0/internal/runtime/executor/antigravity_executor_request.go)
- [CLIProxyAPI 许可](https://github.com/router-for-me/CLIProxyAPI/blob/main/LICENSE)
