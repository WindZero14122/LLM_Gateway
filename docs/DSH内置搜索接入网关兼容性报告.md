# DSH 内置搜索工具接入 LLM Gateway 兼容性报告

> 用途：交给“搜索中转”开发会话，作为实现 DSH 内置 `web_search` 后端适配的需求与排查依据。
>
> 本报告只记录调查和测试结论，不包含代码修改方案的最终实现。

## 1. 背景

DSH 原本使用 DeepSeek 官方内置搜索工具，之前工作正常。

本次改动的目标不是接入一个新的 MCP，而是：

- 保留 DSH 原生的 `web_search` 工具；
- 将 DSH 内置搜索工具的后端请求转发到本地 LLM Gateway；
- 由 LLM Gateway 的“搜索中转”统一调度 Tavily、秘塔、百炼、Serper、Brave、SearXNG、自定义 HTTP 等搜索源；
- 不修改 DSH 核心源码；
- 不依赖用户手动添加的搜索 MCP。

当前 LLM Gateway 搜索中转已提供：

```text
POST /v1/search
GET  /v1/search
```

实现位置：

```text
src/LLMGateway.Server/Search/SearchEndpoints.cs
```

## 2. 已确认的 DSH 内置搜索实现

DSH 使用的内置 provider：

```text
@deepseek-ai/dsh-tool-web
@deepseek-ai/dsh-web-search-deepseek
```

其中：

- `dsh-tool-web` 注册模型可见的 `web_search` 工具；
- `dsh-web-search-deepseek` 注册 `ctx.web` 搜索 provider；
- provider 使用 DeepSeek 的 Anthropic-compatible Messages API；
- 搜索不是通过 `ctx.llm` 的普通 Chat Completions 调用完成的。

相关源码位置：

```text
E:\07Code\DeepSeek-Harness-Launcher\.work\dsh-web-host-runtime\node_modules\.pnpm\@deepseek-ai+dsh-web-search_de6c4b60b749b6fc097c4e6a943a6d36\node_modules\@deepseek-ai\dsh-web-search-deepseek\lib\index.js
```

### 2.1 DSH provider 的实际请求格式

provider 会将配置中的 `baseURL` 后面拼接 `/messages`：

```js
const endpoint = `${options.baseURL}/messages`;
```

请求方法：

```http
POST {baseURL}/messages
```

请求头包括：

```http
x-api-key: <api key>
authorization: Bearer <api key>
anthropic-version: 2023-06-01
content-type: application/json
accept: application/json
```

请求体大致为：

```json
{
  "model": "deepseek-v4-flash",
  "max_tokens": 4096,
  "messages": [
    {
      "role": "user",
      "content": [
        {
          "type": "text",
          "text": "Perform a web search for the query: <实际搜索词>"
        }
      ]
    }
  ],
  "tools": [
    {
      "type": "web_search_20250305",
      "name": "web_search",
      "max_uses": 5
    }
  ]
}
```

provider 期待上游返回 Anthropic 风格的原生搜索结果块：

```text
web_search_tool_result
  └─ web_search_result
       ├─ url
       ├─ title
       ├─ page_age
       └─ 对应 text block 中的 citations[].cited_text
```

如果响应中没有 `web_search_tool_result`，provider 会抛出：

```text
DeepSeek returned no web_search_tool_result blocks; the request may not have triggered native web search
```

## 3. 当前错误配置

当前 `C:\Users\WindZero\.dsh\settings.yaml` 中的配置为：

```yaml
web-search-deepseek:
  baseURL: http://127.0.0.1:8317/v1/search
```

DSH provider 因此实际请求：

```text
POST http://127.0.0.1:8317/v1/search/messages
```

但 LLM Gateway 当前实现的端点是：

```text
POST http://127.0.0.1:8317/v1/search
```

两者存在三层不兼容。

### 3.1 URL 路径不兼容

DSH provider：

```text
{baseURL}/messages
```

当前网关：

```text
/v1/search
```

如果直接把 `/v1/search` 填入 `baseURL`，就会多出 `/messages`，变成：

```text
/v1/search/messages
```

### 3.2 请求协议不兼容

DSH 发送 Anthropic Messages + 原生搜索工具协议：

```json
{
  "model": "deepseek-v4-flash",
  "messages": [...],
  "tools": [
    {
      "type": "web_search_20250305",
      "name": "web_search",
      "max_uses": 5
    }
  ]
}
```

