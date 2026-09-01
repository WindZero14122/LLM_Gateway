# LLM Gateway 独立 OAuth 上游实现方案

> 状态：方案设计，尚未开始代码实施
>
> 目标：不依赖 CPA，完全由 LLM Gateway 自己实现 OAuth 登录、凭据管理、Token 刷新和 OAuth 上游调用。
>
> 当前实施策略：先完成通用 OAuth 基础设施与 Codex OAuth；Antigravity（agy）先做独立可行性探针和扩展点，不在第一阶段承诺正式协议适配。

---

## 1. 总体结论

本项目可以独立实现 Codex OAuth 和 Antigravity OAuth，但两者不应被当作普通 API Key Provider 的简单变体。

推荐的目标架构：

```text
客户端
  │  LLM Gateway Local API Key
  ▼
LLM Gateway :8317
  │
  ├── OpenAI-compatible API Key Provider
  │
  ├── Codex OAuth Provider
  │       ├── OAuth Account
  │       ├── Token Refresh
  │       └── Codex Responses Executor
  │
  └── Antigravity OAuth Provider
          ├── Google OAuth Account
          ├── Token Refresh
          ├── Project/Plan Metadata
          └── Cloud Code Protocol Executor
```

核心原则：

1. OAuth Provider 不依赖 CPA 的进程、SDK、配置文件或凭据目录。
2. OAuth Token 不进入普通 Provider 配置快照。
3. OAuth Account 与 Provider/ProviderModel 分离建模。
4. 一个 OAuth Provider 默认明确绑定一个 OAuth Account。
5. 第一阶段不做自动账号轮询、自动 Failover 或跨 Provider 竞争。
6. Codex 优先支持 Responses 原生路径。
7. Antigravity 先验证自有 OAuth Client 与上游授权可行性。
8. 所有 OAuth 适配器必须有清晰的实验性和维护边界。

---

## 2. 范围与非目标

### 2.1 第一阶段目标

第一阶段完成：

- 通用 OAuth 领域模型；
- Codex OAuth 浏览器登录；
- Codex OAuth device-code 备用登录；
- localhost callback；
- PKCE/state 校验；
- DPAPI 加密保存 access token、refresh token、id token；
- Token 自动刷新与 refresh token rotation；
- Codex OAuth 账号状态管理；
- Codex 身份信息读取；
- Codex 模型发现或手工模型配置；
- Codex `/v1/responses` 原生透传；
- Codex SSE 流式转发；
- Codex usage/错误记账；
- OAuth 登录、重新登录、停用、退出登录 UI；
- Mock HTTP 测试与并发刷新测试；
- Antigravity 独立登录/上游探针扩展点。

### 2.2 第一阶段明确不做

- 不依赖或启动 CPA；
- 不读取 CPA `auth-dir`；
- 不读取 agy、Gemini CLI 或其他程序的本地凭据；
- 不从其他二进制中提取 OAuth client secret；
- 不自动注册账号；
- 不绕过验证码、风控、地区限制或设备校验；
- 不自动切换账号；
- 不把 OAuth Provider 加入 Race Pool；
- 不把 Codex 请求强行降级为 Chat Completions；
- 不在第一阶段完成 Antigravity 正式协议转换；
- 不开放公网 OAuth callback；
- 不把 OAuth token 导出给用户或客户端。

---

## 3. 当前项目基础与需要改变的地方

当前项目已经具备：

- Provider → ProviderModel 管理模型；
- Provider BaseUrl；
- Provider API Key DPAPI 保护；
- Direct 模型路由；
- OpenAI-compatible Chat Completions 转发；
- `/v1/responses` 透传；
- SSE；
- Provider timeout；
- usage ledger；
- WinUI 供应商与模型管理界面。

当前限制是凭据接口假定每个 Provider 只有一个静态 API Key：

```csharp
public interface IProviderCredentialResolver
{
    string GetProviderApiKey(string providerId);
}
```

OAuth 需要改成“解析一次请求授权信息”的模型：

```csharp
public interface IProviderAuthorizationService
{
    Task<ProviderAuthorization> ResolveAsync(
        Provider provider,
        CancellationToken cancellationToken);
}
```

授权结果分为：

```csharp
public abstract record ProviderAuthorization;

public sealed record ApiKeyAuthorization(
    string ApiKey) : ProviderAuthorization;

public sealed record OAuthAuthorization(
    string AccountId,
    string AccessToken,
    DateTimeOffset ExpiresAtUtc,
    IReadOnlyDictionary<string, string> Metadata)
    : ProviderAuthorization;
```

