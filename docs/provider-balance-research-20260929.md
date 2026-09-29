# 供应商官方账户余额 API 调研（2026-09-29）

目标是读取供应商账户真实余额，不将网关 usage ledger 的本地估算当成账户余额。以供应商官方文档或供应商维护的官方客户端代码为依据；没有确认到文档端点的供应商暂不请求。

## 已适配

| 供应商 | 官方接口 | 鉴权/响应 | 实现说明 |
| --- | --- | --- | --- |
| DeepSeek | `GET https://api.deepseek.com/user/balance` | Bearer API Key；`balance_infos` 给出币种、可用总额、赠送余额和充值余额；币种为 CNY/USD | 按接口返回的每个币种分别显示，不做汇率换算。 [官方文档](https://api-docs.deepseek.com/api/get-user-balance) |
| Kimi / Moonshot | `GET /v1/users/me/balance` | Bearer API Key；可用、代金券与现金余额，官方文档标明单位为人民币元 | 大陆站使用 `api.moonshot.cn`，国际站使用 `api.moonshot.ai`，根据已配置供应商 host 请求对应站点，避免跨区发送 Key。 [大陆站文档](https://platform.moonshot.cn/docs/api/balance)、[国际站文档](https://platform.moonshot.ai/docs/api/balance) |
| SiliconFlow | `GET /v1/user/info` | Bearer API Key；返回 `balance`、`chargeBalance`、`totalBalance` 等账户字段 | 官方文档使用 `api.siliconflow.com`，字段单位未在响应 schema 中明确，所以不加货币符号。为兼容既有 `api.siliconflow.cn` 配置，也识别该 host；不带 Key 的只读预检收到 401，证明它要求鉴权，但这不是对 `.cn` 站点服务期限的保证。 [官方文档](https://docs.siliconflow.com/cn/api-reference/userinfo/get-user-info) |
| OpenRouter | `GET https://openrouter.ai/api/v1/credits` | Bearer Management Key（普通推理 Key 可能无权）；返回 `total_credits` 和 `total_usage` | 可用 Credits = `total_credits - total_usage`。文档没有声明货币单位，UI 显示 Credits 而不擅自标为美元。 [官方 API 文档](https://openrouter.ai/docs/api/api-reference/credits/get-remaining-credits) |
| MiniMax | `GET /account/query_balance` | Bearer Secret API Key，Key 必须以 `sk-api-` 开头；余额字段包括 `available_amount`、`cash_balance`、`voucher_balance`、`credit_balance`、`owed_amount` | MiniMax 官方 CLI 根据 Secret API Key 类型选择此端点，并定义响应字段；其官方配置声明国际/中国区域 host 分别为 `api.minimax.io`、`api.minimaxi.com`。响应没有明确币种信息，不附加货币符号。 [官方 CLI endpoint](https://github.com/MiniMax-AI/cli/blob/main/src/client/endpoints.ts)、[官方 CLI response types](https://github.com/MiniMax-AI/cli/blob/main/src/types/api.ts)、[官方 CLI 区域配置](https://github.com/MiniMax-AI/cli/blob/main/src/config/schema.ts) |

## 暂不支持的供应商

目前没有确认到 OpenCode Zen/Go、商汤日日新和 Antigravity OAuth 可供该用户凭据调用的公开官方账户余额查询接口。详情页仍保留原有网关本地用量估算，但显示“暂无可用的官方余额查询接口”，不会把 usage ledger 数据伪装成供应商余额。GPT/Codex OAuth 继续使用项目已有的账户额度/余额端点。

这表示“本次没有验证到可适配端点”，不宣称供应商永远没有余额接口；以后若官方开放文档，应按新增文档再适配。

## 请求安全边界

- 仅允许 HTTPS、默认端口及精确 host 白名单；API Key 不发往用户自填 Base URL，而由适配器构造固定官方 host/path。
- 余额请求不跟随 HTTP 重定向，避免 Authorization 被转发到别的主机；只使用 GET，不触发模型推理或扣费。
- 本地 `/admin/providers/{providerId}/balance` 端点仅允许 loopback 且需要 Local API Key。供应商密钥只在网关服务端解密并放入 Authorization header；不回传至桌面 UI、不写日志、不落库。
- OpenRouter 与 MiniMax 有额外 Key 类型/权限要求。余额查询失败时仅展示脱敏后的错误类别，不展示上游原始错误正文。
- 账户余额仅按需手动获取，不自动轮询；不影响路由、额度限制或供应商启停。