网关 `/v1/search` 接收的是统一搜索请求：

```json
{
  "query": "搜索词",
  "maxResults": 5,
  "timeRange": "可选"
}
```

网关代码中对应的解析逻辑是：

```csharp
query = await JsonSerializer.DeserializeAsync<SearchQuery>(...);
```

### 3.3 响应协议不兼容

网关当前返回统一搜索结果结构，例如：

```json
{
  "content": "可选摘要",
  "sources": [
    {
      "url": "https://example.com",
      "title": "标题",
      "snippet": "摘要",
      "publishedAt": "时间"
    }
  ],
  "truncated": false
}
```

而 DSH provider 需要读取 Anthropic 风格的 `web_search_tool_result` blocks。因此即使请求成功，直接返回网关统一格式也无法被 DSH provider 正确解析。

## 4. 测试现象

### 4.1 DSH 内置工具层测试

尝试直接调用 DSH 内置 `web_search` 时，得到：

```text
invalid arguments: "queries" must be an array
```

会话日志中实际记录到的参数为：

```json
{
  "queries": "[\"DeepSeek V4 release news\"]"
}
```

即 `queries` 被作为字符串传递，而不是数组。

这个错误发生在工具参数校验阶段，**尚未进入搜索 provider，也没有请求 LLM Gateway**，因此不能将它当作网关搜索请求失败。

### 4.2 后端在线状态

本地网关根端点可正常访问：

```text
GET http://127.0.0.1:8317/
```

测试返回：

```json
{
  "name": "LLM Gateway",
  "api": "OpenAI Compatible",
  "version": "0.9.4"
}
```

因此当前问题不是网关进程未启动。

## 5. 核心结论

当前问题不是“DSH 官方搜索工具被替换成 MCP 后失效”，也不是“DSH 内置搜索未注册”。

准确的问题是：

```text
DSH 内置 web_search provider 使用 Anthropic Messages 搜索协议；
LLM Gateway 当前 /v1/search 使用自定义统一搜索 HTTP 协议；
仅修改 DSH 的 baseURL 无法完成协议适配。
```

必须增加一个协议适配层，至少完成：

```text
Anthropic Messages 搜索请求
        ↓
解析 query / max_uses / model 等字段
        ↓
调用 SearchExecutionService
        ↓
统一搜索结果
        ↓
转换为 Anthropic web_search_tool_result 响应
```

## 6. 推荐开发方案

### 方案 A：网关增加 DSH 兼容入口（推荐先实现）

在 LLM Gateway 增加：

```text
POST /v1/search/messages
```

或者提供一个独立兼容端点，例如：

```text
POST /v1/search/anthropic/messages
```

然后将 DSH 配置改为对应的 base URL：

```yaml
web-search-deepseek:
  baseURL: http://127.0.0.1:8317/v1/search
```

如果沿用当前 DSH provider 自动拼接 `/messages` 的行为，则网关必须实现：

```text
POST /v1/search/messages
```

该入口负责：

1. 校验请求认证；
2. 读取 Anthropic Messages 请求体；
3. 从 `messages[].content[].text` 中提取：
   
   ```text
   Perform a web search for the query: <query>
   ```
4. 读取 `tools[].max_uses`，映射到搜索执行策略或最大候选数量；
5. 调用已有 `SearchExecutionService.ExecuteSearchAsync(...)`；
6. 将统一搜索结果转换成 Anthropic-compatible JSON；
7. 保持 DSH provider 能识别 `web_search_tool_result`。

注意：如果 baseURL 仍然填 `/v1/search`，则最终路径就是 `/v1/search/messages`，不能只实现 `/v1/search/anthropic/messages`。

### 方案 B：增加兼容 provider 插件

新增一个 DSH provider 插件，直接调用：

```text
POST http://127.0.0.1:8317/v1/search
```

然后将返回结果适配为 DSH `ctx.web` 的标准搜索结果：

```js
{
  content,
  sources,
  truncated
}
```

优点：

- 不需要让网关伪装 Anthropic Messages API；
- 协议边界更清晰；
- 可以直接复用网关统一搜索端点。

缺点：

- 需要额外维护一个 DSH provider 插件；
- 需要处理 DSH provider 配置、凭据和 profile 挂载；
- 仍需遵守“只改插件、不改 DSH 核心”的约束。