AccessToken 只在单次请求的执行范围内使用，不进入：

- GatewayCatalog；
- UI 卡片；
- usage 记录；
- audit 事件；
- 异常文本；
- 详细请求日志。

---

## 4. Provider 类型设计

新增：

```csharp
public enum ProviderKind
{
    OpenAiCompatibleApiKey,
    CodexOAuth,
    AntigravityOAuth
}
```

Provider 的建议结构：

```csharp
public sealed record Provider
{
    public string Id { get; }
    public string Name { get; }
    public ProviderKind Kind { get; }
    public string? BaseUrl { get; }
    public bool IsEnabled { get; }
    public int TestConcurrency { get; }
    public int? TimeoutSeconds { get; }
}
```

含义：

| ProviderKind | BaseUrl | 凭据来源 |
|---|---|---|
| `OpenAiCompatibleApiKey` | 用户填写 | 静态 API Key |
| `CodexOAuth` | 内置默认，可选高级覆盖 | OAuth Account |
| `AntigravityOAuth` | 内置默认，可选高级覆盖 | OAuth Account + Project Metadata |

OAuth Provider 的 `ProtectedApiKey` 不再作为必填字段。

---

## 5. OAuth 领域模型

### 5.1 OAuthProviderKind

```csharp
public enum OAuthProviderKind
{
    Codex,
    Antigravity
}
```

### 5.2 OAuthAccount

```csharp
public sealed record OAuthAccount
{
    public string Id { get; init; }
    public string ProviderId { get; init; }
    public OAuthProviderKind Kind { get; init; }

    public string DisplayName { get; init; }
    public string? Email { get; init; }
    public string? SubjectId { get; init; }

    public bool Enabled { get; init; }
    public OAuthAccountState State { get; init; }

    public DateTimeOffset? ExpiresAtUtc { get; init; }
    public DateTimeOffset? LastRefreshAtUtc { get; init; }
    public DateTimeOffset? LastSuccessAtUtc { get; init; }
    public DateTimeOffset? LastFailureAtUtc { get; init; }

    public string? LastErrorCode { get; init; }
    public DateTimeOffset? CooldownUntilUtc { get; init; }

    public string MetadataJson { get; init; }
}
```

状态：

```csharp
public enum OAuthAccountState
{
    Ready,
    Expiring,
    Refreshing,
    LoginRequired,
    Disabled,
    TemporarilyUnavailable,
    Revoked,
    Invalid
}
```

### 5.3 OAuthCredential

```csharp
public sealed record OAuthCredential
{
    public string AccountId { get; init; }

    public string ProtectedAccessToken { get; init; }
    public string? ProtectedRefreshToken { get; init; }
    public string? ProtectedIdToken { get; init; }

    public string TokenType { get; init; }
    public DateTimeOffset ExpiresAtUtc { get; init; }
    public string? Scope { get; init; }
    public long Revision { get; init; }
}
```

安全要求：

- Access Token、Refresh Token、ID Token 分别 DPAPI 加密；
- refresh token 未在刷新响应中返回时，保留旧值；
- Refresh token rotation 必须原子保存；
- `Revision` 用于并发刷新乐观锁；
- 凭据仓储不得被普通配置快照加载；
- token 结构不得通过 `ToString()` 泄露。

### 5.4 Provider-specific Metadata

Codex 可保存：

```json
{
  "organizationId": "...",
  "workspaceId": "...",
  "planType": "...",
  "authMethod": "browser_pkce",
  "tokenClaimsVersion": 1
}
```

Antigravity 可保存：

```json
{
  "projectId": "...",
  "projectNumber": "...",
  "subscriptionTier": "...",
  "apiEndpointFamily": "cloudcode",
  "accountResourceName": "...",
  "modelCatalogRevision": "...",
  "authMethod": "browser_pkce"
}
```

不得保存：

- access token；
- refresh token；
- authorization code；
- code verifier；
- client secret。

---

## 6. 数据库设计

建议新增迁移：

```text
*_OAuthProviders
```

实际编号以开发时当前迁移序列为准。

### 6.1 providers 扩展

新增字段：

```sql
Kind TEXT NOT NULL DEFAULT 'OpenAiCompatibleApiKey'
SettingsJson TEXT NULL
```

OAuth Provider 不使用静态 Provider API Key，因此 `ProtectedApiKey` 需要允许为空。

由于 SQLite 对修改列约束有限，建议通过“新表复制 + 替换”的迁移方式调整：

