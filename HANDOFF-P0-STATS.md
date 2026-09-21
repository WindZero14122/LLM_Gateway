# [历史归档] P0 统计闭环 · 开发交接文档

> 本文是 2026-08-10 的历史设计与执行记录，不代表当前实现、测试基线或交付状态。当前状态请以根目录 `HANDOFF.md`、`AGENTS.md`、`README.md` 和源码为准。

更新时间：2026-08-10（**P0 已由 Agent 完成，本页为完成后的记录**）
项目目录：`E:\07Code\LLM gateway`
读者：接手后续任务的 Agent

> ✅ **状态：P0 全部完成**（M1–M6 均已落地并验证）。
> 验证结果摘要：全量 build 0 警告 0 错误（MSIX 打包除外，见下）；29/29 测试通过；Server 冒烟通过（migration 2 生效、usage 端点认证与错误路径正确）。
> 注意事项：
> - 当前沙箱环境 `WinAppSdkGenerateAppxPackageRecipe`（MSIX 打包）因 MrmSupportLibrary 定位失败不可用；App 的 C#/XAML 编译 0 警告 0 错误，正常桌面环境构建无需 `-p:EnableMsixTooling=false`。
> - 未做真实上游联调与「POST 成功 → summary 可见」的完整冒烟（需要真实/受控上游 + DPAPI Key）。
> - 第 2、5 节为本任务执行前的设计契约，现实现已按此落地；第 5 节任务清单为执行时依据。

## 0. 阅读顺序（必读）

1. 本文档（P0 目标、契约、任务清单）。
2. `HANDOFF.md`（产品约束、工程结构、已验证基线：Build 0 警告 0 错误 / Tests 15 通过）。
3. 下面列出的关键文件（改动前后各读一遍）。

## 1. P0 目标（来自 HANDOFF.md 推荐下一步）

1. 在 `GatewayDbContext` 添加逻辑请求表与上游 attempt 表，并添加第二个 migration。
2. 把 `InMemoryUsageLedger` 替换成或镜像到 SQLite Ledger。
3. 请求结束时保存价格快照和 `CalculatedCost`；无价格必须为 `null`。
4. 改造 `RaceExecutionService`：每个成功、失败、取消的候选都写 attempt，只有最终赢者 `IsWinner=true`。
5. 增加按日期、Provider、ProviderModel、ExposedModel 聚合查询，再接 App 的统计页。

统计行至少应有（文档字段清单，已全部纳入下述 schema）：
`RequestId / StartedAt / PublicModelId / Streaming / FinalStatus / ProviderId / ProviderModelId / UpstreamModelId / Winner / Cancelled / InputTokens / CachedReadTokens / CacheWriteTokens / OutputTokens / ReasoningTokens / TTFT / Duration / StatusCode / 四维价格快照 / CalculatedCost / Currency / CostSource`。

## 2. 历史进度快照（仅供追溯；项目当前已纳入 Git）

已完成（已写入，未验证）：

- 新建 `src\LLMGateway.Core\Usage\UsageLedger.cs`（namespace `LLMGateway.Core.Usage`）：
  - 迁移原 `LLMGateway.Server.Usage` 的全部类型（`UsageTokens` / `UsageAttempt` / `UsageRecord` / `UsageSummary` / `OpenAiUsageParser`），行为保持。
  - `UsageAttempt` 末尾追加 `UsagePriceSnapshot? PriceSnapshot = null, string? CostSource = null`。
  - `UsageRecord` 末尾追加 `LogicalRequestStatus FinalStatus = LogicalRequestStatus.Succeeded`。
  - 新增 `UsagePriceSnapshot` / `UsageCost` / `UsageGroupBy` / `UsageGroup`。
  - `IUsageLedger` 已异步化（`RecordAsync` / `GetSummaryAsync` / `GetGroupsAsync` / `GetRecentAsync`）。
  - `InMemoryUsageLedger` 保留并实现异步接口（上限 10000，`GetRecent` 最新在前），聚合委托给 `UsageAggregator`。
  - 新增 `UsageAggregator`（纯函数 Summarize / Group）与 `CostCalculator`（价格计算，规则见第 4 节）。