### 方案 C：为 DSH provider 增加可配置 endpoint path

如果未来允许通过插件层替换官方 provider，可以让 provider 支持：

```yaml
web-search-deepseek:
  baseURL: http://127.0.0.1:8317
  endpointPath: /v1/search
  protocol: gateway-search-v1
```

但这需要修改 provider 自身，而不是修改 DSH 核心。当前不建议直接手改 `node_modules/@deepseek-ai/*`，除非作为临时验证，并且必须备份和登记补丁。

## 7. `/v1/search/messages` 兼容入口的具体要求

### 7.1 请求兼容

至少支持 DSH 当前 provider 发送的字段：

```json
{
  "model": "deepseek-v4-flash",
  "max_tokens": 4096,
  "messages": [
    {
      "role": "user",
      "content": [
        {
          "type": "text",
          "text": "Perform a web search for the query: <query>"
        }
      ]
    }
  ],
  "tools": [
    {
      "type": "web_search_20250305",
      "name": "web_search",
      "max_uses": 5
    }
  ]
}
```

建议提取 query 时：

- 优先查找最后一个 user message；
- 支持 `content` 为数组和纯字符串两种形式；
- 去除固定前缀 `Perform a web search for the query:`；
- 对 query 做 trim；
- 空 query 返回稳定的 400 错误；
- 不要依赖模型字段 `model` 来决定网关实际搜索源；
- `max_uses` 只作为上游搜索尝试/候选数量提示，不能绕过网关的额度和调度策略。

### 7.2 认证兼容

DSH provider 会发送：

```http
x-api-key: <key>
authorization: Bearer <key>
```

而网关当前 `/v1/search` 使用 Local API Key 鉴权。

兼容入口应复用现有 `GatewayAuthenticator`，并明确约定：

- `x-api-key` 优先还是 Bearer 优先；
- 是否接受两者之一；
- 不允许因为同时存在两个不同值而产生歧义；
- 未认证时返回现有统一 401 结构；
- 不把上游 DeepSeek API Key 直接当作网关 Local API Key，除非配置中明确允许映射。

建议默认规则：

```text
x-api-key 和 Authorization: Bearer 均作为候选 Local API Key；
若两者都存在且不一致，返回 401；
任一匹配 Local API Key 即通过。
```

### 7.3 响应兼容

DSH provider 的 `mapAnthropicResponse()` 会查找：

```json
{
  "content": [
    {
      "type": "web_search_tool_result",
      "content": [
        {
          "type": "web_search_result",
          "url": "https://example.com",
          "title": "标题",
          "page_age": "可选时间"
        }
      ]
    },
    {
      "type": "text",
      "text": "搜索结果摘要或说明",
      "citations": [
        {
          "url": "https://example.com",
          "cited_text": "对应来源摘要"
        }
      ]
    }
  ]
}
```

兼容入口至少应满足：

- HTTP 200；
- JSON body；
- `content` 为数组；
- 至少一个 `type=web_search_tool_result` block；
- block 内的结果为 `type=web_search_result`；
- 每条结果必须有非空 `url`；
- `title`、`page_age` 可选；
- `snippet` 应通过对应 text block 的 `citations[].cited_text` 传递；
- 多条结果按 URL 去重；
- 无搜索结果时仍需决定是返回空 `web_search_tool_result`，还是返回稳定的 provider error，不要返回无法解析的普通 JSON。

### 7.4 错误映射

建议定义稳定错误：

| 场景 | HTTP | error code 建议 |
|---|---:|---|
| Local API Key 缺失/错误 | 401 | `unauthorized` |
| 请求不是合法 JSON | 400 | `invalid_request` |
| 无法提取 query | 400 | `invalid_query` |
| 搜索功能关闭 | 403 | `search_disabled` |
| 没有可用搜索源 | 503 | `no_search_providers` |
| 上游搜索全部失败 | 502 | `search_failed` |
| 超时 | 504 或 502 | `search_timeout` |

如果返回 HTTP 4xx/5xx，DSH provider 会把响应中的：

```json
error.message
message
```

作为错误描述读取，因此建议始终提供清晰的 `message`。

## 8. 需要重点防止的误判

### 8.1 不要把 `queries must be an array` 当成网关错误

这个错误发生在 DSH 工具参数校验阶段，说明调用参数类型不正确，尚未调用 `ctx.web.search()`。