```sql
providers
(
    Id              TEXT PRIMARY KEY,
    Name            TEXT NOT NULL,
    Kind            TEXT NOT NULL,
    BaseUrl         TEXT NULL,
    ProtectedApiKey TEXT NULL,
    SettingsJson    TEXT NULL,
    Enabled         INTEGER NOT NULL,
    TestConcurrency INTEGER NOT NULL,
    TimeoutSeconds  INTEGER NULL,
    SortOrder       INTEGER NOT NULL,
    CreatedAtUtc    TEXT NOT NULL,
    UpdatedAtUtc    TEXT NOT NULL
)
```

旧数据全部迁移为：

```text
Kind = OpenAiCompatibleApiKey
```

### 6.2 oauth_accounts

```sql
CREATE TABLE oauth_accounts
(
    Id                  TEXT PRIMARY KEY,
    ProviderId          TEXT NOT NULL,
    Kind                TEXT NOT NULL,
    DisplayName         TEXT NOT NULL,
    Email               TEXT NULL,
    SubjectId           TEXT NULL,
    Enabled             INTEGER NOT NULL,
    State               TEXT NOT NULL,
    ExpiresAtUtc        TEXT NULL,
    LastRefreshAtUtc    TEXT NULL,
    LastSuccessAtUtc    TEXT NULL,
    LastFailureAtUtc    TEXT NULL,
    LastErrorCode       TEXT NULL,
    CooldownUntilUtc    TEXT NULL,
    MetadataJson        TEXT NOT NULL,
    CreatedAtUtc        TEXT NOT NULL,
    UpdatedAtUtc        TEXT NOT NULL,
    FOREIGN KEY (ProviderId) REFERENCES providers(Id) ON DELETE CASCADE
);
```

建议索引：

```sql
CREATE INDEX IX_oauth_accounts_ProviderId_Enabled
ON oauth_accounts(ProviderId, Enabled);

CREATE UNIQUE INDEX IX_oauth_accounts_ProviderId_SubjectId
ON oauth_accounts(ProviderId, SubjectId)
WHERE SubjectId IS NOT NULL;
```

### 6.3 oauth_credentials

```sql
CREATE TABLE oauth_credentials
(
    AccountId            TEXT PRIMARY KEY,
    ProtectedAccessToken TEXT NOT NULL,
    ProtectedRefreshToken TEXT NULL,
    ProtectedIdToken     TEXT NULL,
    TokenType            TEXT NOT NULL,
    Scope                TEXT NULL,
    ExpiresAtUtc         TEXT NOT NULL,
    Revision             INTEGER NOT NULL,
    UpdatedAtUtc         TEXT NOT NULL,
    FOREIGN KEY (AccountId) REFERENCES oauth_accounts(Id) ON DELETE CASCADE
);
```

### 6.4 登录事务

第一版登录事务只放内存，不写数据库：

```csharp
public sealed record OAuthLoginTransaction
{
    public string Id { get; init; }
    public OAuthProviderKind Kind { get; init; }
    public string StateHash { get; init; }
    public string CodeVerifier { get; init; }
    public Uri RedirectUri { get; init; }
    public DateTimeOffset ExpiresAtUtc { get; init; }
}
```

约束：

- 单个 Provider 同时只允许一个登录事务；
- 最长 10 分钟；
- 成功、失败、取消都立即清理；
- 不持久化 authorization code；
- 不持久化 code verifier。

---

## 7. OAuth 通用接口

```csharp
public interface IOAuthProvider
{
    OAuthProviderKind Kind { get; }

    Task<OAuthLoginStartResult> StartLoginAsync(
        OAuthLoginOptions options,
        CancellationToken cancellationToken);

    Task<OAuthLoginResult> CompleteLoginAsync(
        OAuthCallback callback,
        CancellationToken cancellationToken);

    Task<OAuthTokenSet> RefreshAsync(
        OAuthRefreshContext context,
        CancellationToken cancellationToken);

    Task<OAuthIdentity> GetIdentityAsync(
        string accessToken,
        CancellationToken cancellationToken);

    Task<IReadOnlyList<DiscoveredOAuthModel>> DiscoverModelsAsync(
        OAuthAccountContext account,
        CancellationToken cancellationToken);
}
```

登录结果：

```csharp
public sealed record OAuthLoginStartResult(
    string TransactionId,
    Uri AuthorizationUri,
    Uri RedirectUri,
    DateTimeOffset ExpiresAtUtc,
    bool RequiresManualCallback);

public sealed record OAuthLoginResult(
    OAuthIdentity Identity,
    OAuthTokenSet Tokens,
    IReadOnlyDictionary<string, string> Metadata);
```

