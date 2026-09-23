# GPT-6 Sol / Luna OAuth 模型发现兼容性调研（2026-09-23）

## 搜索日志

### 查询词

- `site:openai.com GPT-6 Sol Luna model September 23 2026`
- `site:developers.openai.com/api/docs/models GPT-6 Sol Luna`
- `site:openai.com/index Introducing GPT-6 Sol and Luna availability Codex`

### 访问的来源

- https://openai.com/index/introducing-gpt-6-sol-and-luna/ — 官方发布说明、模型 API ID 与 ChatGPT Work/Codex 可用范围。
- https://developers.openai.com/api/docs/models — 官方模型目录、ID、支持思考档位。
- https://developers.openai.com/api/docs/guides/latest-model — GPT-6 家族调用与兼容性指导。
- https://developers.openai.com/api/docs/changelog — 2026 年 9 月 22 日的模型发布记录。

## 关键发现

- OpenAI 官方发布了 `gpt-6-sol` 和 `gpt-6-luna`；发布说明称两者已在 API 提供，并逐步向 ChatGPT Work/Codex 用户开放。模型可用范围可能随账号计划和逐步发布状态而异。
- 官方模型指导说明 Sol/Luna 支持 `none`、`low`、`medium`、`high`、`xhigh`、`max` 思考强度；`max` 和 `xhigh` 是不同档位。
- 本项目 OAuth 模型发现依赖账号级 Codex `/models` 目录。OpenAI 公共 API 支持模型不代表每个 ChatGPT OAuth 账号均可在 Codex 后端调用；运行时的实际错误显示 GPT-6 Luna 对该 ChatGPT OAuth 账号不支持。
- 后续修正（v0.12.12）：不再合成账号目录中缺失的模型，也不再按 `visibility=hide` 或 `supported_in_api=false` 过滤。上游目录返回且能解析出 ID 的条目全部显示；可用性由实际账号/上游请求判定。

## 数据缺口

- 截图提供了真实 ChatGPT OAuth 账号的 GPT-6 Luna 错误：`The 'gpt-6-luna' model is not supported when using Codex with a ChatGPT account.`
- v0.12.12 Release 编译和自包含包门禁通过；本轮未运行测试，也未用真实 OAuth 账号重新获取目录或调用。需在新版本中刷新模型列表并按账号权限验证。

## 来源列表

1. [Introducing GPT-6 Sol and Luna](https://openai.com/index/introducing-gpt-6-sol-and-luna/) — 官方发布信息、API ID、Codex/ChatGPT Work 可用范围。
2. [OpenAI API Models](https://developers.openai.com/api/docs/models) — 官方模型目录与模型 ID。
3. [Model guidance](https://developers.openai.com/api/docs/guides/latest-model) — GPT-6 调用和 reasoning effort 兼容性。
4. [API Changelog](https://developers.openai.com/api/docs/changelog) — GPT-6 Sol/Luna 的 2026-09-22 发布记录。
