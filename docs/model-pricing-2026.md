# 模型 API 参考价格（2026-02 至今）

单位：**每 1M tokens**，未注明时为 CNY（OpenAI OAuth 和 Kimi K2.6 为 USD）。新建模型时可预填，无已保存价格时可用于估算，模型编辑中已配置的价格优先。

> **成本统计汇率**：模型价格按其标注币种保存；统计聚合统一折算为人民币（CNY），固定使用 `1 USD = 6.8 CNY`。CNY 与历史编辑器中的 RMB 视为同一币种；其他未知币种不会擅自换算。

## OpenAI OAuth（2026-12-13 核对）

按 [OpenAI API 定价](https://developers.openai.com/api/docs/pricing)和下列官方模型页的 **Standard 短上下文**价格估算 API 等值成本，不是 ChatGPT 订阅价格或额度扣减规则。单一价格预设不包含 Fast、长上下文、缓存写入时长等差价。例如 GPT-6.3 Astra 的输入超过 272k 后适用长上下文价，不能直接用表内单价对账。

| 模型 | 输入（USD） | 缓存读取（USD） | 输出（USD） | Codex 默认上下文 |
|---|---:|---:|---:|---:|
| [GPT-6.3 Astra](https://developers.openai.com/api/docs/models/gpt-6.3-astra) | 8 | 0.40 | 40 | 272k |
| [GPT-6.2 Astra](https://developers.openai.com/api/docs/models/gpt-6.2-astra) | 8 | 0.40 | 40 | 272k |
| [GPT-6.2 Sol](https://developers.openai.com/api/docs/models/gpt-6.2-sol) | 2 | 0.10 | 10 | 500k |
| [GPT-6.1 Terra](https://developers.openai.com/api/docs/models/gpt-6.1-terra) | 1 | 0.05 | 5 | 500k |
| [GPT-6.1 Sol](https://developers.openai.com/api/docs/models/gpt-6.1-sol) | 2 | 0.10 | 10 | 500k |
| [GPT-6 Astra](https://developers.openai.com/api/docs/models/gpt-6-astra) | 10 | 1 | 50 | 272k |
| [GPT-6 Sol](https://developers.openai.com/api/docs/models/gpt-6-sol) | 2 | 0.20 | 10 | 272k |
| [GPT-6 Luna](https://developers.openai.com/api/docs/models/gpt-6-luna) | 0.10 | 0.01 | 0.50 | 272k |
| [GPT-5.6 Luna](https://developers.openai.com/api/docs/models/gpt-5.6-luna) | 0.20 | 0.02 | 1.20 | 272k |

`CodexOAuthModelPresets` 仅按 OpenAI OAuth 和精确模型 ID 匹配，不给同名第三方路由套价，也不会向账号目录补入未返回的模型。导入候选中，GPT-5.6 系列仅保留 Luna；不删除已有条目。上下文及原生输入信息来自 Codex 0.177.4 账号目录快照，表内的 Codex 默认上下文并非最大窗口。网关新建 OpenAI OAuth 模型时统一预填 1024k（1,024,000 tokens），不改写已保存的设置，也不代表上游支持该长度。输入信息不等于网关已开放相应转发能力，实际可用模型及权限以账号为准。

## DeepSeek（官方，2026-08 抓取）

| 模型 | 输入（未命中） | 输入（缓存命中） | 输出 | 备注 |
|---|---|---|---|---|
| deepseek-v4-flash | 1 元 | 0.02 元 | 2 元 | 官方当前主力，1M 上下文 |
| deepseek-v4-pro | 3 元 | 0.025 元 | 6 元 | |
| deepseek-chat | 2 元 | 0.5 元 | 8 元 | 2026-02-25 调价后；已停用并入 V4-Flash（保留兼容） |
| deepseek-reasoner | 4 元 | 1 元 | 16 元 | 同上，对应 V4-Flash 推理模式 |

来源：https://api-docs.deepseek.com/zh-cn/quick_start/pricing
注意：官方公告"计划近期上调定价"，以官网为准。

## 阿里通义（官方，2026-05 定价）

| 模型 | 输入（未命中） | 输入（缓存命中） | 输出 |
|---|---|---|---|
| qwen3.7-max | 12 元 | 1.2 元 | 36 元 |
| qwen3.7-plus | ~3 元（2.998） | 未获取 | ~12 元（11.991） |
| qwen3-max | 2.5 元（0-32K 档） | 未获取 | 10 元 |
| qwen3.5-plus | 0.8 元 | 未获取 | 4.8 元 |
| qwen-max（旧版） | 2.4 元 | 未获取 | 9.6 元 |
| qwen-turbo（旧版） | 0.3 元 | 未获取 | 0.6 元 |

来源：https://help.aliyun.com/zh/model-studio/model-pricing

## 智谱 GLM（官方，2026-06）

| 模型 | 输入（未命中） | 输入（缓存命中） | 输出 |
|---|---|---|---|
| glm-5.2 | 8 元 | 2 元 | 28 元 |
| glm-5.1 | 6 元（<32K） | 1.3 元 | 24 元 |
| glm-5-turbo | 5 元（<32K） | 1.2 元 | 22 元 |
| glm-5 | 4 元（<32K） | 1 元 | 18 元 |
| glm-4.7 | 2 元（<32K） | 0.4 元 | 8 元 |
| glm-4.5-air | 0.8 元 | 0.16 元 | 2 元 |
| glm-4.7-flashx | 0.5 元 | 0.1 元 | 3 元 |
| glm-4.7-flash | 免费 | 免费 | 免费 |

来源：https://bigmodel.cn/pricing

## 字节豆包（官方，2026-06 火山引擎）

| 模型 | 输入（未命中） | 输入（缓存命中） | 输出 |
|---|---|---|---|
| doubao-seed-2.0-pro | 3.2 元（<32K） | 0.64 元 | 16 元 |
| doubao-2.1-pro | 6 元 | 1.2 元 | 30 元（2026-06-23 发布） |
| doubao-2.1-turbo | 3 元（约 Pro 一半） | 0.6 元 | 15 元 |

来源：https://www.volcengine.com/docs/6492/1544808

## 月之暗面 Kimi（官方）

| 模型 | 输入（未命中） | 输入（缓存命中） | 输出 | 币种 |
|---|---|---|---|---|
| kimi-k2.6 | $0.95 | $0.16 | $4.00 | USD（2026-07 抓取） |
| kimi-k3 | 20 元 | 2 元 | 100 元 | CNY（2026-06 报道） |
| moonshot-v1-8k/32k/128k | 12/24/60 元 | 4/8/20 元 | 12/24/60 元 | CNY（旧档） |

来源：https://www.kimi.com/zh-tw/resources/kimi-k2-6-pricing

## 未获取到 2026 官方价的（估算参考，谨慎使用）

- 百度文心：ernie-4.5 输入 10 / 输出 20；ernie-3.5 输入 5 / 输出 10；ernie-turbo 输入 3 / 输出 6（估算）
- 腾讯混元：hunyuan-turbo 输入 15 / 输出 50；hunyuan-pro / large 输入 30 / 输出 100（估算）
- MiniMax：abab6.5s-chat 输入 1 / 输出 2；minimax-m1 输入 2 / 输出 8（估算）

> 上述估算值来自 2025 年公开信息，2026 年可能有调整，建议以厂商官网为准。