Token Set：

```csharp
public sealed record OAuthTokenSet(
    string AccessToken,
    string? RefreshToken,
    string? IdToken,
    string TokenType,
    DateTimeOffset ExpiresAtUtc,
    string? Scope);
```

Token Set 必须禁止敏感字符串默认输出。

---

## 8. 登录回调设计

### 8.1 Callback Listener

```csharp
public interface IOAuthCallbackListener : IAsyncDisposable
{
    Uri RedirectUri { get; }

    Task<OAuthCallback> WaitAsync(
        TimeSpan timeout,
        CancellationToken cancellationToken);
}
```

安全要求：

- 只绑定 `127.0.0.1`；
- 不绑定 `0.0.0.0`；
- state 使用常量时间比较；
- code 只能消费一次；
- 超时后关闭 listener；
- callback 结束后立即 Dispose；
- 成功页面不显示 token、code 或 state；
- 不跟随任意外部 redirect。

### 8.2 端口策略

优先使用动态 loopback 端口：

```text
http://127.0.0.1:{dynamic-port}/oauth/callback/{provider}
```

如果上游 OAuth Client 强制固定回调端口，则兼容：

```text
Codex：1455
Antigravity：51121
```

固定 callback listener 只在登录期间启动，不永久挂载在 8317 主 API 上。

### 8.3 PKCE/state

PKCE：

```text
code_verifier = 32～64 bytes cryptographic random
code_challenge = BASE64URL(SHA256(code_verifier))
code_challenge_method = S256
```

State：

```text
state = 32 bytes cryptographic random
```

内存中可以只保存：

```text
SHA256(state)
```

回调时必须拒绝：

- 缺少 state；
- state 不匹配；
- callback 重放；
- transaction 已过期；
- Provider 类型不匹配；
- code 重复使用。

---

## 9. Token 刷新

### 9.1 TokenCoordinator

```csharp
public interface IOAuthTokenCoordinator
{
    Task<OAuthAccessTokenLease> AcquireAsync(
        string accountId,
        CancellationToken cancellationToken);

    Task InvalidateAsync(
        string accountId,
        OAuthInvalidationReason reason,
        CancellationToken cancellationToken);
}
```

刷新规则：

```text
Token 剩余 > 5 分钟：直接使用
Token 剩余 <= 5 分钟：刷新
ExpiresAt 未知：解析 JWT exp；仍未知则按即将过期处理
```

### 9.2 并发刷新锁

同一账号只能有一个刷新请求：

```text
请求 A ─┐
请求 B ─┼─ 发现 token 即将过期
请求 C ─┘
          │
          ▼
      进入账号锁
          │
          ├─ 重新读取数据库
          ├─ 已被其他请求刷新 → 使用新 token
          └─ 仍过期 → 执行一次 refresh
```

### 9.3 Refresh Token Rotation

建议使用版本号乐观锁：

```text
BEGIN
读取 Revision=N
调用 refresh endpoint
得到新 access_token
若返回新 refresh_token 则使用新值，否则保留旧值
UPDATE ... WHERE AccountId=? AND Revision=N
COMMIT
```

更新失败说明其他请求已完成刷新，应重新加载凭据。

### 9.4 401 重试

单个请求最多：

```text
第一次 401
  → 当前 access token 标记失效
  → 强制刷新一次
  → 使用新 token 重试一次
```

禁止：

- 无限刷新；
- 401 后自动换账号；
- 同一请求刷新多次；
- SSE 已开始输出后重试。

---

## 10. Provider Executor 架构

当前 `IUpstreamClient` 适合静态 Bearer API Key，不足以覆盖 OAuth 和协议差异。

建议增加：

```csharp
public interface IProviderExecutor
{
    ProviderKind Kind { get; }

    Task<ProviderExecutionResponse> ExecuteAsync(
        ProviderExecutionRequest request,
        CancellationToken cancellationToken);
}
```

Executor：

```text
OpenAiCompatibleExecutor
CodexOAuthExecutor
AntigravityOAuthExecutor
```

解析器：

```csharp
public interface IProviderExecutorResolver
{
    IProviderExecutor Resolve(ProviderKind kind);
}
```

执行入口：

```text
ChatCompletionProxy
ResponsesEndpoint
ModelTestService
RaceExecutionService
MCP 相关调用
        │
        ▼
ProviderExecutorResolver
        │
        ▼
对应 Provider Executor
```

普通 OpenAI-compatible Provider 继续原始 JSON 透传；只有协议不一致时才进入内部协议 IR。