- 删除 `src\LLMGateway.Server\Usage\UsageLedger.cs`（类型已迁入 Core）。
- 重写 `src\LLMGateway.Core\Provider.cs`：新增 `ProviderModelPricing` record（含 `static None`）；`ProviderModel` 增加 `ProviderModelPricing? Pricing`，两个构造器末尾追加可选参数 `pricing = null`。
- 重写 `src\LLMGateway.Infrastructure\Persistence\GatewayDbContext.cs`：`ProviderModelRow` 增加 `PricingJson`；新增 `LogicalRequestRow` / `UpstreamAttemptRow` 与 DbSet，映射、索引、级联删除见第 3 节。
- 新建 `src\LLMGateway.Infrastructure\Persistence\Migrations\202608100002_UsageLedgerSchema.cs`（手写 migration，带 Down）。

**重要中间态：Server 与 tests 目前编译失败（预期）**——旧 `LLMGateway.Server.Usage` 命名空间和同步接口已不存在，`ChatCompletionProxy.cs`（`using LLMGateway.Server.Usage;` + 同步 `Record` 调用）与 `UsageLedgerTests.cs`（同步调用）都需按第 5 节任务适配。这是 P0 的既定步骤，不是错误。

未开始：`GatewayConfigurationJson` 价格序列化、`SqliteGatewayConfigurationRepository` PricingJson、`SqliteUsageLedger`、Server 适配（proxy/race/runtime/program/endpoints）、tests、App 统计页、全量验证。

## 3. 数据库契约（已写入 GatewayDbContext.cs 与 migration 202608100002）

`provider_models` 增加列：

```text
PricingJson  TEXT maxLength 8192 nullable
```

`logical_requests`（逻辑请求表）：

```text
Id                    TEXT maxLength 128 PK            -- RequestId
StartedAtUtc          TEXT NOT NULL                    -- 索引
PublicModelId         TEXT maxLength 256 NOT NULL      -- 索引
IsStreaming           INTEGER NOT NULL
FinalStatus           TEXT maxLength 32 NOT NULL       -- LogicalRequestStatus 枚举名
FinalStatusCode       INTEGER NOT NULL
DurationMilliseconds  INTEGER NOT NULL
CreatedAtUtc          TEXT NOT NULL
```

`upstream_attempts`（上游 attempt 表）：

```text
Id                                        TEXT maxLength 128 PK
LogicalRequestId                          TEXT maxLength 128 NOT NULL -- FK→logical_requests(Id) CASCADE，索引
ProviderId                                TEXT maxLength 128 NOT NULL  -- 索引
ProviderModelId                           TEXT maxLength 128 NOT NULL  -- 索引
UpstreamModelId                           TEXT maxLength 256 NOT NULL
Status                                    TEXT maxLength 32 NOT NULL   -- UpstreamAttemptStatus 枚举名
AttemptNumber                             INTEGER NOT NULL
StatusCode                                INTEGER NOT NULL             -- 无 HTTP 响应用 0
IsWinner                                  INTEGER NOT NULL
WasCancelled                              INTEGER NOT NULL
InputTokens / CachedReadTokens / CacheWriteTokens / OutputTokens / ReasoningTokens / TotalTokens
                                          INTEGER nullable
TimeToFirstMeaningfulOutputMilliseconds   INTEGER nullable
DurationMilliseconds                      INTEGER NOT NULL
InputPricePerMillionTokens / CachedReadPricePerMillionTokens / CacheWritePricePerMillionTokens / OutputPricePerMillionTokens
                                          TEXT nullable (decimal)
Currency                                  TEXT maxLength 16 nullable
CalculatedCost                            TEXT nullable (decimal)
CostSource                                TEXT maxLength 32 nullable
```

规则：只存元数据，**禁止存 Prompt/Response 正文**；未知 Token / Cost 存 `NULL` 不是 0。

## 4. 领域契约（已写入 Core/Usage/UsageLedger.cs）

