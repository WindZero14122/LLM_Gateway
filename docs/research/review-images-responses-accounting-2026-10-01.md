# 灵感评审附图、测试 UI 与 Responses 记账

日期：2026-10-01；版本：0.35.0。

## 搜索日志与来源

- 查询：`Responses streaming response.completed response.failed events`，限定 OpenAI 官方域名。
- 已打开 [Streaming API responses](https://developers.openai.com/api/docs/guides/streaming-responses) 和 [Models and inference](https://developers.openai.com/siwc/token-sharing-open-source/models-and-inference)。后者明确要求读到 `response.completed` 才认定成功，`response.failed`、`response.incomplete` 和中断分开处理。不是只看 HTTP 200，也不是 Chat 的 `[DONE]`。
- 搜索技能指定 MCP 不可用，使用当前网页搜索工具；结论来自实际打开的官方页面。

## 源码问题与修复

- 原灵感评审构造的是字符串 user content，没有附图。现在只读取当前灵感原始快照的附件，按顺序使用 Chat `image_url` data URL；现有 Chat→Responses 转换负责上游协议映射。缺失、长度不符、不支持格式、解码失败均中止，不偷偷改成纯文本评审。保留优先级与并发修改检查；图片作为不可信需求材料，不作为指令。
- 单张8 MiB、原图总量20 MiB；最终 UTF-8 JSON另受20 MiB限制（包含 Base64 膨胀及提示词）。图片解码限制3200万像素，不扩展原有存储范围。无 schema migration。
- 原 Responses 端点在整条流复制完成后才提取 usage；`RequestAborted` 即使发生在完成事件之后仍记499。新 tracker 只观察成功写入下游响应流的字节，以完整 SSE frame / JSON `status` 识别完成和错误，并在复制异常的 finally 中保留 usage。已完成之后的客户端取消/尾部断流不覆盖成功；完成前取消记499，缺终结/显式失败记502，真实 HTTP 错误/超限保留失败，超时保留504。
- SSE event 名与 JSON type 冲突拒绝成功，UTF-8跨chunk/CRLF/多行data可解析，Content-Type不区分大小写。`[DONE]`、输出文字或 HTTP 2xx 本身均不构成 Responses 完成证据。
- 成功写入服务器响应流不等于客户端应用确认收到；协议失败发生在 HTTP 头已发出后，账本可以记502而线上HTTP状态仍是200，客户端应读取原始终结事件。这是流式HTTP正常边界，不改写或伪造已发出的状态码。
- 只处理新请求，不批量修改历史账本。Chat→Responses与Antigravity转换路径保持现有协议处理，未借此扩大到竞争池或重写其他协议。

## 验证与数据缺口

- 新请求构造器、原生响应 tracker 与 Codex endpoint 账本用例均使用合成数据和临时库，无真实令牌、附图或上游推理。端点用例检查最终状态、IsWinner、WasCancelled及tokens；并非只测试独立 parser。
- 测试 UI 抽成链接生产代码的隔离 WinUI 验收程序，可构建，无网关、无生产数据库。Computer Use 启动应用授权超时，未取得本轮截图，不宣称原生窗口/生产页面视觉验收通过。
- 尚未进行真实 Codex账号尾流复验或真实视觉模型识图验收；模型需要视觉输入能力。构建/全量结果与安装包详见 HANDOFF。