---

## 11. 内部协议 IR

```csharp
public sealed record GatewayConversationRequest(
    string Model,
    IReadOnlyList<GatewayMessage> Messages,
    IReadOnlyList<GatewayTool> Tools,
    GatewayToolChoice? ToolChoice,
    GatewayReasoningOptions? Reasoning,
    GatewayOutputFormat? OutputFormat,
    bool Stream,
    int? MaxOutputTokens,
    IReadOnlyDictionary<string, JsonElement> Extensions);
```

内容块：

```csharp
public abstract record GatewayContentPart;

public sealed record TextPart(string Text) : GatewayContentPart;
public sealed record ImagePart(string Url, string? MediaType) : GatewayContentPart;
public sealed record ToolCallPart(string Id, string Name, string ArgumentsJson) : GatewayContentPart;
public sealed record ToolResultPart(string CallId, string Content) : GatewayContentPart;
```

使用边界：

```text
普通 OpenAI Provider：raw JSON 透传
Codex Responses：raw Responses 透传
Chat Completions → Codex：转换到 IR，再生成 Responses
Antigravity：转换到 IR，再生成 Cloud Code 请求
```

---

## 12. Codex OAuth Provider

### 12.1 登录方式

支持：

1. 浏览器 PKCE + localhost callback；
2. Device Code Flow 备用路径。

浏览器流程：

```text
WinUI 点击登录
  → 启动 callback listener
  → 生成 state/PKCE
  → 打开 OpenAI 授权页
  → callback 收到 code
  → token exchange
  → 读取身份
  → DPAPI 保存凭据
```

Device Code 流程：

- 显示授权 URL 和用户代码；
- 遵守服务端返回的 polling interval；
- 正确处理 `authorization_pending`、`slow_down`、`expired_token`；
- 支持用户取消；
- 不高频固定轮询。

### 12.2 Codex 上游

公开实现普遍使用类似：

```text
https://chatgpt.com/backend-api/codex/responses
```

而不是普通 API：

```text
https://api.openai.com/v1/responses
```

因此 Codex 必须使用专用 Executor，不能只复用普通 Responses URL 构造逻辑。

### 12.3 Compatibility Profile

```csharp
public sealed record CodexCompatibilityProfile(
    Uri ResponsesEndpoint,
    Uri? CompactEndpoint,
    string UserAgent,
    string Originator,
    int Revision);
```

集中维护：

- Responses endpoint；
- Compact endpoint；
- 必要客户端标识；
- 请求兼容字段；
- 兼容版本号。

不要将这些字段散落在多个业务类中。

### 12.4 Codex Responses

第一版优先支持：

```text
POST /v1/responses
 → Direct Provider 路由
 → 只替换 model
 → 增加 Codex 必要客户端标识头
 → 原样转发 input/tools/reasoning/metadata
 → SSE 原样返回
```

不得无意义删除：

- `input`；
- `tools`；
- `reasoning`；
- `include`；
- `metadata`；
- `previous_response_id`；
- `prompt_cache_key`。

### 12.5 Compact

未来可新增：

```text
POST /v1/responses/compact
```

第一阶段如果尚未实现，应返回稳定错误：

```json
{
  "error": {
    "type": "unsupported_feature",
    "code": "responses_compact_not_enabled"
  }
}
```

不能静默把 Compact 当普通 Responses 处理。

### 12.6 Chat Completions 兼容

第二阶段再实现：

```text
Chat Completions
  → Gateway IR
  → Codex Responses
  → Responses SSE
  → Chat Completion Chunk
```

初步映射：

| Chat Completions | Responses |
|---|---|
| `messages` | `input` |
| system message | `instructions` 或 input message |
| `tools[].function` | Responses function tool |
| `tool_choice` | Responses tool choice |
| `max_tokens` | `max_output_tokens` |
| `reasoning_effort` | `reasoning.effort` |
| `response_format` | `text.format` |

---

## 13. Antigravity OAuth Provider

### 13.1 定位

Antigravity（agy）与 Codex 不是同一种 OAuth Provider。

公开实现常见的 Cloud Code 相关接口包括：

```text
cloudcode-pa.googleapis.com
 daily-cloudcode-pa.googleapis.com
```

以及类似：

```text
/v1internal:fetchAvailableModels
/v1internal:generateContent
/v1internal:streamGenerateContent
/v1internal:countTokens
```

这些接口不是普通公开 Gemini API，稳定性和授权范围需要单独验证。

### 13.2 OAuth Client 策略

不允许：

