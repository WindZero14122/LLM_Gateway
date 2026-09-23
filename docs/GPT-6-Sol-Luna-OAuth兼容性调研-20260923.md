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
- 本项目 OAuth 模型发现依赖账号级 Codex `/models` 目录。目录未返回新发布 ID 时，UI 无法添加；原解析器对 ID 不做版本白名单检查，因此需要在发现结果中补齐近期发布的模型，同时保留上游对已声明模型的隐藏/不可用状态。
- 采用的处理是：仅在上游目录完全未提及 `gpt-6-sol` 或 `gpt-6-luna` 时增加该模型；上游显式返回隐藏或 `supported_in_api=false` 时不覆盖。

## 数据缺口

- 未使用真实 OpenAI OAuth 账号调用 Codex `/models` 目录或向 GPT-6 Sol/Luna 发送推理请求；本次只完成本地实现、编译和自包含发布包门禁。
- 个别账号是否已获模型权限，应以该账号目录或实际请求响应确认。

## 来源列表

1. [Introducing GPT-6 Sol and Luna](https://openai.com/index/introducing-gpt-6-sol-and-luna/) — 官方发布信息、API ID、Codex/ChatGPT Work 可用范围。
2. [OpenAI API Models](https://developers.openai.com/api/docs/models) — 官方模型目录与模型 ID。
3. [Model guidance](https://developers.openai.com/api/docs/guides/latest-model) — GPT-6 调用和 reasoning effort 兼容性。
4. [API Changelog](https://developers.openai.com/api/docs/changelog) — GPT-6 Sol/Luna 的 2026-09-22 发布记录。

