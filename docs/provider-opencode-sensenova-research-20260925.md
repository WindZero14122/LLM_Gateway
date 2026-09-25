# OpenCode 与商汤日日新 API 专项调研

日期：2026-09-25  
范围：核对官方公开 API 文档/官方源码，判断是否需要网关内置供应商及协议适配。

## 结论

- OpenCode Go 和 OpenCode Zen 都应配置专用供应商预设。OpenCode 官方客户端对 `providerID` 以 `opencode` 开头的供应商统一添加专属请求头，因此两个服务端点都应适配。OpenCode 的具体模型可能使用 Chat Completions 或 Responses；本项目支持按模型选择上游协议。
- 当前 SenseNova 6.8 Preview API 明确兼容 OpenAI SDK，使用标准 Chat Completions，不需要额外请求/响应转换；保留通用 OpenAI-compatible 供应商即可。
- 商汤官方旧版 SenseNova Fusion API 与标准 Chat Completions 确有差异，包括端点路径、`max_new_tokens` 字段、图片 URL 结构以及包装式响应/SSE 数据。因此只针对旧版 Fusion 增加单独预设和适配，不将旧协议行为套用到当前 API。

## OpenCode 官方证据

1. [OpenCode Go 官方指南](https://opencode.ai/docs/go/)建议客户端提供自己的 User-Agent，并为每个对话持续使用稳定的 `x-opencode-session`。其兼容客户端章节描述了原生会话头识别；稳定会话头仍是明确推荐项。
2. [OpenCode 官方客户端请求实现](https://github.com/anomalyco/opencode/blob/dev/packages/opencode/src/session/llm/request.ts)在供应商 ID 以 `opencode` 开头时加入 `x-opencode-project`、`x-opencode-session`、`x-opencode-request`、`x-opencode-client` 和 `User-Agent`。官方供应商定义中的 Zen 与 Go 分别为 `opencode` 和 `opencode-go`，均满足该判断。
3. [OpenCode Zen 官方文档](https://opencode.ai/docs/zen/)与[Go 官方文档](https://opencode.ai/docs/go/)列出的模型并不统一限定为一种 API 路径。官方[自定义供应商文档](https://opencode.ai/docs/providers)提供了通用供应商配置说明。

### 实现边界

- Zen 预设：`https://opencode.ai/zen/v1`；Go 预设：`https://opencode.ai/zen/go/v1`。
- 会话 ID 尽量从下游 OpenCode 头、通用 session/conversation 头或请求元数据映射；没有会话信息时不伪造不稳定 ID。
- 请求 ID、客户端、项目等头保留合法调用方值，否则使用网关标识/请求上下文生成默认值；头值会剔除控制字符。
- 当前覆盖 Chat Completions 和 Responses；官方文档列出的 Anthropic Messages 与 `systemone` 不在此适配范围。

## SenseNova 官方证据

1. [SenseNova 6.8 Preview 官方中文 API](https://github.com/OpenSenseNova/SenseNova6.8/blob/main/API_CN.md)和[官方英文 API](https://github.com/OpenSenseNova/SenseNova6.8/blob/main/API.md)使用 `https://token.sensenova.cn/v1/chat/completions`、Bearer 鉴权、`model`/`messages`/`max_tokens`，并说明兼容 OpenAI SDK；响应、流式输出和视觉输入均采用标准 Chat Completions 形态。
2. [商汤官方平台 API 文档](https://platform.sensenova.cn/product/APIService/document)描述的旧版 Fusion Chat API 使用 `/v1/llm/chat-completions`、`max_new_tokens`，图片 URL 为字符串，并以 `data`/`status` 包装返回；消息内容与 SSE 增量也与标准 OpenAI Chat 结构不同。

### 适配边界与限制

- 当前 6.8 API 走通用 OpenAI-compatible 供应商；不引入无必要的定制转换。
- 旧版预设 base URL 为 `https://api.sensenova.cn/v1/llm`，适配器将标准下游 Chat 请求/响应和 SSE 数据转换为 Fusion 格式。
- 对旧版请求，将 `max_tokens` 或 `max_completion_tokens` 转为 `max_new_tokens`，并把标准 `image_url: {url: ...}` 转为旧接口要求的字符串形式。
- 官方旧版资料未能确认工具调用兼容性，本实现不宣称支持该能力；应通过模型测试验证具体账户/模型可用性。

## 调研方式与遗漏

- 仅采用厂商官方文档及官方 GitHub 源码/仓库；检索日期为 2026-09-25。
- 按项目 web-search 调研流程尝试了 Bilibili 定向检索，但现有检索能力未返回可用于核实协议的相关视频结果，因此结论不依赖二手视频。
- 未执行真实账号调用；厂商的模型清单、兼容能力和端点可能演进，配置前仍应核对账户当前文档。