- 从 agy 二进制提取 OAuth client secret；
- 读取 agy Credential Manager 凭据；
- 把其他项目的 client secret 硬编码进本项目。

可选策略：

#### 方案 A：项目自有 Google OAuth Desktop Client

优点：

- 完全独立；
- 不依赖 agy；
- 凭据边界清晰。

风险：

- 自有 client 获得的 token 未必能访问 Cloud Code 内部接口；
- 敏感 scope 可能需要审核；
- 桌面应用无法真正保密 client secret；
- Google 可能不允许第三方调用该内部服务。

#### 方案 B：用户自带 OAuth Client

UI 提供：

```text
Client ID
Client Secret
```

优点：

- 不把统一 client secret 发布在二进制中；
- 企业用户可以使用自有 GCP 项目。

缺点：

- 配置复杂；
- 普通用户门槛高；
- 仍不保证内部 API 授权。

建议第一阶段只实现探针，不把 Antigravity 作为正式稳定 Provider 发布。

### 13.3 Antigravity 登录与 Bootstrap

```text
生成 PKCE/state
  → Google OAuth 授权
  → localhost:51121 callback
  → oauth2.googleapis.com/token
  → 获取 access/refresh token
  → 读取身份
  → bootstrap project/account
  → fetchAvailableModels
  → 保存 metadata
```

登录成功不代表可以调用模型，还需：

- 确定 Google 账号；
- 确定 project ID；
- 加载 Code Assist 状态；
- 获取订阅/服务层级；
- 获取模型列表；
- 确定可用 endpoint family。

建议接口：

```csharp
public interface IAntigravityAccountBootstrapper
{
    Task<AntigravityAccountMetadata> BootstrapAsync(
        string accessToken,
        string? configuredProjectId,
        CancellationToken cancellationToken);
}
```

不得随机选项目或自动创建项目。

### 13.4 Antigravity 协议转换

目标链路：

```text
OpenAI Chat Completions
  → Gateway IR
  → Cloud Code generateContent
  → OpenAI Chat SSE
```

以及：

```text
OpenAI Responses
  → Gateway IR
  → Cloud Code generateContent
  → OpenAI Responses SSE
```

正式适配前必须先完成最小探针：

1. OAuth token 获取；
2. token refresh；
3. identity；
4. project bootstrap；
5. model discovery；
6. 单轮文本请求；
7. 最小流式请求；
8. 错误与权限边界确认。

如果自有 OAuth Client 无法访问目标服务，或必须依赖提取/伪装其他客户端凭据，则停止正式实现。

---

## 14. 账号路由策略

首版严格采用显式绑定：

```text
一个 OAuth Provider = 一个 OAuth Account
```

Provider Settings：

```json
{
  "oauthAccountId": "oauth-account-xxx"
}
```

多个账号由用户创建多个 Provider：

```text
Codex - 个人账号
Codex - 工作账号
Antigravity - 账号 A
Antigravity - 账号 B
```

首版禁止：

- OAuth 账号自动轮询；
- 额度耗尽自动换账号；
- Codex/Agy 自动 Failover；
- OAuth Provider 加入 Race Pool。

未来如果支持 OAuth 账号池，必须像 Race Pool 一样由用户显式创建和启用。

---

## 15. UI 设计

供应商类型：

```text
添加供应商
├── OpenAI 兼容 API
├── OpenAI Codex OAuth（实验性）
└── Google Antigravity OAuth（实验性）
```

### 15.1 Codex 卡片

```text
OpenAI Codex
状态：已登录
账号：user@example.com
凭据：有效至 21:35
最近刷新：20:42
模型：5 个

[重新登录] [刷新模型] [测试连接] [退出登录]
```

不显示任何 token。

### 15.2 Antigravity 卡片

```text
Google Antigravity
实验性 · 内部接口可能变化

状态：已登录
账号：user@gmail.com
Project：my-project
服务层级：检测到的 tier
模型：8 个

[重新登录] [选择项目] [刷新模型] [测试连接] [退出登录]
```

### 15.3 登录流程

```text
准备登录
  → 浏览器授权
  → 等待回调
  → 验证账号
  → 保存凭据
  → 获取模型
```

取消时必须：

- 取消 callback listener；
- 清理 login transaction；
- 不保存半成品；
- 恢复 UI 可操作状态。

### 15.4 退出登录

1. 如果 Provider 支持 revoke，尝试 revoke；
2. 无论 revoke 是否成功，删除本地 credential；
3. Account 状态改为 `LoginRequired`；
4. 保留 ProviderModel 和 usage 历史；
5. 删除 Provider 时再级联删除账号和凭据。

