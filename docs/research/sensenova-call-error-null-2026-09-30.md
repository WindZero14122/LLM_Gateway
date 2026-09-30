# 商汤 Responses 成功响应被误判为错误

日期：2026-09-30。范围：内置商汤调用、模型基础测试和共享 Chat/Responses 转换；不更改凭据、供应商端点、能力声明或测试调度。

## 查询与来源

- 查询词：`site.developers.openai.com responses API output usage response object`、`site:github.com/OpenSenseNova responses usage output API SenseNova`。
- [OpenAI Responses 返回结构](https://developers.openai.com/api/reference/cli/resources/responses/methods/create)：`output` 存放输出项目，`error` 对象用于模型生成失败。实际成功请求中的可空 error 不能用“字段存在”判错。
- [商汤官方 GitHub Chat API](https://github.com/OpenSenseNova/SenseNova6.8/blob/main/API_CN.md)：官方 token 主机、Bearer 鉴权及 Chat 形态；该旧文档不能代替新版 Responses 合同。
- [商汤新版文档](https://platform.sensenova.cn/docs#api-responses)：本轮网页工具超时，未把未抓取的内容当作本轮证据。既有接口研究见 `sensenova-responses-2026-09-30.md`。
- 当前 web-search 技能指定的搜索 MCP 不可用，实际通过已有联网工具查询/读取官方来源；没有模拟搜索结果。

## 源码与真实请求证据

- 旧 `ResponsesToChatCompletions` 对 `root.TryGetProperty("error", out _)` 直接返回原始 JSON。`error:null` 成功对象未转换，模型测试仍从 Chat 的 `choices[0].message` 读取，产生截图的 `KeyNotFoundException`。正常下游非流式 Chat 同样可能收到错误的 Responses 结构。
- 使用已保存内置商汤 Key，仅在内存解密并发送到固定 `https://token.sensenova.cn/v1/responses`；不修改数据库、不输出 Key，不保存完整响应正文。每个诊断请求显式限制输出 Token，且不自动重试。
- 旧构建真实 `sensenova-6.8-flash-lite`：HTTP 200、`status=completed`、`error` 为 JSON Null。用量 input=88、output=17、total=105；经过旧转换器后读取 choices，复现相同 `KeyNotFoundException`。
- 同期 `deepseek-flash` 返回 HTTP 429：`code=RateLimitExceeded.EndpointTPMExceeded`、`message=inference exceeds tpm/rpm limit`。这是独立的供应商 TPM/RPM 限制，不是密钥 401，也不能通过判空修复绕过。

## 修复与验证边界

- JSON 的两个转换方向及 Chat→Responses SSE 都仅把非 null 的 error 视为错误；真实错误 envelope 和流式失败仍保留，不伪造成功。
- 修复后使用实际 `ModelTestService`：flash-lite 的 Text、ToolCalling Passed；Vision 请求成功但没有可判断文本，保持 Inconclusive，而不宣称支持图片。DeepSeek 的基础请求仍受 HTTP 429 限流影响。
- 修复后的普通 `ChatCompletionsResponsesAdapter` 处理链，真实 flash-lite 非流式 HTTP 200，返回 Chat `choices` 与可见文本；同轮 SSE 请求返回上游 HTTP 429，真实流式成功未完成验收。本地假上游的流式回归通过，不能将其替代真实流式证据。
- 回归覆盖 error:null 文本、工具、用量、图片测试、本机网关 Chat 路由、Responses 会话回放及流式转换；验证旧源码出现红用例、判空修复后通过。
- 临时探针被 Git 忽略；本轮不新增数据库迁移，不把运行中的 8317 替换成新构建。源码验收、真实处理链验收与安装后的桌面验收分别记录。
