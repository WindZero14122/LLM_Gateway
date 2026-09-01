# LLM 模型能力测试中心机制介绍（LLM Gateway）

> 本文档介绍 LLM Gateway（`E:\07Code\LLM gateway`）的**模型测试中心**（Model Test Center）完整机制：
> 设计目标、测试矩阵、三态判定哲学、关键实现套路与数据模型。
> 编写目的是供**其他 LLM 项目**参考、借鉴或直接移植该机制。
> 对应源码：`src/LLMGateway.Server/Testing/`（服务实现）、`src/LLMGateway.Core/ModelTesting.cs`（数据模型）、`src/LLMGateway.Core/Capabilities.cs`（能力模型）、`src/LLMGateway.App/MainPage.xaml.cs`（UI 集成与结果写回）。

---

## 1. 机制定位：Provider Model Diagnostics

大多数 LLM 聚合工具对上游模型的认知只有「能不能连上」（HTTP 200）。LLM Gateway 的测试中心回答的是一个更本质的问题：

> **这个供应商提供的这个模型，实际具有什么能力，以及表现怎么样？**

- 同名模型（如 `deepseek-v4-flash`）在不同供应商处的真实能力可能不同——测试结果按 `(供应商, 模型)` 独立记录。
- 测试结论写入模型档案（`TestResultsJson`），并可与用户手工配置的能力（`CapabilitiesJson`）对照、合并、仲裁。
- 测试结果反向用于路由：能力 `Unknown` 的模型默认不参与需要该能力的竞争池，测试通过后自动补全为 `Supported`。

## 2. 核心设计原则（最值得借鉴的部分）

### 2.1 一次测试只测一个能力

`ModelTestService.RunAsync(provider, model, testKeys, ct)` 对每个测试键独立执行、独立出结论。
**一个弱模型只能让对应单项 Inconclusive，不会拖垮整批测试**（设计指标 §24「测试之间必须尽量相互独立」）。

### 2.2 三态判定：不确定 ≠ 失败

这是整个机制的哲学核心。任何一项测试的结论只有四种：

| 状态 | 含义 | 什么时候用 |
|---|---|---|
| `Passed` | 能力确认存在 | 协议接受 + 行为符合预期 |
| `Failed` | 能力确认不存在 | **协议层异常**（请求异常、上游 5xx、解析崩溃） |
| `Inconclusive` | 无法得出结论 | 协议不接受该参数、模型没调用工具、响应语义不明、超时、无素材 |
| `Untested` | 尚未测试 | 初始默认值 |

关键规则：**Inconclusive 绝不等于 Failed**。
- 供应商拒绝 `reasoning_effort` 参数 → 可能只是参数名不同（部分供应商用 `reasoning` 对象）→ **Inconclusive**，而非「不支持推理」。
- API 接受 `tools` 但模型没发起调用 → 可能是模型较弱 → **Inconclusive**，而非「不支持 Tool Calling」。
- 请求**异常**（网络错误、JSON 解析崩溃、5xx）→ **Failed**，因为这是链路本身坏了。

### 2.3 判定不依赖外部素材，全程离线可复现

- Vision 测试图：**本地程序生成**（`VisionTestImage.BlueCircleRedTriangle()`，256×256 BMP 手写编码：白底 + 左侧蓝色圆形 + 右侧红色三角形，ground truth 已知）。
- Video 测试素材：**内置在程序集里的确定性 H.264/MP4 片段**（`VideoTestAsset`，`data:video/mp4;base64,...` data URL 直传）。
- 不读取本地文件、不调用摄像头、不下载用户素材——测试在任何环境可重复、可审计。

### 2.4 结果来源可溯源

每条测试结果带 `Source` 字段，区分结论从哪来：

```csharp
TestSource.UserConfigured  // 用户手工配置
TestSource.BuiltIn         // 内置默认
TestSource.AutoTest        // 自动测试产出
TestSource.ProviderInfo    // 供应商提供的信息
```

### 2.5 隐私边界：只存结构化数字

