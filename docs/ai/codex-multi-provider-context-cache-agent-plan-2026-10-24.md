# Codex 多供应商切换与缓存恢复：Agent 实施方案

日期：2026-10-24。阶段：Agent 方案设计。本文规定后续施工，不表示业务代码已经修改或真实缓存已经达标。

## 1. 目标与施工基线

开启跨模型上下文兼容后，同一 Codex 会话可以在第一方、第三方直连与竞争池之间往返；保留可移植历史、工具调用及结果，严格隔离来源专属状态。切换后第一请求允许冷启动，第二、第三请求应恢复目标路径不切换时的正常缓存水平。沿用 AGENTS.md 的设计指标，并用下述可重复验收定义落实。

当前主目录为 `E:\07Code\LLM gateway`，分支 `codex/sidebar-files`，HEAD `25cad13`，有大量既有未提交修改，包括 ResponsesEndpoint、版本文件和测试。不能将其当作干净施工基线，也不能整体暂存。

后续执行使用已存在的 0.59.2 修复提交 `822d179591147de1254e7f921e4abb4d7c4a2713`（本地分支和 origin 的 `codex/commandcode-deepseek-invalid-request`），创建独立托管 worktree 与 `codex/multi-provider-context-cache` 分支。先验证提交存在和分支状态，再创建；已有同任务 worktree 则复用。不要切换或清理当前脏目录。

当前 AGENTS.md 的“多供应商会话切换设计指标”尚在主目录未提交修改中。仅将该小节精确带入施工 worktree；不要整份覆盖 AGENTS.md。其他既有 UI、标题标记、上下文窗口档位及子代理设置修改均不属于本任务。

本方案涉及跨模块上下文状态和兼容行为，完成后按项目规则发布 `0.60.0 / 0.60.0.0`。若执行开始时基线已有更高版本，以实际基线按 minor 规则递增，不能降版本。设计阶段不更新版本、不提交、不推送、不安装。

## 2. 已核实的调用链与问题

### 2.1 直连

`ResponsesEndpoint` 完成认证、模型路由和实际 OAuth 账号选择后，按 provider、provider model、upstream model、BaseUrl、protocol、OAuth account 生成 route key。兼容开启使用 `ResponsesReplayStores.Portable`；关闭使用 `DirectLegacy`。

`PreparePortableRequest` 生成不含 opaque reasoning 的 `PortableRequestJson`，并生成本次发送的 `UpstreamRequestJson`。后者可在同来源 route 恢复验证过的 native state。第三方 Chat 请求经 `ResponsesChatCompletionsAdapter` 和 `OpenAiProtocolAdapter` 转换；CommandCode Responses 发送前再由 `CommandCodeRequestPolicy` 清洗。成功终结交付后保存 replay，不能等上游 EOF 才保存。

已确认：

- `ResponsesConversationReplayStore.IsDroppableReplayItem` 缺少 `tool_search_call` / `tool_search_output`。发送层虽已接受这些历史，portable prepare/store 仍可能先失败。
- `PrepareNativeFullInput` 遇到通用 droppable 类型直接返回 null。简单扩充同一白名单可能让第一方请求退回 portable 重建，并丢失本来可验证的原生 reasoning；必须区分“不可移植”与“第一方发送也不支持”。
- `OpenAiCompatibleUpstreamClient.SendAsync` 的 retry 前置资格使用 Contains，而 `CommandCodeRequestPolicy` 使用精确别名。裸 `deepseek-v4.1-flash` 可能被清洗却不重试，lookalike 资格也不一致。

### 2.2 竞争池

`RaceResponsesRelay` 以 `race:<PublicModelId>` 作为逻辑 replay route，将 portable Responses 转为 Chat，再调用 `RaceExecutionService`。后者逐候选经 `RaceCandidateTransport -> ChatCompletionProxy.ForwardCandidateAsync` 走实际 provider adapter。客户端稳定身份通过 `CodexSessionAffinity` 与合成 `session_id` header 传递。

winner 的语义输出才进入逻辑会话快照。候选 Responses opaque state 目前不经过 Chat 中间态回放；这属于已知实现边界，不能据此断言已发生缓存回归。必须采集实际候选的连续请求与 usage。