- `UsageAggregator.Summarize(records, from, providerId, providerModelId)`：语义与原 `InMemoryUsageLedger.GetSummary` 完全一致——from 过滤 `StartedAt`；providerId/providerModelId 按 attempt 过滤，相关请求 = 含匹配 attempt 的请求；ttft 只算非 null；duration 只算 `>= 0`；`SumOrUnknown`（空集合或任一 null → null）。
- `UsageAggregator.Group(records, groupBy, ...)`：先按同上规则过滤，再分组；`Day` → `StartedAt.UtcDateTime.ToString("yyyy-MM-dd", InvariantCulture)`；`Provider` → 赢家 attempt 的 ProviderId（无赢家取第一个 attempt）；`ProviderModel` → 同理；`ExposedModel` → `PublicModelId`；组内不重复过滤；按 Key Ordinal 排序。
- `CostCalculator.Calculate(tokens, pricing)`：pricing null → null；四个价格全 null → null；任一“价格非 null 但对应 token 为 null” → 整体 null（不低估）；否则 `Σ((token??0) * price / 1_000_000m)` 只累加价格非 null 维度，`decimal.Round(..., 6, AwayFromZero)`；`Currency` 取配置；`CostSource = "configured"`。
- `IUsageLedger` 接口（下一步的 SQLite 实现必须实现）：

```csharp
Task RecordAsync(UsageRecord record, CancellationToken cancellationToken = default);
Task<UsageSummary> GetSummaryAsync(DateTimeOffset? from = null, string? providerId = null, string? providerModelId = null, CancellationToken cancellationToken = default);
Task<IReadOnlyList<UsageGroup>> GetGroupsAsync(UsageGroupBy groupBy, DateTimeOffset? from = null, string? providerId = null, string? providerModelId = null, CancellationToken cancellationToken = default);
Task<IReadOnlyList<UsageRecord>> GetRecentAsync(int maximum = 100, CancellationToken cancellationToken = default);
```

- `ProviderModelPricing`（Core/Provider.cs）：`(decimal? InputPerMillionTokens, decimal? CachedReadPerMillionTokens, decimal? CacheWritePerMillionTokens, decimal? OutputPerMillionTokens, string? Currency)` + `static None`。
- attempt 行 `Status` 派生规则（领域 `UsageAttempt` 没有状态字段）：`WasCancelled` → `"Cancelled"`；`IsWinner` → `"Succeeded"`；否则 → `"Failed"`。反解析时按同样规则即可无损。

## 5. 剩余任务清单（按依赖顺序，做完一个验证一个）

### M1 · Infrastructure：价格序列化与配置仓储（文件：`GatewayConfigurationJson.cs`、`SqliteGatewayConfigurationRepository.cs`）
- `GatewayConfigurationJson` 增加：`string? SerializePricing(ProviderModelPricing? pricing)`（null→null）、`ProviderModelPricing? DeserializePricing(string? json)`（null/空白→null）；私有 `record PersistedPricing(decimal? InputPerMillionTokens, decimal? CachedReadPerMillionTokens, decimal? CacheWritePerMillionTokens, decimal? OutputPerMillionTokens, string? Currency)`；camelCase；坏 JSON 抛 `InvalidDataException`（风格同现有 Capabilities/Race 方法）。
- `StoredProviderModel` record 末尾追加 `string? PricingJson = null`（默认值保证现有调用不变）；`UpsertAsync` 写 `row.PricingJson`；`ToStored` 回传。

### M2 · Infrastructure：SQLite 账本（新建 `src\LLMGateway.Infrastructure\Persistence\SqliteUsageLedger.cs`）
- `public sealed class SqliteUsageLedger : IUsageLedger`，构造 `(IDataDirectoryProvider dataDirectories)`，用 `dataDirectories.GetFilePath("gateway.db")` 构建 `DbContextOptions`（与 `SqliteGatewayConfigurationRepository` 相同）。**不要调用 MigrateAsync**（migration 由配置仓储 `InitializeAsync` 负责，App 保存前与 Server 启动时都会执行）。
- `RecordAsync`：幂等——按 `RequestId` 查 `LogicalRequestRow`，无则建（`CreatedAtUtc=UtcNow`）有则更新；`ExecuteDeleteAsync` 旧 attempts 后插入全部 attempt 行（价格快照映射四列 + Currency；`CalculatedCost = EstimatedCost`；`CostSource` 原样）；`SaveChangesAsync`。
- `GetSummaryAsync` / `GetGroupsAsync`：AsNoTracking 读行（from 过滤 `StartedAtUtc >= from`），按 LogicalRequestId 组装回 `UsageRecord`，委托 `UsageAggregator`。
- `GetRecentAsync(maximum)`：`<1 或 >10000` 抛 `ArgumentOutOfRangeException`；`OrderByDescending(StartedAtUtc).Take(maximum)`，最新在前。