---

## 16. 错误模型

新增错误码：

```text
oauth_login_required
oauth_token_expired
oauth_refresh_failed
oauth_access_revoked
oauth_account_disabled
oauth_account_cooldown
oauth_project_required
oauth_project_invalid
oauth_scope_insufficient

codex_protocol_incompatible
codex_model_not_available
codex_compact_not_supported

antigravity_bootstrap_failed
antigravity_model_not_available
antigravity_quota_exhausted
antigravity_internal_api_changed
```

错误返回不得包含：

- token endpoint 原始响应；
- access token；
- refresh token；
- authorization code；
- 完整 JWT；
- 敏感账号标识。

---

## 17. 日志与脱敏

新增统一脱敏器：

```csharp
public interface ISensitiveDataRedactor
{
    string Redact(string value);
}
```

至少清理：

```text
Authorization: Bearer ...
access_token
refresh_token
id_token
client_secret
code_verifier
authorization code
JWT
OAuth URL 中的 code/state
```

OAuth Token HTTP Client 不得挂载普通详细正文日志。

Detailed Request Logging 只允许记录下游业务请求，并且必须经过脱敏检查。

---

## 18. 出站网络策略

OAuth 登录、Token 刷新、模型发现、模型调用应使用一致的出站网络策略。

建议：

```csharp
public enum OutboundProxyMode
{
    Direct,
    System,
    Custom
}
```

Provider 设置：

```json
{
  "network": {
    "proxyMode": "Direct",
    "proxyUrl": null,
    "strict": true
  }
}
```

要求：

- refresh 不得绕过模型请求的代理策略；
- `strict=true` 时代理失败必须 fail-closed；
- 不得静默回退直连；
- 代理认证信息使用 DPAPI；
- 日志不得输出代理密码。

---

## 19. DI 注册规划

`GatewayHost.CreateHost()` 增加：

```csharp
services.AddSingleton<IOAuthCredentialRepository, SqliteOAuthCredentialRepository>();
services.AddSingleton<IOAuthTokenCoordinator, OAuthTokenCoordinator>();
services.AddSingleton<IOAuthLoginCoordinator, OAuthLoginCoordinator>();
services.AddSingleton<IOAuthCallbackListenerFactory, OAuthCallbackListenerFactory>();

services.AddSingleton<IOAuthProvider, CodexOAuthProvider>();
services.AddSingleton<IOAuthProvider, AntigravityOAuthProvider>();

services.AddSingleton<IProviderExecutor, OpenAiCompatibleExecutor>();
services.AddSingleton<IProviderExecutor, CodexOAuthExecutor>();
services.AddSingleton<IProviderExecutor, AntigravityOAuthExecutor>();
services.AddSingleton<IProviderExecutorResolver, ProviderExecutorResolver>();
```

分离 HttpClient：

```text
OAuthTokenClient
OAuthIdentityClient
OAuthModelDiscoveryClient
CodexUpstreamClient
AntigravityUpstreamClient
```

Token exchange、SSE 生成、模型发现和普通 API 请求不要共用同一套日志/timeout 策略。

---

## 20. 测试策略

### 20.1 单元测试

覆盖：

- PKCE 生成；
- state 校验；
- callback 重放拒绝；
- 登录事务超时；
- DPAPI 凭据保护；
- refresh token 缺失时保留旧值；
- refresh token rotation；
- 并发刷新只产生一个上游 refresh 请求；
- 401 最多重试一次；
- SSE 开始后不重试；
- token 不进入日志；
- migration 从旧 Provider 正确迁移；
- Provider 删除级联删除 OAuth credential；
- 禁用账号后请求失败；
- Codex Responses 请求保持未知字段；
- SSE event 透传；
- Chat → Responses 转换；
- Responses → Chat 转换；
- Antigravity IR 转换。

### 20.2 Mock HTTP 集成测试

模拟：

```text
Authorization endpoint
Token endpoint
Identity endpoint
Codex Responses endpoint
Google token endpoint
fetchAvailableModels
streamGenerateContent
```

覆盖：

- 正常登录；
- 用户拒绝；
- state 错误；
- code 重放；
- token endpoint 500；
- refresh 401；
- refresh token rotation；
- 上游 429；
- SSE 半途断开；
- SSE 超过 20 MiB；
- 模型消失；
- tool call 参数分片。

### 20.3 真实账号 E2E

真实账号测试：