测试结果里的 `MetricJson` 只保存**结构化指标**（如 `{"ttftMs":123,"tokensPerSecond":45.6}`），
**不保存 prompt、响应正文、图片、视频**。详细日志另走用户显式开关。

### 2.6 并发受控：按供应商门控

测试并发属于**整个 Provider**（不是单个测试页或单个模型）：即使多个窗口同时发起测试，
同一供应商的在途测试请求总数不超过 `Provider.TestConcurrency`（默认 4，合法范围 1~128）。

## 3. 测试矩阵（11 项能力/性能测试）

| # | 测试键 | 测什么 | 关键方法 | 判定要点 |
|---|---|---|---|---|
| 1 | `Text` | 纯文本生成 | 非流式：「请只回答一个数字：1+1 等于几？」，`max_tokens=256` | content **或** reasoning_content 非空 → Passed；空响应 → Inconclusive |
| 2 | `Streaming` | SSE 流式 | 同 Text 但 `stream=true`，解析 `data:` 行 | 收到任意非空 content/reasoning delta → Passed；连接成功但无 delta → Inconclusive |
| 3 | `Reasoning` | 思考协议 | 发 `reasoning_effort=low`，检查 `usage.reasoning_tokens`（兼容 `completion_tokens_details.reasoning_tokens` 嵌套格式）或 `message.reasoning_content` | 有推理 usage 或内容 → Passed；参数被拒/无推理信息 → Inconclusive。**只验证协议，不证明档位真实有效** |
| 4 | `ToolCalling` | 工具调用 | 虚拟工具 `lookup_test_value`（描述：调用它并传入 code=42），要求模型调用并只返回结果 | `tool_calls` 存在且函数名匹配 → Passed；未调用/名字错 → Inconclusive。**不依赖最终自然语言回答** |
| 5 | `Vision` | 图像输入 | 程序生成 BMP 以 `data:image/bmp;base64` 传入 `image_url`，要求只回答 `BLUE_CIRCLE_RED_TRIANGLE`，读不了回 `IMAGE_UNREADABLE`，禁止按文字猜测 | 命中预期标记或语义等价别名 → Passed；明确表示读不了 → Inconclusive；HTTP 非 2xx → Inconclusive（API 可能不接受图像） |
| 6 | `Video` | 视频输入 | 内置 MP4 以 `data:video/mp4;base64` 传入 `video_url`，要求回 `VIDEO_FRAME_READ` / `VIDEO_UNREADABLE` | 只有明确返回 `VIDEO_FRAME_READ` → Passed；拒绝协议/读不了/语义不明/超时 → Inconclusive；请求异常/JSON 损坏 → Failed |
| 7 | `ContextLimit` | 上下文长度上限 | 档位从大到小 `[1M, 512K, 256K, 128K, 64K, 32K, 16K, 8K]`，每档发填充请求（`max_tokens=4`） | **首次 2xx 即 Passed**（该档 = Maximum Context Tier），不再测更低档；400 + context/token/length 关键词 → 继续下一档；非上下文错误 → Inconclusive |
| 8 | `ContextAttention` | 长上下文实际利用能力 | 约 32K token 上下文（128K 字符填充），5 个已知标记均匀分布（`GWTOK-START=42` / `P25=17` / `MID=88` / `P75=5` / `END=99`），最后要求全部提取 | 5/5 → Passed（良好）；≥3/5 → Passed（一般）；≥1/5 → Inconclusive（弱）；0/5 → Failed。**与 Context Limit 相互独立**：能塞进去 ≠ 用得上 |
| 9 | `PromptCache` | 提示缓存命中 | 稳定前缀（2K 字符）+ 变化后缀，同模型连发 2 次，比较 `usage.prompt_tokens_details.cached_tokens` | 第二次 `cached_tokens>0` → Passed（命中）；两次都无该字段 → Inconclusive（供应商不透传统计）；两次均 0 但字段存在 → Passed（统计透传正常） |
| 10 | `Ttft` | 首 Token 延迟 | 3 轮流式请求，首个非空 content delta 到达时刻即 TTFT | **3 轮取中位数**（抗抖动）；全部失败 → Failed |
| 11 | `TokenSpeed` | 生成速度 | 与 TTFT 同一次测量：输出 token 按 `delta 长度/4` 估算，生成耗时 = 总耗时 − TTFT | tok/s = tokens / generationMs，3 轮取中位数；**首 token 等待不混入速度计算** |