### M3 · Server：请求路径记录（文件：`ChatCompletionProxy.cs`、`RaceExecutionService.cs`、`GatewayRuntimeConfiguration.cs`、`Program.cs`、`UsageEndpoints.cs`、`OpenAiGatewayEndpoints.cs`）
- `ChatCompletionProxy.cs`：`using LLMGateway.Core.Usage;`；成功路径 `await _usageLedger.RecordAsync(...)`，`UsageAttempt` 增加 `EstimatedCost`（`CostCalculator.Calculate(usage.Tokens, providerModel.Pricing)` 算一次复用）、`PriceSnapshot`、`CostSource`，`UsageRecord` 加 `FinalStatus: LogicalRequestStatus.Succeeded`；失败/取消路径（`RecordUnsuccessfulAttempt`）加 `FinalStatus: wasCancelled ? Cancelled : Failed`，Pricing 通过方法级 `ProviderModel? routedProviderModel` 变量（在 try 内 Resolve 后赋值）取到 catch 使用；新增私有 `static UsagePriceSnapshot? ToPriceSnapshot(ProviderModelPricing?)`。
- `RaceExecutionService.cs`（重点）：注入 `IUsageLedger`；`ForwardAsync` 开头记 `startedAt`；`CandidateSession` 增加 outcome 容器（StatusCode=0 默认、WasCancelled、Tokens=Unknown、TTFT、Duration）；`RunToFirstMeaningfulOutputAsync` 各分支填充（非 2xx → StatusCode=上游状态；非流式有意义 → 200 + `OpenAiUsageParser.Parse(body)` + TTFT；流式 buffered 阶段记第一个有意义事件的 TTFT 并合并 usage）；`OperationCanceledException` → `WasCancelled=true`；finally 统一填 Duration；`CopyWinningStreamAsync` 改为实例方法，转发每个事件时解析 usage 更新赢家 outcome（参考原 `ChatCompletionProxy` 的 `HasUsage` 逻辑），转发完成后在调用处填赢家 Duration；`ForwardAsync` finally 后组装并 `await RecordAsync`（**必须 try/catch**，记录失败只写 audit，不能破坏响应）：FinalStatus = winner 有→Succeeded、`RequestAborted`→Cancelled、否则 Failed；FinalStatusCode = 200 / 499 / 502；attempt 的 IsWinner 只在 `ReferenceEquals` 赢家时为 true；`EstimatedCost`/`PriceSnapshot`/`CostSource` 用各候选 `RaceCandidate.ProviderModel.Pricing` 计算。现有行为（赢家判定、取消输家、错误响应、审计）不变。
- `GatewayRuntimeConfiguration.cs`：`ReloadAsync` 构造 `ProviderModel` 时传 `pricing: GatewayConfigurationJson.DeserializePricing(stored.PricingJson)`。
- `Program.cs`：`IUsageLedger` 注册改为 `SqliteUsageLedger`；`app.MapUsageEndpoints();`。
- `UsageEndpoints.cs`（新建）：`MapGroup("/v1/usage")` 下 `GET /summary`（from/providerId/providerModelId）与 `GET /groups`（groupBy ∈ day|provider|providerModel|exposedModel，忽略大小写；非法 400 `invalid_group_by`；from 解析失败 400 `invalid_from`）；响应 camelCase：summary 直接返回 `UsageSummary`，groups 返回 `{ groups: [ { key, ...summary } ] }`；**认证必须与 /v1 一致**（Bearer Local API Key）——把 `OpenAiGatewayEndpoints.TryAuthenticateAsync` 提取为可复用静态方法（如 `internal static class GatewayEndpointAuthentication`），两处共用，行为不变。