应分开验证：

1. 工具是否能以正确数组参数进入执行函数；
2. provider 是否调用了网关；
3. 网关是否成功调度搜索源；
4. 网关响应是否能被 DSH provider 映射。

### 8.2 不要直接将 `/v1/search` 当作 Anthropic API

当前 `/v1/search` 是网关自定义统一搜索协议，不是：

```text
Anthropic Messages API
```

必须增加 adapter，而不是只改 URL。

### 8.3 不要把 DSH 内置 provider 与用户添加的 MCP 混为一谈

本需求的链路应该是：

```text
DSH 原生 web_search
  → dsh-web-search-deepseek provider
  → LLM Gateway 兼容入口
  → SearchExecutionService
  → 多源搜索 provider
```

不是：

```text
DSH
  → 用户添加的 mcp__metaso / mcp__tavily / mcp__bailian
```

## 9. 推荐验收测试

### 9.1 网关单元测试

新增 `/v1/search/messages` 适配测试，覆盖：

- 标准 Anthropic Messages 请求；
- `content` 数组形式；
- `content` 字符串形式；
- query 前缀提取；
- 空 query；
- `max_uses` 缺失/非法/超界；
- x-api-key 鉴权；
- Bearer 鉴权；
- 两种鉴权头不一致；
- Search.Enabled=false；
- 没有启用的搜索源；
- 上游全部失败；
- 结果 URL 去重；
- 空结果；
- snippet 转 citations；
- 截断标记；
- CancellationToken/超时。

### 9.2 协议快照测试

固定一份 DSH provider 风格请求，验证响应能被现有 `mapAnthropicResponse()` 解析。

至少断言：

```text
resultBlocks.length > 0
sources.length > 0
sources[i].url 非空
sources[i].snippet 可正确恢复
```

### 9.3 独立 DSH 实例测试

按照 DSH 约束，不能动当前运行中的：

```text
http://127.0.0.1:3080
```

应使用：

- 独立 DSH_HOME；
- 独立端口；
- 独立 profile/配置副本；
- 指向测试网关端口；
- 新建测试会话；
- 真实触发一次 DSH 原生 `web_search`；
- 检查网关请求日志；
- 检查 DSH 最终是否获得来源 URL 和摘要。

### 9.4 端到端成功标准

一次 DSH 原生搜索调用应满足：

```text
模型调用 web_search
  → queries 为真正的 string[]
  → DSH web tool execute 被调用
  → dsh-web-search-deepseek 发出 HTTP 请求
  → 网关兼容入口收到 /messages 请求
  → SearchExecutionService 成功执行
  → 网关返回 Anthropic web_search_tool_result
  → DSH 显示摘要和来源 URL
```

## 10. 建议开发顺序

1. 先确认当前网关 `/v1/search` 的实际 JSON 响应结构和鉴权行为；
2. 抽取一个纯函数：Anthropic Messages request → `SearchQuery`；
3. 抽取一个纯函数：统一搜索结果 → Anthropic response；
4. 为两个转换函数添加单元测试；
5. 增加 `/v1/search/messages` 端点；
6. 复用现有 `SearchExecutionService`，不要重复实现搜索调度；
7. 增加鉴权、关闭、无 provider、超时、全失败测试；
8. 使用隔离输出完成编译和测试；
9. 使用独立 DSH_HOME/端口进行真实端到端验证；
10. 验证完成后，再考虑是否需要对 DSH provider 配置做最小调整。

## 11. 最终开发目标

最终希望支持如下配置：

```yaml
web-search-deepseek:
  baseURL: http://127.0.0.1:8317/v1/search
```

且无需添加新的 MCP，即可让 DSH 原生搜索工具通过网关工作：

```text
DSH 内置 web_search
        ↓
http://127.0.0.1:8317/v1/search/messages
        ↓
LLM Gateway 搜索中转
        ↓
已配置的搜索源与调度策略
```

实现时必须保持：

- 不修改 DSH 核心 shipped 包；
- 不终止当前 DSH `127.0.0.1:3080`；
- 不终止当前 LLM Gateway 服务；
- 不将网关 Local API Key 明文写入日志；
- 不绕过现有 Search.Enabled、额度、熔断、调度策略；
- 不将 DSH 内置搜索错误误判为用户添加 MCP 的问题。