> 另有供应商级「测试连接」（`GET /models`），失败不影响其下模型状态（连接测试 ≠ 能力测试）。

### 两档测试入口（控制成本）

- **基础测试**：`Text + Streaming + Reasoning + ToolCalling`——日常快速检查，4 个请求。
- **详细测试**：全部 11 项——完整体检，会消耗更多请求与 Token（UI 有明确提示）。

## 4. 三态判定决策表（可直接复刻）

对任意测试项，判定顺序统一为：

```
1. 请求异常（网络/超时/解析崩溃/5xx）          → Failed（链路坏了）
2. HTTP 非 2xx（参数被拒、协议不支持）          → Inconclusive（供应商协议差异，不是能力缺失）
3. 响应结构不符合预期（空内容、无 delta）       → Inconclusive（连接成功但没证据）
4. 响应语义不明确（答非所问、无法归类）         → Inconclusive（弱模型 ≠ 不支持）
5. 行为符合预期（关键词命中/结构命中/指标正常） → Passed
```

配套的三个防误判套路：

- **固定答案协议**：提示词要求模型只回一个机器可判的标记（`BLUE_CIRCLE_RED_TRIANGLE`、`VIDEO_FRAME_READ`），并显式声明「不要根据文字猜测」——把自由文本问题变成判定问题。
- **宽容 Judge**：Vision 判定用别名列表（中文「蓝色圆形」/「蓝色圆和红色三角形」/ `blue circle` 等）+ 语义宽松规则（同时含 circle 与 triangle 即算），降低模型措辞差异带来的误判。
- **思考模型适配**（历史踩坑）：DeepSeek V4 / GLM-5 默认思考模式会先消耗推理 token。`max_tokens=16` 时推理耗尽配额 → `content` 空 → 被误判「未响应」。修复：`max_tokens=256` + **`reasoning_content` 计为有效输出**（流式 `ExtractDeltaReasoning` 同理）。

## 5. 关键实现套路（跨语言可移植）

### 5.1 端点兼容探测

上游 BaseUrl 形态不一，`SendAsync` 自动探测：

```
BaseUrl 以 /v1 结尾   → 只试 {BaseUrl}/chat/completions
否则                 → 先试 {BaseUrl}/chat/completions，404/405 再试 {BaseUrl}/v1/chat/completions
```

### 5.2 超时链

`HttpClient.Timeout = 120s`（兜底）+ `Provider.TimeoutSeconds`（用户配置，`CancellationTokenSource.CreateLinkedTokenSource` 链接取消）。所有 `OperationCanceledException` → Inconclusive（超时 ≠ 不支持）。

### 5.3 并发门控（信号量池 + 容量热更新）

`TestConcurrencyGate`：按 `providerId` 维护独立门；容量来自配置（1~128，非法回退 4），
**在获取许可时更新容量**（capacity 是配置值而非 `SemaphoreSlim.CurrentCount`，避免活跃租约期间重建门）；
等待队列支持取消注册；租约实现 `IDisposable`（`Interlocked` 防重复释放）。

### 5.4 结果写回与冲突仲裁（App 侧 `SaveTestResultsAsync`）

1. 测试记录**无论结论如何都保存**（合并进 `TestResultsJson`，可追溯）。
2. 能力字段（Text/Streaming/Reasoning/ToolCalling/Vision/Video 六项映射）：
   - `Unknown` → 自动补全为测试结论（`Passed→Supported`，`Failed→Unsupported`）；
   - 已有值且与测试冲突 → **弹窗让用户仲裁**（「使用测试结果」/「保留现有值」，默认保留）；
   - `Inconclusive` → 不回写能力字段。
3. 落库：`UpsertProviderModelAsync` 一次写回 Capabilities + TestResults。

### 5.5 性能测量细节