### M4 · Tests（文件：`UsageLedgerTests.cs`、`RaceExecutionServiceTests.cs`，可新增 `CostCalculatorTests.cs`、`SqliteUsageLedgerTests.cs`）
- `UsageLedgerTests`：改为 `await ledger.RecordAsync(...)` / `await ledger.GetSummaryAsync(...)`；保留原两条断言语义。
- 新增 `CostCalculatorTests`：全价格+全 token → 正确金额；无价格 → null；有价格但对应 token 未知 → null；Currency/CostSource 传播。
- 新增 `SqliteUsageLedgerTests`：临时目录（复用 `SqliteGatewayConfigurationRepositoryTests` 模式：`LocalAppDataDirectoryProvider("GatewayData", root)`、`SqliteConnection.ClearAllPools()`、`IDisposable` 清理）；`InitializeAsync` 后记录 → 重新 new 实例读回（持久化）；未知 token 保持 null；幂等重记同 RequestId；按日/Provider/ProviderModel/ExposedModel 分组；migration 2 生效（旧表仍可读写）。
- `RaceExecutionServiceTests`：构造器新增 `IUsageLedger` 参数（用 `InMemoryUsageLedger` 实例）；新增断言：赢家 attempt `IsWinner=true`、输家 `WasCancelled=true`、全部失败时 `FinalStatus=Failed`；现有 3 条测试语义不变。

### M5 · App 统计页（文件：`src\LLMGateway.App\MainPage.xaml`、`MainPage.xaml.cs`）
- App 与 Server 共享同一 `gateway.db`，**统计页直接实例化 `SqliteUsageLedger` 读本地库**（`new SqliteUsageLedger(_dataDirectories)`），不要走 HTTP（App 没有 Local Key 明文）。
- 在现有单页布局底部增加“使用统计”区块：总请求 / 成功请求 / Attempt / Input/Output Token 汇总 / 估算成本（未知显示“未知”，不要显示 0）；最近 7 天按日分组列表；`Page_Loaded` 时加载 + 刷新按钮。
- 数字格式化：token 用 `N0`；成本 `F6` 或“未知”；金额为空一律不显示 0。

### M6 · 验证与文档
```powershell
cd 'E:\07Code\LLM gateway'
dotnet build LLMGateway.slnx --no-restore
dotnet test .\tests\LLMGateway.Tests\LLMGateway.Tests.csproj --no-build --no-restore
```
- 全部 build 0 警告 0 错误；全部测试通过（原 15 条 + 新增）。
- 手动冒烟（可选）：启动 Server，`POST /v1/chat/completions` 一次成功后 `GET /v1/usage/summary` 应看到记录；未知价格时 `estimatedCost` 为 null。
- 更新 `HANDOFF.md`（或新增段落）：P0 已完成清单、新 API、新表、测试数、未验证部分（真实上游联调仍未做）。

## 6. 不可违反的约束（继承自 HANDOFF.md，P0 相关重点）

1. 禁止存明文 Provider Key；Local Key 只存 SHA-256 哈希。
2. 禁止持久化 Prompt/Response/原始请求响应体；统计只允许元数据白名单。
3. 未知 Token / Cost 必须为 `null`，不能伪造为 `0`。
4. 不做自动路由、不做 Round Robin、不做静默 Failover；Race 赢者锁定后不切换。
5. 每个数据库扩展都要加 migration，不要回退到 `EnsureCreated`。
6. 项目无 Git：不要依赖提交历史/回滚；改动前先备份关键文件到临时目录（可选）。
7. 交付报告必须列出：修改文件、已验证行为、仍未验证部分；不得把“编译通过”说成“运行验证”。

## 7. 常见坑

- 新增 NuGet 包后要完整 restore；本机 `dotnet build --no-restore` 依赖现有 obj 缓存。
- SQLite 测试删除临时目录前必须 `SqliteConnection.ClearAllPools()`。
- 不要为每请求新建 `HttpClient`；用现有 `IHttpClientFactory` 注册的 `IUpstreamClient`。
- 直连流统计规范化 SSE 行格式；若未来改 raw tee，仍需安全 usage/TTFT 方案，不能无上限缓存正文。
- `Status` 派生列反解析：读回时按 `IsWinner/WasCancelled` 推导，不要依赖字符串（保持领域类型简洁）。
- `CostCalculator` 若被多个调用点使用，每次调用重新算，不要假设结果被缓存。