- 手动触发；
- 不进入普通 CI；
- 使用独立测试账号；
- 使用独立端口和独立数据目录；
- 不触碰运行中的 8317；
- 不上传日志；
- 测试完成后删除测试凭据；
- 不把 token 写入测试快照。

建议环境变量：

```text
LLMGATEWAY_E2E_CODEX=1
LLMGATEWAY_E2E_ANTIGRAVITY=1
```

默认不执行。

---

## 21. 分阶段实施路线

### Phase 1：OAuth 基础设施

预计：4～6 个开发日。

产出：

- ProviderKind；
- OAuthAccount/OAuthCredential；
- 数据库迁移；
- DPAPI 保护；
- PKCE/state；
- callback listener；
- TokenCoordinator；
- 登录 UI 骨架；
- Mock 测试。

此阶段暂不承诺调用真实模型。

### Phase 2：Codex Responses

预计：5～8 个开发日。

产出：

- Codex OAuth 登录；
- Device Code 备用流程；
- Token 刷新；
- 身份读取；
- Codex Executor；
- `/v1/responses` 原生转发；
- SSE；
- usage；
- 模型导入；
- 真实 E2E。

### Phase 3：Codex Chat 兼容

预计：4～7 个开发日。

产出：

- Chat → Responses；
- Responses SSE → Chat Chunk；
- tools；
- reasoning；
- structured output；
- usage；
- 错误转换。

### Phase 4：Antigravity 可行性探针

预计：3～5 个开发日。

必须先验证：

- 自有 OAuth Client 是否可用；
- token refresh；
- project bootstrap；
- model discovery；
- 最小文本调用；
- 最小流式调用；
- 服务条款和账号风险。

如果探针失败，停止正式 Antigravity 开发。

### Phase 5：Antigravity 正式 Provider

预计：8～15 个开发日。

仅在探针通过后进入：

- OAuth UI；
- project 管理；
- 模型发现；
- Chat 转换；
- Responses 转换；
- tools；
- reasoning；
- 多模态；
- SSE；
- quota/cooldown；
- 真实测试。

---

## 22. 发布门槛

Codex 发布前必须满足：

- 登录成功；
- 重启后凭据可解密；
- access token 自动刷新；
- refresh rotation 正确；
- Responses 流式完成；
- 工具调用完成；
- reasoning 完成；
- 客户端取消能关闭上游；
- token 不出现在日志；
- 普通 Provider 无回归；
- 版本号递增；
- 全量 Rebuild；
- 全部测试通过。

Antigravity 额外必须满足：

- 使用自有或用户自有 OAuth Client；
- 不读取 agy/CPA 凭据；
- 能稳定获得模型；
- 明确实验性提示；
- 上游变化有稳定错误；
- 可以一键停用；
- 不自动换账号；
- 不通过切换 endpoint 规避限制。

---

## 23. 最终技术决策

推荐顺序：

```text
通用 OAuth 基础设施
  → Codex Responses 原生路径
  → Codex Chat 兼容层
  → Antigravity 独立技术探针
  → 根据探针结果决定是否正式产品化
```

不建议第一轮同时实现 Codex 和 Antigravity 的完整协议。

Codex 与现有 `/v1/responses` 兼容方向更接近，适合作为第一实现对象。Antigravity 涉及 Cloud Code 内部协议、Project Bootstrap、模型配额和第三方 OAuth Client 授权问题，必须设置明确停止条件。

最终产品边界：

```text
LLM Gateway = OAuth 凭据管理 + 明确路由 + 协议入口
Codex       = 独立 OAuth Provider + Responses Executor
Antigravity = 独立 OAuth Provider + 经过探针验证的协议 Executor
```

---

## 24. 参考资料

- [CLIProxyAPI Codex OAuth 文档](https://help.router-for.me/configuration/provider/codex)
- [CLIProxyAPI Codex OAuth 流程说明](https://router-for-me-cliproxyapi.mintlify.app/oauth/codex)
- [CLIProxyAPI Antigravity OAuth 文档](https://help.router-for.me/configuration/provider/antigravity)
- [CLIProxyAPI 双实例转发 Codex Issue #4848](https://github.com/router-for-me/CLIProxyAPI/issues/4848)
- [Google Gemini Code Assist 设置文档](https://docs.cloud.google.com/gemini/docs/codeassist/set-up-gemini)
- [Google Gemini API OAuth 文档](https://ai.google.dev/gemini-api/docs/oauth)

> 以上资料用于理解公开 OAuth/协议实现，不意味着本项目可以绕过供应商授权边界或服务条款。实际开发必须以真实接口行为、项目自有 OAuth Client 授权结果和当前服务条款为准。