- TTFT：流式响应 `ResponseHeadersRead` + 逐行读，首个非空 content delta 的时刻；无内容则取总耗时。
- Token 估算：`delta.Length / 4`（字符数/4 近似），够用且不依赖供应商 usage 字段。
- 中位数而非平均值：3 轮中抗单次抖动。

## 6. 数据模型（可直接搬运）

```csharp
/// 测试结论来源（可溯源）
public static class TestSource
{
    public const string UserConfigured = "UserConfigured";
    public const string BuiltIn        = "BuiltIn";
    public const string AutoTest       = "AutoTest";
    public const string ProviderInfo   = "ProviderInfo";
}

/// 单次测试结果：Detail 面向用户，MetricJson 存结构化数字
public sealed record ModelTestResult(
    string CapabilityName,
    TestStatus Status,           // Untested / Passed / Failed / Inconclusive
    string Detail,
    string Source,
    DateTimeOffset TestedAtUtc,
    long? DurationMilliseconds = null,
    string? MetricJson = null);  // {"ttftMs":..,"tokensPerSecond":..,"contextTier":..,"retrievalScore":..}

public static class TestCapabilityKeys
{
    public const string Text = "Text";               public const string Streaming = "Streaming";
    public const string Reasoning = "Reasoning";     public const string ToolCalling = "ToolCalling";
    public const string Vision = "Vision";           public const string Video = "Video";
    public const string ContextLimit = "ContextLimit"; public const string ContextAttention = "ContextAttention";
    public const string Ttft = "Ttft";               public const string TokenSpeed = "TokenSpeed";
    public const string PromptCache = "PromptCache"; public const string ProviderConnection = "ProviderConnection";
}
```

能力三态模型（与测试结论互动的另一半）：

```csharp
public enum Capability { TextGeneration, Streaming, Reasoning, ToolCalling, Vision, Video, /* … */ }
public enum CapabilityState { Unknown, Supported, Unsupported }
// CapabilityProfile：模型能力档案；Unknown 与 Supported 刻意区分——
// 路由时允许 Unknown 参与与否由用户决定（AllowUnknownCapabilities）。
```

## 7. 在其他 LLM 项目中复用的建议

**最小可行移植（覆盖 80% 日常价值，约一天工作量）：**

1. 搬 `ModelTestResult` / `TestStatus` / `TestSource` 三态模型；
2. 实现 `Text` + `Streaming` 两项 + 供应商级连接测试；
3. 实现 `TestConcurrencyGate`（或直接用按 provider 的 `SemaphoreSlim` 字典）；
4. 判定全走「异常→Failed、协议拒绝→Inconclusive、无证据→Inconclusive」；
5. 结果写回档案 + `Unknown` 自动补全 + 冲突人工仲裁。

**按需扩展顺序：** Reasoning → ToolCalling → PromptCache（都是单请求协议检查，成本低）→ TTFT/TokenSpeed（3 轮流式）→ Vision/Video（需要资产生成）→ ContextLimit（需要填充大 payload）→ ContextAttention（最后，实现最重）。

**移植注意事项（都是本项目的真实踩坑）：**

- 思考类模型 `max_tokens` 必须给足（256+），否则 content 为空被误判；
- SSE 解析处理 `data: [DONE]` 结束符与多行 `data:` 块；
- 供应商 `usage` 结构千差万别（`reasoning_tokens` 可能在顶层也可能嵌在 `completion_tokens_details`），解析要兼容多形态；
- 测试请求直连上游（`UseProxy=false`），避免环境代理注入导致 DNS 解析失败；
- 每条测试独立 try/catch，单项异常不得中断整批。

## 8. 与设计指标的关系

机制按《设计指标.md》Draft 0.1 的 §22~§43 实现：
§22 测试中心三层定位、§23 三态状态（含 Inconclusive）、§24 测试相互独立、§25~§28 单项测试、
§31 Video 内置素材、§33/§35 Context Limit 与 Attention（梯度从大到小、五点检索）、
§36~§39 性能与缓存（3 轮中位数、TTFT 与 Token/s 分离、双次缓存）、§40 结果写回与冲突、
§41/§42 批量测试与并发门控。完成标准见 §63 第 10~16 项，当前实现全部满足。
