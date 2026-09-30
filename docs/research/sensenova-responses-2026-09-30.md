# 商汤日日新 Responses 内置供应商依据

查询日期：2026-09-30。资料来源为用户提供的[商汤官方文档](https://platform.sensenova.cn/docs#api-responses)；该站的公开文档内容由页面脚本加载，因此仅看初始 HTML 会遗漏 Responses 章节。此前官方 GitHub 仓库中的旧资料仍以 Chat Completions 为主，不能据此否认新接口。

## 搜索与核验记录

- 查询：商汤官方 `Responses API`、`POST /v1/responses`、支持模型、认证和流式结束事件。
- 官方文档明确给出 `POST https://token.sensenova.cn/v1/responses`，沿用 `Authorization: Bearer` API Key；当前列出的模型为 `sensenova-6.8-flash-lite`、`deepseek-v4-flash`、`deepseek-flash`、`glm-5.2`、`kimi-k3`。
- 接口兼容 OpenAI Responses，支持 `input` 文本/图片、`function` 工具及 SSE。流以 `response.completed`、`response.incomplete` 或 `response.failed` 结束，没有 `[DONE]`。
- 当前为无状态实现：不支持 `previous_response_id`、Conversations、后台任务、Webhook、服务端上下文压缩；调用方需发送完整历史。内置工具、视频和 `input_file` 均不支持。推理模式可能较慢，官方建议 `stream=true`。
- 思考强度目前不可细调；`none` 可关闭，其余强度值多数仅兼容接受而不改变实际强度。模型的实际能力仍应以真实测试为准。

## 模型目录接口

- 官方同一文档的 “List Models” 章节定义 `GET https://token.sensenova.cn/v1/models`，鉴权仍为 `Authorization: Bearer $SENSENOVA_API_KEY`。
- 成功响应为 JSON 对象，其中 `data` 是模型对象数组，模型调用 ID 是每项的字符串 `id`；`name`、能力、上下文长度和价格是附加资料。同步模型只需导入 ID，不能把 `name` 或 OpenRouter slug 当成请求 ID。
- 用户截图中的 401 表示目录请求未通过认证。接口合同与通用 OpenAI-compatible `/models` 相同，但错误提示应提示有效的商汤 `sk-` API Key 和官方 Base URL；代码不能绕过上游鉴权。

### 2026-09-30 内置目录 401 复查

- 用户确认：可成功导入的自定义商汤供应商与内置卡片使用相同的官方 Base URL `https://token.sensenova.cn/v1` 和同一把 API Key（不记录密钥内容）。内置详情页也显示已有已保存密钥掩码，且协议为 Responses。
- 对比客户端实现，二者都使用同一 `HttpClient`、向 `https://token.sensenova.cn/v1/models` 发出 GET，并设置相同 Bearer API Key；只有内置专用目录客户端额外声明了 `Accept: application/json`，而成功的通用目录路径不设置该头。
- 修复为移除这项额外请求头，以匹配用户已验证成功的通用请求。自动化测试验证 URI、Bearer 认证、无额外 Accept 头及模型 ID 解析；真实商汤请求仍需更新版本后由用户复试确认。

## 实现与验证边界

- 新内置卡片默认上游协议为 Responses，base URL 为 `https://token.sensenova.cn/v1`。
- 商汤模型同步现使用专用客户端，规范化 `/v1/models` 路径，并依据官方 `data[].id` 结构提取唯一模型 ID。
- 旧两张内置卡片退出列表，但不自动删除本机历史记录、密钥或模型映射；若需清理旧数据，应另行明确迁移/删除策略。
- 公开文档证实协议形态，不代表本机账户已获权限；真实调用、流式、工具和图片需使用用户账户逐项验收。