**修正此前审查推断：没有 winner 亲和本身不是 bug。** 不新增上一轮 winner 优先、固定 winner、延迟其他候选或额外预热请求；这些会改变竞速与成本。保证各候选获得稳定且正确的请求，再按实际候选评估命中。

### 2.3 推理状态、工具和 usage

- `DeepSeekReasoningCache` 只按 providerId + callId 缓存。不同模型、不同认证主体或会话出现相同 call ID 时可能读错；直连和竞争池共用这个缓存。
- `ResponsesChatCompletionsAdapter` 的 Chat 上游发送路径没有复用 `ChatCompletionProxy` 的 DeepSeek thinking replay，需要接入相同的 scope 与补全/捕获逻辑，避免只修 `/chat/completions` 而漏掉 Codex `/responses`。
- `ResponsesToolNameMap.NextAlias` 依据注册数量产生 `gateway_tool_N`，工具新增/删除及历史回放的注册顺序可能让旧调用对应的别名漂移。应稳定工具身份到别名的映射；不要重排调用方工具列表。
- `OpenAiProtocolAdapter.ConvertChatUsage/ConvertUsage`、`ChatCompletionsResponsesStreamAdapter.ConvertUsage`、Anthropic 的 OpenAI usage 输出以及 race buffered usage 会丢部分 cache write / reasoning 信息。
- `ResponsesChatCompletionStreamAdapter.Finish` 捕获 Tokens 后只输出 finish 和 DONE，没有输出 usage-only chunk；候选经过它时可能无法将 usage 传给外层 Responses relay。
- `ModelTestService.TestCacheAsync` 只发两次请求，只读一种缓存字段，而且第二次为零也返回 Passed；不能作为本指标的验收器。

## 3. 不可更改的技术决策

1. 继续使用现有 bounded/TTL replay store；不新增数据库、对外 API、IPC、UI 或全局自动缓存设置，不持久化用户正文。
2. portable 语义历史与 source-only native sidecar 保持分离。真实函数调用、参数、结果和可见回答不得当作本地控制项丢弃。
3. `previous_response_id` 只在实际来源 route 验证通过时直送；跨 route 用完整可移植历史重建。合法 native 链的 token 前缀应按服务器展开后的上下文评估，不能直接将 delta HTTP JSON 与完整请求做字节前缀比较。
4. 不为了提高命中率重写旧回答、补造推理、重新摘要、排序消息/工具，或把来源 opaque 数据发送到其他模型。
5. 不要求不同供应商共享缓存。保留显式 cache key；不在其上拼随机 ID、request ID 或 winner ID。现有 stable session 优先级和一次执行内 retry/refresh 的复用行为保持。
6. 无 session/thread/cache key 且无可信连续链时，不猜测跨轮会话。请求仍可执行，缓存恢复验收为 Inconclusive；不要用正文猜一个全局会话。
7. 缓存恢复是有上游支持、有效缓存窗口、可缓存长度和正向基线前提的 SLO。网关必须证明不引入前缀漂移；不能承诺外部服务每一请求必命中。

官方依据：[OpenAI Prompt caching](https://developers.openai.com/api/docs/guides/prompt-caching)。本次实际读取确认：缓存复用依赖稳定前缀、有效缓存条目与路由；维持会话或提供 cache key 都不保证命中。文档对不同模型的 breakpoint、最小长度和路由规则有差异，测试不能以固定字符数代替 token 可缓存条件。此资料不证明 CommandCode、DeepSeek 或 Gemini 的实际缓存能力。

## 4. 施工模块

### A. 统一工具搜索历史分类，保护第一方原生请求

新增 `src/LLMGateway.Core/ResponsesReplayItemPolicy.cs`，只提供类型分类，不执行 JSON 改写：

```csharp
public static class ResponsesReplayItemPolicy
{
    public static bool IsToolSearchItem(string? type);
}
```

精确识别 `tool_search_call`、`tool_search_output`，保持现有分类的大小写兼容行为。不把 reasoning、web search、shell 等全部类型合并成“一律删除”的策略。

修改：

- `ResponsesConversationReplayStore.AppendConversationInput`、`AppendResponseSemanticOutput`：portable 语义构建忽略两类工具搜索元数据，同时保留其后真实调用/结果与可见消息；input/output 和 streaming output_item.done 均覆盖。
- `IsDroppableReplayItem` 使用共享分类，但 `PrepareNativeFullInput` 单独处理第一方可发送的工具搜索项：不因其出现而整体降级为 portable；继续验证 reasoning 来源、身份及内容。未知类型仍按原行为明确拒绝。
- `CommandCodeRequestPolicy.NormalizeResponsesRequest`、`OpenAiProtocolAdapter.IsDroppableReplayItem` 复用同一工具搜索分类。
- 同来源第一方 native 请求中的工具搜索项可以保留；CommandCode/Chat portable 副本中删除。所有清洗只作用于本次副本，不能反写源请求或第一方 native 副本。

保留 opaque compaction 不可移植时的明确错误，不能用删除摘要来让请求勉强成功。instructions/additional_tools 保持本次请求有效，不继承到下一轮快照。

### B. 统一 CommandCode 模型匹配

将 `CommandCodeRequestPolicy.IsDeepSeekV41Flash` 开放为可复用的 public 静态纯函数，删除 client 中的 Contains。`SendAsync` 用同一函数判断 transient-400 前置资格。

继续限定 CommandCode 身份、AllowRetry、HTTP 400、空 code、精确 trace 正则及有限错误正文。保留 4 次重试、1/2/4/8 秒、取消及 attempt 记账。保留 reasoning.effort；只在现有目标模型/供应商范围清除 summary。补裸别名、大小写、前后空白、lookalike、422、描述性400、禁用重试及取消测试。

### C. 推理状态按实际路由、认证分区与会话隔离

新增仅供进程内调用的类型与工厂 `ReasoningReplayScope.cs`。scope 类型须为 public，供现有 public `DeepSeekReasoningCache` 方法接收；不将其暴露为 HTTP 数据契约：

```csharp
public sealed record ReasoningReplayScope(
    string RouteKey, string AuthenticationPartition, string SessionKey);
```

将 descriptor 构造提取到 `UpstreamRouteIdentity.cs`，提供 `Create(Provider provider, ProviderModel model, string effectiveUpstreamModelId, UpstreamProtocol protocol, string? oauthAccountId)`，由直连和候选共用。descriptor v1 固定使用当前 ResponsesEndpoint 中同序的 `ProviderId`、`ProviderKind`、`ProviderModelId`、`UpstreamModelId`、`BaseUrl`、`Protocol`、`OAuthAccountId` 属性，保持现有 JsonSerializer 选项、UTF-8 与 SHA256/Convert.ToHexString 算法；版本标记仅作为代码契约，不插入已有 hash 输入。不能以池的 public ID 替代实际候选 route。

`AuthenticationPartition` 使用成功认证的本地 key/客户端身份对应的不可逆分区，不保存原始 Authorization；与现有 replay 分区规则一致。在 Core 的 `CodexSessionAffinity` 新增 `ResolveConversation`，读取现有 session/thread/conversation 类标识但不回退到 `prompt_cache_key`；原有 `Resolve` 继续复用这个方法并保留 cache key 回退，用于原有传输亲和性，不能改变原优先级。`SessionKey` 仅对 `ResolveConversation` 结果散列。cache key 可能被同一主体的多个会话共用，不是 reasoning provenance；不将它加入 reasoning key，也不因它变化拆分真实同一会话。没有可信稳定会话身份时，scope 创建返回 null；不读写跨请求的推理缓存，保留既有协议允许的缺失回退。新增“相同认证主体/相同cache key/不同session隔离”和“同session更换cache key仍可恢复”的测试。

将 `DeepSeekReasoningCache.Remember(ReasoningReplayScope scope, IEnumerable<string> callIds, string? reasoning)` / `TryGetReasoning(ReasoningReplayScope scope, string callId)` 改为 scope + callId 参数，内部用类型化复合键，删除 provider-only 读写入口，禁止回退查询旧键。保留 TTL/容量限制并增加总字节上限；超限跳过捕获，不改变已交付响应。

接入以下所有路径：

- `ChatCompletionProxy` 构造 scope、补全请求，非流式及流式响应捕获传同一 scope。
- `ResponsesChatCompletionsAdapter` 在 Chat JSON 生成后且发送前复用 DeepSeek thinking replay；在实际上游响应交给 Responses 转换前捕获 reasoning+callIds，使用 `DeepSeekReasoningReader`。不要为了读取 reasoning 第二次消费响应流。
- `RaceExecutionService` 的真实 candidate transport 路径和保留的无 transport 测试/兼容路径均用实际候选 scope。将 scope 保存到 PreparedCandidate/执行上下文，读写不能分别重新解析不同身份。
- `RaceResponsesRelay.CreateRaceContext` 与 `RaceCandidateTransport.OpenAsync` 通过内部 context item/可选参数显式传递已验证的分区和稳定会话，不把本地 Authorization 转发给上游。只在 synthetic context 内传递，不能将其作为上游 header。

失败、截断、取消及落选候选不得把生成内容作为后续会话的权威 reasoning。新增仅供进程内调用的 public `ReasoningReplayCapture`，其构造时固定 scope 与 candidate identity，内部提供 `Stage(callIds, reasoning)`、幂等 `Commit(cache)` 与 `Discard()`，在一次执行中有界暂存。普通直连拥有自己的 capture；竞争池由 `CandidateSession` 创建并拥有 capture，选中后将同一引用交给 `RaceWinner`。给 `RaceCandidateTransport.OpenAsync` 增加可选 capture 参数，置入 synthetic context 的内部 item，Chat proxy 只 Stage；无 transport 分支也 Stage 到 CandidateSession 的同一 capture。producer 完成、dispose、cleanup 均不得 Commit。

两条候选路径统一通过 RaceExecutionService 的 `CommitDeliveredWinnerReasoning` 入口提交：buffered body 写出成功，或 streaming 可信终结在真实下游成功 flush 后立即提交；通过现有 `IRaceStreamDeliveryFeature` 确认 relay 实际终结，不能把候选 pipe 终结当作客户端交付。此点必须早于候选清理，不能等待 producer EOF；discard 全部落选 capture。普通直连也以成功交付为提交点。无法确认交付或 scope 不完整时 Discard，不能降级查询 provider-only 缓存。新增“producer先完成但候选落选”和“下一轮紧接成功终结”的回归。

`AntigravityThoughtSignatureStore` 已按 provider/model/account 分区。本次增加相同 callId 不同 account/model 的回归，并确认来自 portable 历史的 foreign extra_content/signature 不被当作可信来源；不能让 DeepSeek 的新 scope 替代或绕过 Gemini 账号校验。portable input 与 output 都不能直接继承已知 provider 专属的 reasoning_content、encrypted_content、thought_signature；对这些已知字段从语义副本移出，按来源验证存于对应 sidecar。不要递归删除用户文本或 function arguments 中同名的业务字段，也不要笼统删除所有未知扩展字段。

### D. 稳定工具映射与多轮请求投影

修改 `ResponsesToolNameMap.Add/NextAlias`：普通合法函数名保持原样；namespace/custom 工具别名由 `(Namespace, Name, IsCustom)` 的 UTF-8 结构化编码产生确定性 SHA-256 标识，使用合法且不超过 64 字符的 `gateway_tool_` 前缀。不得使用注册顺序、进程随机 hash 或序号。与普通函数名发生冲突或遇到真实 digest 冲突时，明确拒绝歧义映射，不能按当次顺序另起别名。

保留调用方工具数组顺序；不要为缓存全局排序 JSON。证明相同工具身份在增加其他工具、历史单独回放及 Responses->Chat->Responses 中仍映射一致。当前请求工具集确实变化时可重新冷启动，但旧历史工具名不得被重写。

多轮 projection 测试必须验证以下事实，修复位置限定现有 Prepare/adapter：

- R1 为切换后首次请求，R2/R3 的已展开稳定前缀保留；append-only 不包括 request-scoped instructions/tools，也不禁止合法 compaction reset。
- 稳定 instructions 的表现位置不能在连续三轮无原因地在 root instructions、system/developer item 之间来回切换。原生 previous-response 链按其实际协议语义比较，不禁止正常的完整历史到 delta 变化。
- 同来源已验证 reasoning 不因工具搜索分类新增而整体丢失；跨来源 reasoning 必须移除；native sidecar 过期/淘汰属于可诊断边界。
- 相同已有消息的文本、角色映射、工具参数字符串、callId、工具结果及命名空间不得漂移；避免把参数 JSON 反序列化后重新排序再输出。

不新增 pool winner 亲和或通用候选 native Responses 状态缓存。现有 Chat 中间态继续使用 portable 投影；候选的 provider-specific reasoning/signature 仅经既有来源校验与本方案 scope 恢复。第一方候选的 opaque Responses 保真不足是否影响 SLO，以同一候选传输路径的 no-switch 基线和真实 R1/R2/R3 实测判断，不能用猜测宣布通过或失败。若实测不达标且定位为该边界，保留“未达标”状态，出具带真实请求差异的最小补充设计，不用改 winner 策略掩盖。

### E. 完整传递缓存读写和 reasoning usage

新增 `src/LLMGateway.Providers/Protocols/OpenAiUsageWriter.cs`，以 `UsageTokens` 输出 Responses/Chat usage；共享到相关格式转换，避免继续手写只含 cached read 的 JSON。提供 public 静态 `JsonObject? ToResponses(UsageTokens tokens)` / `ToChatCompletions(UsageTokens tokens)`，因为 Server 与 Providers 是不同程序集。未知字段省略，已知零值输出零。

修改清单：

- `OpenAiProtocolAdapter.ConvertChatUsage/ConvertUsage`：先用现有 parser 归一，再输出 cached read、cache write、reasoning、input/output/total。
- `ChatCompletionsResponsesStreamAdapter.ConvertUsage` 使用统一 writer；保留 trailing usage 收集和可信 finish 行为。
- `ResponsesChatCompletionStreamAdapter.Finish`：可信完成时在 finish chunk 后、DONE 前输出唯一 usage-only chunk，`choices:[]`。新增可选 `includeUsage` 参数，按调用方 stream_options 和内部候选捕获需求启用；默认保持外部未请求 usage 的行为。所有构造点逐一调整；不得在失败/无终结时伪造成功 usage。
- `AnthropicMessagesProtocolAdapter.ToOpenAiUsage` 和 `AnthropicMessagesChatCompletionsStreamAdapter` 使用同一 writer，保留 Anthropic 原生输入统计到总输入的既有算法。
- `RaceExecutionService.CollectWinningStreamAsync` buffered usage 使用统一 writer；winner/loser 的真实 usage 仍分别记入现有 ledger，不丢弃落选成本，也不把落选 usage 拼入 winner 响应。
- `OpenAiUsageParser.ParseUsage` 补读 Chat `prompt_tokens_details.cache_write_tokens`，保留现有字段优先级、显式零、DeepSeek prompt_cache_hit_tokens 及 Unknown 语义。

cache_write_tokens 是现有网关可读的兼容字段；只有上游真实提供时才能输出，不能推定所有供应商支持，更不能把 DeepSeek cache miss 直接认作已写入缓存。沿用 UsageLedger 的配对已知样本与覆盖率，不迁移数据库、不重算历史用量。

### F. 缓存参数能力与探针判定

沿用 `OpenAiPromptCachePolicy` 的显式 key/retention/options/breakpoint 校验与等义转换。增加 provider adapter 级回归契约，不新增“所有 OpenAI-compatible 都支持缓存”的推断：

- 原生 OpenAI/已验证兼容路径：按当前支持的请求语义透传。
- Anthropic：保留已实现的默认 ephemeral 和显式 cache_control；OpenAI key 仅可参与稳定客户端身份，不能当成 Anthropic 缓存开关或 TTL。
- Gemini/Antigravity：只使用该 adapter 已确认支持的机制，不照搬 OpenAI 参数、不伪造显式 cache ID。
- 已知不能等义映射的显式参数：继续明确拒绝，保留 parameter 路径。
- 未知第三方：保持已有透传行为，将能力与验收标为 Unknown/Inconclusive；不要未经证据拒绝所有第三方，也不通过不断删参数重试来“探测支持”。

修正 `ModelTestService.TestCacheAsync`：使用 `OpenAiUsageParser`，区分字段缺失和零；仅在观察到真实正向 cached read/等价官方诊断后报告“已观察到缓存”，两次为零不得 Passed。现有短探针保持轻量，不把它升级为跨供应商昂贵自动测试，也不声称它证明本方案 SLO。

新增 Core 纯判定器 `Usage/ContextCacheAcceptance.cs`，定义 `ContextCacheSample`、`ContextCacheAcceptanceResult` 和 `Evaluate`，由本地回归与显式 live harness 共用。样本包括 run/turn、实际 route 指纹、输入 token、cached read、cache write、稳定前缀有效标志、缓存窗口/最小长度资格、winner 标志以及来源证据。接口为 `Evaluate(IReadOnlyList<ContextCacheSample> baseline, IReadOnlyList<ContextCacheSample> switched)`；result 包含 Passed/Failed/Inconclusive、原因码、两侧中位数、有效/总样本数及 R2/R3 分层结果。阈值固定为本方案约定值，不从 UI 读取，也不由调用方降低。脚本通过专用小型 CLI host 引用这个判定器，不另写一套 PowerShell 比率算法；CLI host 放 `tests/LLMGateway.ContextCacheHarness`，默认不接入全量单测的网络执行。

独立 harness 放 `eng/Test-CodexContextSwitchCache.ps1`，报告放 `artifacts/context-switch-cache/<run-id>/`，使用外部传入的已运行 gateway URL、公开模型 ID 与凭据环境变量。不得读取或修改真实用户数据库/配置，不自动启动安装版、不向普通测试加入真实请求。只有显式 `-Live` 且提供目标/凭据/请求预算才发送上游请求；默认检查 fixture/生成计划，禁止网络。报告只保存 route/前缀摘要、首个变化项路径和 usage，禁止保存 token、认证头、opaque 内容或完整用户正文。优先使用合成测试语料。

## 5. 数据流、生命周期与并发

1. 验证请求身份；读取本次稳定 session 和 cache 参数。
2. 确定实际 route；portable prepare 从现有有界 store 得到语义历史与本次上游副本。
3. 按目标协议转换、稳定工具别名、按实际 scope 恢复允许的 native reasoning/signature；应用供应商局部清洗。
4. 每个候选有独立 request-scoped capture；上游 retry 与鉴权 refresh 复用同一次执行的 session/scope，不重新生成身份。
5. 直连响应或 winner 可信终结成功交付后立即提交 replay 和该响应的允许 sidecar。落选、失败、取消 capture 丢弃；usage 按实际消耗独立记录。
6. 同会话并发请求按各自 previous_response_id/完整历史分支准备；禁止增加全局“last route/last winner”变量。缓存字典 key 为不可变复合键，写入/淘汰线程安全，不跨 await 持锁。
7. 所有新增缓存与 staging 只活在当前 Gateway host/请求，沿用取消和大小限制；进程重启后未知 native state 不自动信任。

## 6. 验收矩阵与判定

### 6.1 本地确定性验证

扩展现有 replay/cache/portable/race/DeepSeek/CommandCode 测试，新增 `CodexMultiProviderSwitchTests.cs`、`ContextCacheAcceptanceTests.cs`、`ResponsesToolNameMapTests.cs` 和缓存探针判定测试。复用现有临时 SQLite + Host + stub fixture，不接真实用户目录。

必测路径：

| 路径 | 必须验证 |
|---|---|
| 第一方 -> CommandCode/DeepSeek -> 第一方 | 工具搜索历史、summary 局部清洗、来源状态隔离、R1/R2/R3 |
| 第一方 -> 第三方 Responses / Chat -> 第一方 | 完整 input/store=false 与 previous_response_id delta 两种模式 |
| 第一方 -> Anthropic / Antigravity -> 第一方 | 协议转换、工具循环、cache 参数边界、signature 隔离 |
| 第一方/第三方直连 -> pool -> 原直连 | public route 与 candidate route 分开，语义历史不重复不丢失 |
| 同 pool winner A -> B -> A | 竞速仍公平，稳定 session，winner-only replay，逐候选 usage |
| 固定目标续聊三轮 | 前缀、cache key、tool aliases、显式 TTL 不漂移 |

每组覆盖兼容开/关、streaming/非 streaming、文本/tool round；兼容关闭作为回归对照，维持既有关闭语义，不要求它突然支持开启专有能力。未知 history、native compaction、超限/TTL、账号切换、模型/endpoint/protocol 编辑、同 callId 多模型多分区、尾部断连、取消、鉴权重试、流式完成后紧接下一请求均要覆盖。

真实 cache provider 的内存行为不能由 stub 推断。本地用 fixture 验证“R1零 -> R2/R3恢复”能 Passed、持续零能 Failed、缺字段/长度不达标/零基线只能 Inconclusive；禁止将 fixture 结果标为 live 验收。

### 6.2 真实上游验收

每个实际目标 provider/model/account/协议路径分别建立 no-switch 基线，使用同规模合成语料、工具定义和缓存设置；通过同一个 gateway/adapter 路径发送。pool 候选按实际路线分别比较，不能将池聚合均值当成单候选改善，也不能用直连与池不同协议路径的比值混为切换损耗。

每个场景至少 5 组独立配对序列，每组 R1 预热、R2/R3 续聊；基线同样先预热。固定同组的 session/key，组间使用独立确定性标识避免串样本。先确认足够的可缓存 token 和未过期窗口，不用 2048 个字符假定满足 token 门槛。异步缓存写入只采用官方支持且基线同样使用的等待；记录等待时长，不增加未声明预热请求。

有效暖请求缓存读取比例 `h = cachedRead / inputTokens`，同 provider 先按其 parser 归一。设基线暖样本中位数为 B，切换后 R2/R3 暖样本中位数为 S。通过须同时满足：

- 输入、cached read 为配对已知且有效，所有必须路径有足够样本；B > 0。
- `S >= 0.90 * B` 且 `S >= B - 0.05`，比例均以 0..1 表示。
- R2/R3 不得持续 miss；稳定前缀未发生网关无故改写。另报告 R2 与 R3 分层结果，避免总体中位数掩盖某一轮持续零。
- 每个实际候选单独报告样本数/覆盖率；某候选缺少足够 warm 观察不能用其他赢家补数。winner A->B->A 由本地受控 fixture 证明正确性，真实运行报告实际发生的 winner 序列。

上游无缓存能力/字段、基线为零、请求太短、账号/配置/窗口改变、样本不足时返回 Inconclusive 并说明原因，不把缺字段写成零，也不判通过。有效条件下持续冷启动、历史漂移或低于阈值则 Failed；不能不断重跑删掉失败样本，只允许按预先约定的完整配对批次重测并保留所有批次。

官方诊断可以补充 miss 原因，单个 cache_hit=true 不能替代上述比率判定。真实上游 SLO 未验收时，即便代码测试全部通过，也只能报告“本地修复验证通过，真实缓存指标待验收”。

## 7. 实施顺序、分工与交付

1. 主 Agent 建立隔离基线，精确带入指标小节；先补能复现失败的测试和固定 fixture。
2. 并行任务 A：Core 工具搜索分类 + replay/CommandCode 修复，文件范围仅 A/B 及其测试。
3. 并行任务 B：统一 usage writer、双向流/非流 usage 和 probe 判定，文件范围仅 E/F 的 usage 部分及其测试。
4. 主 Agent 负责实际 route/scope 与可信交付边界；定义接口后让子 Agent 在明确范围接入 DeepSeek 与 candidate staging。先定接口后并行，不能让两个 Agent 同时修改 ResponsesEndpoint/RaceExecutionService。
5. 实施确定性工具别名，完成跨路由三轮 Host 测试及 acceptance evaluator/harness。
6. 合并审查：source-only 状态、winner-only replay、配对 usage、无全局 last-route 状态及未知能力处理。不得顺便改公平竞速、UI、OAuth 登录、模型目录或数据库格式。
7. 运行以下验证；测试/构建串行执行，避免 Windows RID 输出互相覆盖。

```powershell
dotnet test tests/LLMGateway.Tests/LLMGateway.Tests.csproj -c Release --filter "FullyQualifiedName~CodexMultiProviderSwitchTests|FullyQualifiedName~ResponsesConversationReplayStoreTests|FullyQualifiedName~CodexPromptCacheRegressionTests|FullyQualifiedName~RaceResponsesRelayTests|FullyQualifiedName~DeepSeekThinkingReplayTests|FullyQualifiedName~ContextCacheAcceptanceTests|FullyQualifiedName~ResponsesToolNameMapTests|FullyQualifiedName~CommandCode|FullyQualifiedName~StreamAdapter|FullyQualifiedName~UsageLedgerTests"
dotnet test tests/LLMGateway.Tests/LLMGateway.Tests.csproj -c Release
dotnet build LLMGateway.slnx -c Release -m:1 -nodeReuse:false
powershell -NoProfile -File eng/Validate-Project.ps1
git diff --check
```

NuGet 网络或 NU1900 导致失败时，先区分 restore/audit 与实际测试执行；有可用 assets 时可用 --no-restore 并明确报告离线验证范围，不把“未启动测试”写成通过，也不全局关闭漏洞审计来隐藏失败。

8. 实际代码全部完成且本地门禁通过后，统一版本源/manifest/README/CHANGELOG/AGENTS/HANDOFF（存在时）为适用的 minor 版本；仅写本任务记录。新真实缓存 harness 的网络执行独立于普通测试，根据已具备的目标和预算运行；未具备时交付本地证据并明确 live 未完成，不宣称整体 SLO 已达标。
9. 按现有共享链串行构建 x64、ARM64 安装包：`eng/Build-Installer.ps1 -Architecture x64`、随后 arm64，必要时先 restore 各自 RID；验证 FileVersion/PE/资源/哈希，不安装或替换正在运行的版本。保留 0.59.2 回退产物；新产物验证、提交、推送完成前不清理旧包。
10. 只暂存本任务文件，检查无密钥和用户数据后提交并推送新分支到现有 origin，核对远端 SHA。不 merge main、不 force push、不提交主目录既有修改。报告分支、版本、SHA、验证、真实验收状态和剩余边界；本地验证失败或修复未完成则不发布完成版本。

## Implementation Brief

- 从已验证的 0.59.2 提交建立隔离 `codex/multi-provider-context-cache` 工作树；保护主目录脏修改，仅带入 AGENTS 的指标小节。
- 新增 `ResponsesReplayItemPolicy.IsToolSearchItem`；接入 replay input/output、CommandCode 和 Chat 转换。修改 `PrepareNativeFullInput`，防止新增 droppable 分类使第一方 native 请求丢 reasoning。保持语义历史与 native 副本分离。
- 开放并复用精确 `IsDeepSeekV41Flash`，删除 retry 前置 Contains；保持既定重试范围和预算。
- 新增 `UpstreamRouteIdentity`、`ReasoningReplayScope`、`ReasoningReplayCapture`；把现有 DeepSeek 缓存读写切换为实际 route + 认证分区 + 稳定 conversation/session + callId。新增 `ResolveConversation`，排除 cache key 回退且保持原传输 Resolve 不变。CandidateSession 拥有 capture，两条 candidate 路径共用一个 winner交付提交入口；producer/清理不得提交，失败/落选丢弃。
- 为尚未接入 replay 的 `ResponsesChatCompletionsAdapter` 新增 scope/capture 参数或内部 context item：ForwardJsonAsync 在原始 Chat body 上采集；ForwardStreamingAsync 在原始上游 event 上采集 reasoning+callIds，然后继续交给现有 Responses 转换，禁止二次消费流；仅在真实下游成功终结后提交。
- 将 `ResponsesToolNameMap` 顺序别名改为稳定工具身份散列别名；保留合法普通函数名和调用方数组顺序。
- 新增统一 `OpenAiUsageWriter`，补齐双方协议、流式 usage-only、Anthropic 与 race buffered 的真实缓存读写/reasoning 信息；保持 Unknown/零值、可信终结、成本及覆盖率语义。
- 修复 `TestCacheAsync` 的零命中误报；新增 acceptance 纯判定器和显式 live harness。不要新增全局自动预热、参数探测重试、winner 亲和、UI 或数据库迁移。
- 新增完整/增量历史、切换后三轮、工具搜索/调用、同callId隔离、稳定别名、winner交替、尾部usage和缓存判定回归；执行定向、全量、Release、版本、diff门禁。
- 用每目标路径至少5组基线/切换配对序列验收，R1允许冷启动，R2/R3需满足90%相对基线及最多下降5个百分点；缺证据只标Inconclusive。真实指标未完成不得报告整体达标。
- 完成本地修复后按项目规则统一 minor 版本、双架构产物、任务文件提交与origin推送；不覆盖真实安装或主工作区，不混入无关修改。
