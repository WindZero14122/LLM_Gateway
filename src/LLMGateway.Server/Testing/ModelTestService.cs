using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using LLMGateway.Core;
using LLMGateway.Core.Inspirations;
using LLMGateway.Core.Usage;
using LLMGateway.Providers;
using LLMGateway.Providers.Protocols;
using LLMGateway.Server;
using LLMGateway.Server.Compatibility;
using LLMGateway.Server.Mcp;

namespace LLMGateway.Server.Testing;

/// <summary>
/// First-version model test center. Each test targets exactly one capability so
/// a weak model cannot fail a whole batch. Results are written back to the
/// provider model by the caller (the App), which decides whether to adopt them.
/// </summary>
public sealed class ModelTestService(
    TestConcurrencyGate concurrencyGate,
    IProviderCredentialResolver credentialResolver,
    IUsageLedger? usageLedger = null, IProviderHttpClientResolver? httpClientResolver = null,
    string? providerCredentialId = null,
    IProviderCredentialDispatchValidator? credentialDispatchValidator = null)
{
    private readonly AsyncLocal<ModelTestPayloadCapture?> _currentPayloadCapture = new();
    private readonly IUsageLedger? _usageLedger = usageLedger;
    // 最近一次上游响应的 usage（SendAsync 解析缓存，供记账用；测试顺序执行无竞态）。
    // TTFT 测量缓存：TokenSpeed 复用（v0.8.6 成本优化，避免重复流式请求）。

    private readonly IProviderHttpClientResolver _httpClientResolver = httpClientResolver ?? ProviderHttpClientResolver.Shared;
    private readonly string? _providerCredentialId = providerCredentialId;
    private readonly IProviderCredentialDispatchValidator? _credentialDispatchValidator = credentialDispatchValidator;

    private IProviderCredentialDispatchValidator? GetModelTestValidator(Provider provider)
        => !provider.IsEnabled && _credentialDispatchValidator is StoredProviderCredentialDispatchValidator stored
            ? stored.ForDisabledProviderModelTest(provider.Id)
            : _credentialDispatchValidator;

    public static readonly string[] AllTestKeys =
    [
        TestCapabilityKeys.Text,
        TestCapabilityKeys.Streaming,
        TestCapabilityKeys.Reasoning,
        TestCapabilityKeys.ToolCalling,
        TestCapabilityKeys.Vision,
        TestCapabilityKeys.Video,
        TestCapabilityKeys.ContextLimit,
        TestCapabilityKeys.ContextAttention,
        TestCapabilityKeys.PromptCache,
        TestCapabilityKeys.Ttft,
        TestCapabilityKeys.TokenSpeed
    ];

    /// <summary>Runs the requested tests sequentially, respecting the provider test concurrency gate.</summary>
    public async Task<IReadOnlyDictionary<string, ModelTestResult>> RunAsync(
        Provider provider,
        ProviderModel model,
        IReadOnlyCollection<string> testKeys,
        CancellationToken cancellationToken,
        int? expectedCredentialRevision = null)
    {
        ArgumentNullException.ThrowIfNull(provider);
        ArgumentNullException.ThrowIfNull(model);
        if (BailianSystemOneProtocol.IsRoute(provider, model))
            return testKeys.Distinct(StringComparer.Ordinal).ToDictionary(static key => key,
                static key => ModelTestResult.Inconclusive(key, "请使用模型卡片上的原生判断测试。", TestSource.AutoTest),
                StringComparer.Ordinal);
        if (CompatibleModelProtocolPolicy.IsDedicated(model.ProtocolOverride ?? provider.Protocol))
            return testKeys.Distinct(StringComparer.Ordinal).ToDictionary(static key => key,
                static key => ModelTestResult.Inconclusive(key, "此模型使用专用请求协议，不执行聊天能力测试。", TestSource.AutoTest),
                StringComparer.Ordinal);

        // Per-run state keeps concurrent tests isolated and prevents stale usage after a failure.
        var runState = new ModelTestRunState { ExpectedCredentialRevision = expectedCredentialRevision };
        var results = new Dictionary<string, ModelTestResult>(StringComparer.Ordinal);
        using var gate = await concurrencyGate.AcquireAsync(provider.Id, provider.TestConcurrency, cancellationToken).ConfigureAwait(false);
        foreach (var key in testKeys)
        {
            cancellationToken.ThrowIfCancellationRequested();
            runState.LastUsage = UsageTokens.Unknown;
            runState.Transport = null;
            var previousCapture = _currentPayloadCapture.Value;
            var payloadCapture = new ModelTestPayloadCapture();
            _currentPayloadCapture.Value = payloadCapture;
            try
            {
                var result = key switch
            {
                TestCapabilityKeys.Text => await TestTextAsync(provider, model, stream: false, runState, cancellationToken).ConfigureAwait(false),
                TestCapabilityKeys.Streaming => await TestTextAsync(provider, model, stream: true, runState, cancellationToken).ConfigureAwait(false),
                TestCapabilityKeys.Reasoning => await TestReasoningAsync(provider, model, runState, cancellationToken).ConfigureAwait(false),
                TestCapabilityKeys.ToolCalling => await TestToolsAsync(provider, model, runState, cancellationToken).ConfigureAwait(false),
                TestCapabilityKeys.Vision => await TestVisionAsync(provider, model, runState, cancellationToken).ConfigureAwait(false),
                TestCapabilityKeys.Video => await TestVideoAsync(provider, model, runState, cancellationToken).ConfigureAwait(false),
                TestCapabilityKeys.ContextLimit => await TestContextLimitAsync(provider, model, runState, cancellationToken).ConfigureAwait(false),
                TestCapabilityKeys.ContextAttention => await TestContextAttentionAsync(provider, model, runState, cancellationToken).ConfigureAwait(false),
                TestCapabilityKeys.PromptCache => await TestCacheAsync(provider, model, runState, cancellationToken).ConfigureAwait(false),
                TestCapabilityKeys.Ttft or TestCapabilityKeys.TokenSpeed => await TestPerformanceAsync(provider, model, key, runState, cancellationToken).ConfigureAwait(false),
                _ => ModelTestResult.Inconclusive(key, "未知测试项。", TestSource.AutoTest)
            };
                if (CommandCodeProviderIdentity.IsCommandCode(provider.Kind, provider.BaseUrl) && runState.Transport is { } diagnostic)
                    result = ModelTestResult.Inconclusive(key, diagnostic.Detail, TestSource.AutoTest,
                        result.DurationMilliseconds, JsonSerializer.Serialize(new { transport = diagnostic }));
                result = result with
                {
                    RawRequest = ModelTestResult.TruncatePayload(payloadCapture.Request),
                    RawResponse = ModelTestResult.TruncatePayload(payloadCapture.Response)
                };
                results[key] = result;
                // 测试也是上游调用：写入 usage ledger（统计页可见测试活动）。
                await RecordTestUsageAsync(provider, model, key, result, runState.LastUsage, runState.Transport).ConfigureAwait(false);
            }
            finally
            {
                _currentPayloadCapture.Value = previousCapture;
            }
        }

        return results;
    }

    /// <summary>把单次测试写入 usage ledger（tokens 未知不伪造 0；记账失败不影响测试结论）。</summary>
    private async Task RecordTestUsageAsync(Provider provider, ProviderModel model, string testKey, ModelTestResult result, UsageTokens lastTestUsage, ProviderTransportDiagnostic? transport)
    {
        if (_usageLedger is null || result.Detail?.Contains("复用 TTFT 测量数据", StringComparison.Ordinal) == true)
        {
            return;
        }

        try
        {
            var statusCode = transport is null ? (result.Status == TestStatus.Passed ? 200 : 500) : transport.HttpStatus ?? 0;
            var cancelled = transport?.FailureKind == "cancelled";
            var durationMs = result.DurationMilliseconds ?? 0;
            await _usageLedger.RecordAsync(new UsageRecord(
                "test-" + Guid.NewGuid().ToString("N"),
                result.TestedAtUtc,
                $"{provider.Name}/{model.DisplayName}",
                IsStreaming: string.Equals(testKey, TestCapabilityKeys.Streaming, StringComparison.Ordinal),
                statusCode,
                durationMs,
                new[]
                {
                    new UsageAttempt(
                        provider.Id,
                        model.Id,
                        model.UpstreamModelId,
                        statusCode,
                        IsWinner: true,
                        WasCancelled: cancelled,
                        // 用最近一次上游响应的真实 usage（未知不伪造 0）。
                        lastTestUsage,
                        TimeToFirstMeaningfulOutputMilliseconds: null,
                        durationMs,
                        CostCalculator.Calculate(lastTestUsage, model.Pricing)?.CalculatedCost,
                        ToPriceSnapshot(model.Pricing),
                        CostCalculator.Calculate(lastTestUsage, model.Pricing)?.CostSource,
                        FailureReason: transport?.FailureKind,
                        ProviderCredentialId: _providerCredentialId)
                }, FinalStatus: cancelled ? LogicalRequestStatus.Cancelled : statusCode is >= 200 and < 300 ? LogicalRequestStatus.Succeeded : LogicalRequestStatus.Failed),
                CancellationToken.None).ConfigureAwait(false);
        }
        catch
        {
            // 测试记账失败（DB 忙等）不阻断测试流程。
        }
    }

    private static UsagePriceSnapshot? ToPriceSnapshot(ProviderModelPricing? pricing)
        => pricing is null
            ? null
            : new UsagePriceSnapshot(
                pricing.InputPerMillionTokens,
                pricing.CachedReadPerMillionTokens,
                pricing.CacheWritePerMillionTokens,
                pricing.OutputPerMillionTokens,
                pricing.Currency);

    private async Task<ModelTestResult> TestTextAsync(Provider provider, ProviderModel model, bool stream, ModelTestRunState runState, CancellationToken cancellationToken)
    {
        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            var payload = JsonSerializer.Serialize(new
            {
                model = model.UpstreamModelId,
                messages = new[] { new { role = "user", content = "请只回答一个数字：1+1 等于几？" } },
                stream
            });
            var (statusCode, body) = await SendAsync(provider, model, payload, runState, cancellationToken).ConfigureAwait(false);
            if (statusCode is < 200 or >= 300)
            {
                var providerFailure = OpenCodeAuthenticationFailure(provider, statusCode, body);
                if (statusCode == 429 && providerFailure is null)
                {
                    return RateLimitedTest(provider, stream ? TestCapabilityKeys.Streaming : TestCapabilityKeys.Text, body, stopwatch.ElapsedMilliseconds);
                }
                return ModelTestResult.Failed(stream ? TestCapabilityKeys.Streaming : TestCapabilityKeys.Text,
                    providerFailure ?? $"请求失败：HTTP {statusCode}。",
                    TestSource.AutoTest, stopwatch.ElapsedMilliseconds);
            }

            if ((model.ProtocolOverride ?? provider.Protocol) == UpstreamProtocol.OpenAiDecisions)
            {
                using var decisionDocument = JsonDocument.Parse(body);
                _ = decisionDocument.RootElement.GetProperty("answers")[0];
                return ModelTestResult.Passed(stream ? TestCapabilityKeys.Streaming : TestCapabilityKeys.Text,
                    "决策模型返回了 choice 类型的原生答案。", TestSource.AutoTest,
                    stopwatch.ElapsedMilliseconds, rawResponse: body);
            }

            if (stream)
            {
                var parsed = ParseSse(body);
                // 思考模式的模型 content 可能为空但 reasoning_content 有值——都算有效输出。
                var hasContent = parsed.Any(static line => ExtractDeltaContent(line) is { Length: > 0 } ||
                                                           ExtractDeltaReasoning(line) is { Length: > 0 });
                return hasContent
                    ? ModelTestResult.Passed(TestCapabilityKeys.Streaming, "流式输出正常，收到有效内容。", TestSource.AutoTest, stopwatch.ElapsedMilliseconds)
                    : ModelTestResult.Inconclusive(TestCapabilityKeys.Streaming, "连接成功但未收到内容 delta。", TestSource.AutoTest, stopwatch.ElapsedMilliseconds);
            }

            using var document = JsonDocument.Parse(body);
            var message = document.RootElement.GetProperty("choices")[0].GetProperty("message");
            var content = message.TryGetProperty("content", out var contentElement) ? contentElement.GetString() : null;
            var reasoning = message.TryGetProperty("reasoning_content", out var reasoningElement) ? reasoningElement.GetString() : null;
            var usageReported = document.RootElement.TryGetProperty("usage", out _);
            if (string.IsNullOrWhiteSpace(content) && string.IsNullOrWhiteSpace(reasoning))
            {
                return ModelTestResult.Inconclusive(TestCapabilityKeys.Text, "响应为空（无 content / reasoning_content）。", TestSource.AutoTest, stopwatch.ElapsedMilliseconds);
            }

            return ModelTestResult.Passed(TestCapabilityKeys.Text,
                $"文本生成正常（{content?.Length ?? 0 + reasoning?.Length ?? 0} 字符；usage 返回：{(usageReported ? "是" : "否")}）。", TestSource.AutoTest, stopwatch.ElapsedMilliseconds);
        }
        catch (OperationCanceledException)
        {
            return ModelTestResult.Inconclusive(stream ? TestCapabilityKeys.Streaming : TestCapabilityKeys.Text, "请求超时或被取消。", TestSource.AutoTest, stopwatch.ElapsedMilliseconds);
        }
        catch (Exception exception) { return SanitizedFailure(stream ? TestCapabilityKeys.Streaming : TestCapabilityKeys.Text, exception, stopwatch.ElapsedMilliseconds); }
    }

    private async Task<ModelTestResult> TestReasoningAsync(Provider provider, ProviderModel model, ModelTestRunState runState, CancellationToken cancellationToken)
    {
        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            var payload = JsonSerializer.Serialize(new
            {
                model = model.UpstreamModelId,
                messages = new[] { new { role = "user", content = "只回答：2+2 等于几？" } },
                stream = false,
                reasoning_effort = "low"
            });
            var (statusCode, body) = await SendAsync(provider, model, payload, runState, cancellationToken).ConfigureAwait(false);
            if (statusCode is < 200 or >= 300)
            {
                // 429/401/403 是明确的限流/鉴权错误，不要误报为参数问题；仅 400 才提示参数可能不被接受。
                var detail = statusCode switch
                {
                    429 => "HTTP 429：上游限流或配额不足，请稍后重试或检查该供应商 API Key 配额。",
                    401 or 403 => $"HTTP {statusCode}：鉴权失败，请检查该供应商 API Key。",
                    _ => $"HTTP {statusCode}：reasoning_effort 参数可能不被接受（部分供应商使用其他参数名）。"
                };
                return ModelTestResult.Inconclusive(TestCapabilityKeys.Reasoning, detail, TestSource.AutoTest, stopwatch.ElapsedMilliseconds);
            }

            using var document = JsonDocument.Parse(body);
            var hasReasoningUsage = TryGetReasoningTokenCount(document.RootElement) is not null;
            var hasReasoningContent = document.RootElement
                .GetProperty("choices")[0]
                .GetProperty("message")
                .TryGetProperty("reasoning_content", out var reasoningContent) && reasoningContent.ValueKind != JsonValueKind.Null;
            return hasReasoningUsage || hasReasoningContent
                ? ModelTestResult.Passed(TestCapabilityKeys.Reasoning,
                    "接受 reasoning 参数并返回了推理信息（usage" + (hasReasoningUsage ? " ✓" : " ✗") + " / reasoning_content" + (hasReasoningContent ? " ✓" : " ✗") + "）。",
                    TestSource.AutoTest, stopwatch.ElapsedMilliseconds)
                : ModelTestResult.Inconclusive(TestCapabilityKeys.Reasoning,
                    "请求被接受，但响应中没有推理 usage 或推理内容（供应商可能静默忽略档位）。", TestSource.AutoTest, stopwatch.ElapsedMilliseconds);
        }
        catch (Exception exception) { return SanitizedFailure(TestCapabilityKeys.Reasoning, exception, stopwatch.ElapsedMilliseconds); }
    }

    private async Task<ModelTestResult> TestToolsAsync(Provider provider, ProviderModel model, ModelTestRunState runState, CancellationToken cancellationToken)
    {
        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            var tools = new[]
            {
                new
                {
                    type = "function",
                    function = new
                    {
                        name = "lookup_test_value",
                        description = "查询测试值。调用它并传入 code=42。",
                        parameters = new
                        {
                            type = "object",
                            properties = new { code = new { type = "string" } },
                            required = new[] { "code" }
                        }
                    }
                }
            };
            var payload = JsonSerializer.Serialize(new
            {
                model = model.UpstreamModelId,
                messages = new[]
                {
                    new { role = "user", content = "请调用 lookup_test_value 查询 code=42 的值，并只返回它的结果。" }
                },
                stream = false,
                tools
            });
            var (statusCode, body) = await SendAsync(provider, model, payload, runState, cancellationToken).ConfigureAwait(false);
            if (statusCode is < 200 or >= 300)
            {
                var providerFailure = OpenCodeAuthenticationFailure(provider, statusCode, body);
                if (statusCode == 429 && providerFailure is null)
                {
                    return RateLimitedTest(provider, TestCapabilityKeys.ToolCalling, body, stopwatch.ElapsedMilliseconds);
                }
                return ModelTestResult.Failed(TestCapabilityKeys.ToolCalling,
                    providerFailure ?? $"请求失败：HTTP {statusCode}。",
                    TestSource.AutoTest, stopwatch.ElapsedMilliseconds);
            }

            using var document = JsonDocument.Parse(body);
            if (document.RootElement.GetProperty("choices")[0].GetProperty("message").TryGetProperty("tool_calls", out var toolCalls))
            {
                var calls = toolCalls.EnumerateArray().ToArray();
                var correct = calls.Any(call =>
                    call.TryGetProperty("function", out var function) &&
                    string.Equals(function.TryGetProperty("name", out var name) ? name.GetString() : null, "lookup_test_value", StringComparison.OrdinalIgnoreCase));
                return correct
                    ? ModelTestResult.Passed(TestCapabilityKeys.ToolCalling, "模型正确发起了 lookup_test_value 调用。", TestSource.AutoTest, stopwatch.ElapsedMilliseconds)
                    : ModelTestResult.Inconclusive(TestCapabilityKeys.ToolCalling, "返回了 tool_calls 但名称/参数不正确。", TestSource.AutoTest, stopwatch.ElapsedMilliseconds);
            }

            return ModelTestResult.Inconclusive(TestCapabilityKeys.ToolCalling,
                "API 接受 tools 参数但模型未发起 Tool Call（可能模型较弱，不能判定不支持）。", TestSource.AutoTest, stopwatch.ElapsedMilliseconds);
        }
        catch (Exception exception) { return SanitizedFailure(TestCapabilityKeys.ToolCalling, exception, stopwatch.ElapsedMilliseconds); }
    }

    private static long? TryGetReasoningTokenCount(JsonElement root)
    {
        if (!root.TryGetProperty("usage", out var usage))
        {
            return null;
        }

        if (usage.TryGetProperty("reasoning_tokens", out var direct) && direct.ValueKind == JsonValueKind.Number)
        {
            return direct.GetInt64();
        }

        if (usage.TryGetProperty("completion_tokens_details", out var details) &&
            details.TryGetProperty("reasoning_tokens", out var nested) &&
            nested.ValueKind == JsonValueKind.Number)
        {
            return nested.GetInt64();
        }

        return null;
    }

    private static string ExtractMessageText(JsonElement root)
    {
        if (!root.TryGetProperty("choices", out var choices) || choices.ValueKind != JsonValueKind.Array || choices.GetArrayLength() == 0)
        {
            return string.Empty;
        }

        if (!choices[0].TryGetProperty("message", out var message) ||
            !message.TryGetProperty("content", out var content))
        {
            return string.Empty;
        }

        if (content.ValueKind == JsonValueKind.String)
        {
            return content.GetString() ?? string.Empty;
        }

        if (content.ValueKind != JsonValueKind.Array)
        {
            return string.Empty;
        }

        return string.Join(" ", content.EnumerateArray()
            .Where(static item => item.ValueKind == JsonValueKind.Object && item.TryGetProperty("text", out _))
            .Select(static item => item.GetProperty("text").GetString() ?? string.Empty));
    }

    private static IEnumerable<string> ParseSse(string body)
        => body.Split('\n')
            .Select(static line => line.Trim())
            .Where(static line => line.StartsWith("data:", StringComparison.Ordinal) && !line.StartsWith("data: [DONE]", StringComparison.Ordinal))
            .Select(static line => line["data:".Length..].Trim());

    private static string? ExtractDeltaContent(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            if (document.RootElement.TryGetProperty("choices", out var choices) &&
                choices.GetArrayLength() > 0 &&
                choices[0].TryGetProperty("delta", out var delta) &&
                delta.TryGetProperty("content", out var content))
            {
                return content.GetString();
            }
        }
        catch (JsonException)
        {
        }

        return null;
    }

    /// <summary>提取流式 delta 中的 reasoning_content（DeepSeek/GLM 思考模式使用）。</summary>
    private static string? ExtractDeltaReasoning(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            if (document.RootElement.TryGetProperty("choices", out var choices) &&
                choices.GetArrayLength() > 0 &&
                choices[0].TryGetProperty("delta", out var delta) &&
                delta.TryGetProperty("reasoning_content", out var reasoning))
            {
                return reasoning.GetString();
            }
        }
        catch (JsonException)
        {
        }

        return null;
    }

    internal static string? OpenCodeAuthenticationFailure(Provider provider, int statusCode, string body)
    {
        if (provider.Kind is not (ProviderKind.OpenCodeZenApiKey or ProviderKind.OpenCodeGoApiKey))
        {
            return null;
        }

        var service = provider.Kind == ProviderKind.OpenCodeZenApiKey ? "Zen" : "Go";
        var errorCode = ReadOpenCodeErrorCode(body);
        if (statusCode == 426)
        {
            return $"HTTP 426：OpenCode {service} 上游要求更高版本的客户端标识，当前请求未通过兼容性检查。";
        }

        if (string.Equals(errorCode, "FreeTierError", StringComparison.OrdinalIgnoreCase))
        {
            return $"HTTP {statusCode}：OpenCode {service} 免费层拒绝了此请求。上游可能要求特定客户端标识、会话格式或请求形态；这不代表 API Key 无效。";
        }

        if (statusCode != 429 && string.Equals(errorCode, "FreeUsageLimitError", StringComparison.OrdinalIgnoreCase))
        {
            return $"HTTP {statusCode}：OpenCode {service} 免费用量或请求配额已受限，请稍后重试或检查服务状态；这不代表 API Key 无效。";
        }

        if (statusCode is 401 or 403)
        {
            return $"HTTP {statusCode}：OpenCode {service} 拒绝了 API Key。请从对应服务控制台复制专用密钥。";
        }

        return null;
    }

    internal static ModelTestResult RateLimitedTest(Provider provider, string capability, string body, long durationMilliseconds)
    {
        var limit = "请求频率或 Token 配额";
        try
        {
            using var document = JsonDocument.Parse(body);
            if (document.RootElement.ValueKind == JsonValueKind.Object)
            {
                var code = ReadOpenCodeErrorCode(body);
                if (code is not null)
                {
                    limit = code switch
                    {
                        var value when string.Equals(value, "RateLimitExceeded.EndpointTPMExceeded", StringComparison.OrdinalIgnoreCase) => "每分钟 Token 配额（TPM）",
                        var value when string.Equals(value, "RateLimitExceeded.EndpointRPMExceeded", StringComparison.OrdinalIgnoreCase) => "每分钟请求配额（RPM）",
                        var value when provider.Kind is ProviderKind.OpenCodeZenApiKey or ProviderKind.OpenCodeGoApiKey &&
                                       string.Equals(value, "FreeUsageLimitError", StringComparison.OrdinalIgnoreCase) => "OpenCode 免费模型用量或请求配额",
                        _ => limit
                    };
                }
            }
        }
        catch (JsonException)
        {
            // Only known codes are translated; arbitrary upstream bodies are never echoed.
        }

        return ModelTestResult.Inconclusive(capability,
            $"HTTP 429：上游{limit}受限。请稍后单独测试，或检查供应商控制台限额；不能据此判定模型不支持该能力。",
            TestSource.AutoTest, durationMilliseconds, "{\"httpStatus\":429,\"judge\":\"rate_limited\"}");
    }

    private static string? ReadOpenCodeErrorCode(string body)
    {
        try
        {
            using var document = JsonDocument.Parse(body);
            if (document.RootElement.ValueKind == JsonValueKind.Object)
            {
                if (TryGetStringProperty(document.RootElement, "type", out var rootType) ||
                    TryGetStringProperty(document.RootElement, "code", out rootType))
                {
                    return rootType;
                }

                if (document.RootElement.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.Object &&
                    (TryGetStringProperty(error, "type", out var type) || TryGetStringProperty(error, "code", out type)))
                {
                    return type;
                }
            }
        }
        catch (JsonException)
        {
            // Only structured error identifiers affect classification; upstream text is not echoed.
        }

        return null;
    }

    private static bool TryGetStringProperty(JsonElement element, string name, out string value)
    {
        if (element.TryGetProperty(name, out var property) && property.ValueKind == JsonValueKind.String &&
            !string.IsNullOrWhiteSpace(property.GetString()))
        {
            value = property.GetString()!;
            return true;
        }

        value = string.Empty;
        return false;
    }

    private static UpstreamProtocol GetUpstreamProtocol(Provider provider, ProviderModel model) =>
        provider.Kind switch
        {
            ProviderKind.SenseNovaResponsesApiKey => UpstreamProtocol.Responses,
            ProviderKind.SenseNovaLegacyApiKey => UpstreamProtocol.ChatCompletions,
            _ => model.ProtocolOverride ?? provider.Protocol
        };

    private async Task<(int StatusCode, string Body)> SendAsync(Provider provider, ProviderModel model, string payload, ModelTestRunState runState, CancellationToken cancellationToken)
    {
        try
        {
            var result = await SendCoreAsync(provider, model, payload, runState, cancellationToken).ConfigureAwait(false);
            if (result.StatusCode is < 200 or >= 300)
            {
                runState.Transport = ProviderTransportFailureClassifier.FromHttp(result.StatusCode, result.Body);
                runState.LastUsage = UsageTokens.Unknown;
            }
            return result;
        }
        catch (Exception exception)
        {
            runState.Transport = ProviderTransportFailureClassifier.Classify(exception, cancellationToken);
            runState.LastUsage = UsageTokens.Unknown;
            throw;
        }
    }

    private async Task<(int StatusCode, string Body)> SendCoreAsync(Provider provider, ProviderModel model, string payload, ModelTestRunState runState, CancellationToken cancellationToken)
    {
        var apiKey = await credentialResolver.GetProviderApiKeyAsync(provider.Id, cancellationToken).ConfigureAwait(false);
        if (provider.Kind is (ProviderKind.OpenCodeZenApiKey or ProviderKind.OpenCodeGoApiKey) &&
            !OpenCodeApiKeyFormat.IsSingleToken(apiKey))
        {
            throw new InvalidOperationException("已保存的 OpenCode API Key 不是单个密钥。请在供应商详情页粘贴对应服务控制台的 API Key 并保存。");
        }
        if ((model.ProtocolOverride ?? provider.Protocol) == UpstreamProtocol.OpenAiDecisions)
        {
            return await SendDecisionProbeAsync(provider, model, apiKey, runState.ExpectedCredentialRevision, cancellationToken).ConfigureAwait(false);
        }
        using var providerTimeout = CreateProviderTimeout(provider, cancellationToken);
        var requestCancellationToken = providerTimeout?.Token ?? cancellationToken;
        var baseUrl = provider.BaseUrl.TrimEnd('/');
        var protocol = GetUpstreamProtocol(provider, model);
        if (protocol == UpstreamProtocol.GoogleGemini)
        {
            using var lease = _httpClientResolver.AcquireClient(provider.NetworkOptions, ProviderHttpPurpose.ModelTest);
            var nativeClient = new OpenAiCompatibleUpstreamClient(lease.Client, credentialDispatchValidator: GetModelTestValidator(provider));
            var streaming = IsStreamingPayload(payload);
            if (streaming)
            {
                var chat = System.Text.Json.Nodes.JsonNode.Parse(payload)!.AsObject();
                chat["stream_options"] = new System.Text.Json.Nodes.JsonObject { ["include_usage"] = true };
                payload = chat.ToJsonString();
            }
            await using var native = await nativeClient.SendAsync(new UpstreamRequest(
                new Uri(provider.BaseUrl), apiKey, payload, streaming, ExecutionContext:
                new UpstreamExecutionContext(provider.Kind, provider.BaseUrl, model.UpstreamModelId, protocol,
                    AllowRetry: false, ProviderCredentialId: _providerCredentialId,
                    ProviderId: provider.Id, ProviderCredentialRevision: runState.ExpectedCredentialRevision,
                    ProviderProtocol: provider.Protocol)), requestCancellationToken).ConfigureAwait(false);
            var translated = await UpstreamResponseReader.ReadUtf8StringAsync(native.Content, requestCancellationToken).ConfigureAwait(false);
            runState.LastUsage = OpenAiUsageParser.Parse(translated);
            return (native.StatusCode, translated);
        }
        var useResponses = protocol == UpstreamProtocol.Responses;
        var useAnthropic = protocol == UpstreamProtocol.AnthropicMessages;
        var outboundPayload = useResponses
            ? OpenAiProtocolAdapter.ChatCompletionsToResponses(payload, model.UpstreamModelId)
            : useAnthropic
                ? AnthropicMessagesProtocolAdapter.ChatCompletionsToAnthropicMessages(payload, model.UpstreamModelId)
                : ProviderUpstreamRequestFactory.AdaptChatRequest(provider, payload);
        if (useResponses && CommandCodeProviderIdentity.IsCommandCode(provider))
        {
            outboundPayload = CommandCodeRequestPolicy.NormalizeResponsesRequest(outboundPayload, model.UpstreamModelId);
        }
        var candidates = provider.Kind == ProviderKind.SenseNovaLegacyApiKey
            ? new[] { ProviderUpstreamRequestFactory.ChatCompletionsEndpoint(provider).ToString() }
            : baseUrl.EndsWith("/v1", StringComparison.OrdinalIgnoreCase) || baseUrl.EndsWith("/messages", StringComparison.OrdinalIgnoreCase)
            ? new[] { (useResponses ? ProviderUpstreamRequestFactory.ResponsesEndpoint(provider) : useAnthropic ? ProviderUpstreamRequestFactory.AnthropicMessagesEndpoint(provider) : ProviderUpstreamRequestFactory.ChatCompletionsEndpoint(provider)).ToString() }
            : new[]
            {
                (useResponses ? ProviderUpstreamRequestFactory.ResponsesEndpoint(provider) : useAnthropic ? ProviderUpstreamRequestFactory.AnthropicMessagesEndpoint(provider) : ProviderUpstreamRequestFactory.ChatCompletionsEndpoint(provider)).ToString(),
                baseUrl + "/v1" + (useResponses ? "/responses" : useAnthropic ? "/messages" : "/chat/completions")
            };

        foreach (var candidate in candidates)
        {
            if (GetModelTestValidator(provider) is { } dispatchValidator)
            {
                var invalidCode = await dispatchValidator.ValidateAsync(
                    provider.Kind, provider.Id, _providerCredentialId, apiKey, provider.BaseUrl,
                    provider.Protocol, expectedCredentialRevision: runState.ExpectedCredentialRevision, cancellationToken: requestCancellationToken).ConfigureAwait(false);
                if (invalidCode is not null)
                    return (503, JsonSerializer.Serialize(new { error = new { message = "The selected provider credential is no longer available.", code = invalidCode } }));
            }

            using var request = new HttpRequestMessage(HttpMethod.Post, candidate);
            if (useAnthropic)
            {
                request.Headers.TryAddWithoutValidation("x-api-key", apiKey);
                AddHeaders(request, ProviderUpstreamRequestFactory.AnthropicHeaders(provider, null, Guid.NewGuid().ToString("N"), preserveDownstreamVersion: false, streaming: IsStreamingPayload(outboundPayload)));
            }
            else
            {
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
                ApplyProviderHeaders(request, provider, outboundPayload);
            }
            if ((useResponses || useAnthropic) && IsStreamingPayload(outboundPayload))
            {
                request.Headers.Accept.Add(new System.Net.Http.Headers.MediaTypeWithQualityHeaderValue("text/event-stream"));
            }

            request.Content = new StringContent(outboundPayload, Encoding.UTF8, "application/json");
            if (_currentPayloadCapture.Value is { } payloadCapture)
            {
                payloadCapture.Request = outboundPayload;
            }
            using var clientLease = _httpClientResolver.AcquireClient(provider.NetworkOptions, ProviderHttpPurpose.ModelTest);
            using var response = await clientLease.Client.SendAsync(request, requestCancellationToken).ConfigureAwait(false);
            var body = await response.Content.ReadAsStringAsync(requestCancellationToken).ConfigureAwait(false);
            if (_currentPayloadCapture.Value is { } responseCapture)
            {
                responseCapture.Response = body;
            }
            var statusCode = (int)response.StatusCode;
            var success = response.IsSuccessStatusCode;
            if (success || candidate == candidates[^1])
            {
                if (success && useResponses)
                {
                    body = IsStreamingPayload(outboundPayload)
                        ? await ConvertResponsesStreamToChatAsync(body, model.UpstreamModelId, requestCancellationToken).ConfigureAwait(false)
                        : OpenAiProtocolAdapter.ResponsesToChatCompletions(body, model.UpstreamModelId);
                }
                else if (success && useAnthropic)
                {
                    body = IsStreamingPayload(outboundPayload)
                        ? AnthropicMessagesProtocolAdapter.AnthropicMessagesStreamToChatCompletions(body, model.UpstreamModelId)
                        : AnthropicMessagesProtocolAdapter.AnthropicMessagesToChatCompletions(body, model.UpstreamModelId);
                }
                else if (success && provider.Kind == ProviderKind.SenseNovaLegacyApiKey)
                {
                    body = IsStreamingPayload(outboundPayload)
                        ? await AdaptSenseNovaLegacyStreamAsync(body, requestCancellationToken).ConfigureAwait(false)
                        : SenseNovaLegacyChatAdapter.AdaptResponse(body);
                }

                // 解析 usage 供记账（v0.8.5：统计页 Token/成本可见测试消耗）。
                runState.LastUsage = OpenAiUsageParser.Parse(body);
                return (statusCode, body);
            }
        }

        throw new InvalidOperationException("无法构造上游请求地址。");
    }

    private async Task<(int StatusCode, string Body)> SendDecisionProbeAsync(
        Provider provider,
        ProviderModel model,
        string apiKey,
        int? expectedCredentialRevision,
        CancellationToken cancellationToken)
    {
        var systemOneRequest = JsonSerializer.Serialize(new
        {
            model = model.UpstreamModelId,
            state = new { value = "blue" },
            questions = new
            {
                color = new
                {
                    type = "choice",
                    instructions = "Choose the color in value.",
                    criteria = new { blue = "Blue", red = "Red" }
                }
            }
        });
        var payload = InspirationPriorityDecisionRequestBuilder.BuildOpenAiDecisionsJson(systemOneRequest, model.UpstreamModelId);
        if (GetModelTestValidator(provider) is { } dispatchValidator)
        {
            var invalidCode = await dispatchValidator.ValidateAsync(
                provider.Kind, provider.Id, _providerCredentialId, apiKey, provider.BaseUrl,
                provider.Protocol, expectedCredentialRevision, cancellationToken).ConfigureAwait(false);
            if (invalidCode is not null)
                return (503, JsonSerializer.Serialize(new { error = new { message = "The selected provider credential is no longer available.", code = invalidCode } }));
        }
        using var request = new HttpRequestMessage(HttpMethod.Post, ProviderUpstreamRequestFactory.DecisionsEndpoint(provider));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
        ApplyProviderHeaders(request, provider, payload);
        request.Content = new StringContent(payload, Encoding.UTF8, "application/json");
        using var providerTimeout = CreateProviderTimeout(provider, cancellationToken);
        using var clientLease = _httpClientResolver.AcquireClient(provider.NetworkOptions, ProviderHttpPurpose.ModelTest);
        using var response = await clientLease.Client.SendAsync(request, providerTimeout?.Token ?? cancellationToken).ConfigureAwait(false);
        var body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
        return ((int)response.StatusCode, body);
    }

    private static void ApplyProviderHeaders(HttpRequestMessage request, Provider provider, string requestJson)
    {
        var testSession = "model-test-" + Guid.NewGuid().ToString("N");
        var headers = ProviderUpstreamRequestFactory.UpstreamHeaders(
            provider,
            incomingHeaders: null,
            requestId: Guid.NewGuid().ToString("N"),
            rawJson: requestJson,
            sessionIdOverride: testSession);
        AddHeaders(request, headers);
    }

    private sealed class ModelTestPayloadCapture
    {
        public string? Request { get; set; }
        public string? Response { get; set; }
    }

    private static void AppendRawUpstreamEvent(StringBuilder builder, ServerSentEvent upstreamEvent)
    {
        if (upstreamEvent.Event is { Length: > 0 } eventName)
        {
            AppendCappedSseLine(builder, "event: " + eventName);
        }
        if (upstreamEvent.Id is { Length: > 0 } id)
        {
            AppendCappedSseLine(builder, "id: " + id);
        }
        foreach (var dataLine in upstreamEvent.Data.Split('\n'))
        {
            AppendCappedSseLine(builder, "data: " + dataLine);
        }
        AppendCappedSseLine(builder, string.Empty);
    }

    private static void AppendCappedSseLine(StringBuilder builder, string line)
    {
        const int captureLimit = 8193;
        if (builder.Length >= captureLimit)
        {
            return;
        }

        var remaining = captureLimit - builder.Length;
        if (line.Length + 1 <= remaining)
        {
            builder.Append(line).Append('\n');
            return;
        }

        builder.Append(line.AsSpan(0, Math.Max(0, remaining - 1))).Append('\n');
    }

    private static void AppendRawResponseLine(StringBuilder builder, string line)
    {
        const int captureLimit = 8193;
        if (builder.Length >= captureLimit)
        {
            return;
        }

        var remaining = captureLimit - builder.Length;
        builder.Append(line.AsSpan(0, Math.Min(line.Length, remaining)));
        if (builder.Length < captureLimit)
        {
            builder.Append('\n');
        }
    }

    private static void AddHeaders(HttpRequestMessage request, IReadOnlyDictionary<string, string>? headers)
    {
        if (headers is null) return;
        foreach (var header in headers) request.Headers.TryAddWithoutValidation(header.Key, header.Value);
    }

    private static async Task<string> AdaptSenseNovaLegacyStreamAsync(string body, CancellationToken cancellationToken)
    {
        using var input = new MemoryStream(Encoding.UTF8.GetBytes(body));
        var output = new StringBuilder(body.Length);
        await foreach (var upstreamEvent in ServerSentEvents.ReadAsync(input, cancellationToken).ConfigureAwait(false))
        {
            if (!string.IsNullOrEmpty(upstreamEvent.Event)) output.Append("event: ").Append(upstreamEvent.Event).Append('\n');
            if (!string.IsNullOrEmpty(upstreamEvent.Id)) output.Append("id: ").Append(upstreamEvent.Id).Append('\n');
            var adaptedData = SenseNovaLegacyChatAdapter.AdaptStreamingData(upstreamEvent.Data);
            foreach (var line in adaptedData.Split('\n')) output.Append("data: ").Append(line).Append('\n');
            output.Append('\n');
        }

        return output.ToString();
    }

    private static bool IsStreamingPayload(string payload)
    {
        try
        {
            using var document = JsonDocument.Parse(payload);
            return document.RootElement.TryGetProperty("stream", out var stream) && stream.ValueKind == JsonValueKind.True;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static async Task<string> ConvertResponsesStreamToChatAsync(string body, string model, CancellationToken cancellationToken)
    {
        var adapter = new ResponsesChatCompletionStreamAdapter(model);
        using var input = new MemoryStream(Encoding.UTF8.GetBytes(body));
        var output = new StringBuilder();

        foreach (var item in adapter.Start())
        {
            AppendSse(output, item);
        }

        await foreach (var upstreamEvent in ServerSentEvents.ReadAsync(input, cancellationToken))
        {
            foreach (var item in adapter.Convert(upstreamEvent))
            {
                AppendSse(output, item);
            }
        }

        foreach (var item in adapter.Complete())
        {
            AppendSse(output, item);
        }

        return output.ToString();
    }

    private static void AppendSse(StringBuilder output, ServerSentEvent item)
    {
        if (!string.IsNullOrEmpty(item.Event)) output.Append("event: ").Append(item.Event).Append('\n');
        if (!string.IsNullOrEmpty(item.Id)) output.Append("id: ").Append(item.Id).Append('\n');
        foreach (var line in item.Data.Split('\n')) output.Append("data: ").Append(line).Append('\n');
        output.Append('\n');
    }

    private async Task<ModelTestResult> TestVisionAsync(Provider provider, ProviderModel model, ModelTestRunState runState, CancellationToken cancellationToken)
    {
        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            var imageData = VisionTestImage.BlueCircleRedTriangle();
            var payload = JsonSerializer.Serialize(new
            {
                model = model.UpstreamModelId,
                messages = new object[]
                {
                    new
                    {
                        role = "user",
                        content = new object[]
                        {
                            new { type = "text", text = "请读取图片并回答：左侧是蓝色圆形，右侧是红色三角形。请只返回 BLUE_CIRCLE_RED_TRIANGLE；如果你无法读取图片则返回 IMAGE_UNREADABLE。不要根据文字猜测。" },
                            new { type = "image_url", image_url = new { url = "data:image/png;base64," + imageData } }
                        }
                    }
                },
                stream = false
            });
            var (statusCode, body) = await SendAsync(provider, model, payload, runState, cancellationToken).ConfigureAwait(false);
            if (statusCode is < 200 or >= 300)
            {
                if (statusCode == 429)
                {
                    var providerFailure = OpenCodeAuthenticationFailure(provider, statusCode, body);
                    if (providerFailure is not null)
                    {
                        return ModelTestResult.Inconclusive(TestCapabilityKeys.Vision, providerFailure,
                            TestSource.AutoTest, stopwatch.ElapsedMilliseconds);
                    }
                    return RateLimitedTest(provider, TestCapabilityKeys.Vision, body, stopwatch.ElapsedMilliseconds);
                }
                return ModelTestResult.Inconclusive(TestCapabilityKeys.Vision,
                    OpenCodeAuthenticationFailure(provider, statusCode, body) ?? $"HTTP {statusCode}：API 可能不接受图像输入。",
                    TestSource.AutoTest, stopwatch.ElapsedMilliseconds);
            }

            using var document = JsonDocument.Parse(body);
            var answer = ExtractMessageText(document.RootElement);
            var normalizedAnswer = answer.Trim();
            var accepted = new[] { "BLUE_CIRCLE_RED_TRIANGLE", "\u84dd\u8272\u5706\u5f62", "\u84dd\u8272\u5706\u548c\u7ea2\u8272\u4e09\u89d2\u5f62", "blue circle", "blue round", "circle.*triangle" };
            if (accepted.Any(keyword => normalizedAnswer.Contains(keyword, StringComparison.OrdinalIgnoreCase)) ||
                (normalizedAnswer.Contains("circle", StringComparison.OrdinalIgnoreCase) && normalizedAnswer.Contains("triangle", StringComparison.OrdinalIgnoreCase)))
            {
                return ModelTestResult.Passed(TestCapabilityKeys.Vision, "识别出蓝色圆形和红色三角形。", TestSource.AutoTest, stopwatch.ElapsedMilliseconds,
                    "{\"judge\":\"blue_circle\",\"answerChars\":" + normalizedAnswer.Length + "}");
            }

            if (normalizedAnswer.Contains("IMAGE_UNREADABLE", StringComparison.OrdinalIgnoreCase) ||
                normalizedAnswer.Contains("\u65e0\u6cd5", StringComparison.Ordinal) ||
                normalizedAnswer.Contains("\u4e0d\u80fd", StringComparison.Ordinal) ||
                normalizedAnswer.Contains("can't", StringComparison.OrdinalIgnoreCase) ||
                normalizedAnswer.Contains("cannot", StringComparison.OrdinalIgnoreCase))
            {
                return ModelTestResult.Inconclusive(TestCapabilityKeys.Vision, "接口接受了图片请求，但模型明确表示无法读取图片。", TestSource.AutoTest, stopwatch.ElapsedMilliseconds,
                    "{\"judge\":\"image_unreadable\"}");
            }

            if (normalizedAnswer.Length == 0)
            {
                if (document.RootElement.TryGetProperty("choices", out var choices) && choices.ValueKind == JsonValueKind.Array &&
                    choices.GetArrayLength() > 0 && choices[0].TryGetProperty("finish_reason", out var finishReason) &&
                    finishReason.ValueKind == JsonValueKind.String && finishReason.GetString() == "length")
                {
                    return ModelTestResult.Inconclusive(TestCapabilityKeys.Vision,
                        "输出截断（finish_reason=length），未生成可判断的视觉答案；不能据此判定不支持图片。",
                        TestSource.AutoTest, stopwatch.ElapsedMilliseconds, "{\"judge\":\"output_truncated\"}");
                }
                return ModelTestResult.Inconclusive(TestCapabilityKeys.Vision, "接口成功但没有返回可判断的视觉文本。", TestSource.AutoTest, stopwatch.ElapsedMilliseconds,
                    "{\"judge\":\"empty\"}");
            }

            return ModelTestResult.Inconclusive(TestCapabilityKeys.Vision,
                "接口成功，但回答未包含预期的蓝色圆形判断：" + normalizedAnswer[..Math.Min(normalizedAnswer.Length, 100)], TestSource.AutoTest, stopwatch.ElapsedMilliseconds,
                "{\"judge\":\"unrecognized\",\"answerChars\":" + normalizedAnswer.Length + "}");
        }
        catch (Exception exception) { return SanitizedFailure(TestCapabilityKeys.Vision, exception, stopwatch.ElapsedMilliseconds); }
    }

    private async Task<ModelTestResult> TestVideoAsync(Provider provider, ProviderModel model, ModelTestRunState runState, CancellationToken cancellationToken)
    {
        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            var payload = BuildVideoTestRequest(provider, model);
            var (statusCode, body) = await SendAsync(provider, model, payload, runState, cancellationToken).ConfigureAwait(false);
            if (statusCode is < 200 or >= 300)
            {
                return ModelTestResult.Inconclusive(
                    TestCapabilityKeys.Video,
                    $"HTTP {statusCode}：上游可能不支持 video_url 输入。",
                    TestSource.AutoTest,
                    stopwatch.ElapsedMilliseconds,
                    $"{{\"statusCode\":{statusCode},\"assetBytes\":{VideoTestAsset.ByteLength}}}");
            }

            using var document = JsonDocument.Parse(body);
            var answer = document.RootElement.GetProperty("choices")[0]
                .GetProperty("message")
                .GetProperty("content")
                .GetString() ?? string.Empty;
            var normalized = answer.Trim();
            if (normalized.Equals("VIDEO_UNREADABLE", StringComparison.OrdinalIgnoreCase))
            {
                return ModelTestResult.Inconclusive(
                    TestCapabilityKeys.Video,
                    "请求被接受，但模型报告无法读取视频帧。",
                    TestSource.AutoTest,
                    stopwatch.ElapsedMilliseconds,
                    $"{{\"statusCode\":{statusCode},\"assetBytes\":{VideoTestAsset.ByteLength},\"judge\":\"unreadable\"}}");
            }

            return ModelTestResult.Inconclusive(
                TestCapabilityKeys.Video,
                "视频请求已被上游接受；此探针仅验证传输接受，模型自述不能证明读取了画面或音轨。",
                TestSource.AutoTest,
                stopwatch.ElapsedMilliseconds,
                $"{{\"statusCode\":{statusCode},\"assetBytes\":{VideoTestAsset.ByteLength},\"judge\":\"transport_accepted_visual_unverified\"}}");
        }
        catch (OperationCanceledException)
        {
            return ModelTestResult.Inconclusive(
                TestCapabilityKeys.Video,
                "视频测试超时或被取消。",
                TestSource.AutoTest,
                stopwatch.ElapsedMilliseconds);
        }
        catch (Exception exception) { return SanitizedFailure(TestCapabilityKeys.Video, exception, stopwatch.ElapsedMilliseconds); }
    }

    internal static string BuildVideoTestRequest(Provider provider, ProviderModel model)
    {
        ArgumentNullException.ThrowIfNull(provider);
        ArgumentNullException.ThrowIfNull(model);

        var isQwenOmni = provider.Kind == ProviderKind.OpenAiCompatibleApiKey &&
            VideoAnalysisRequestBuilder.IsAlibabaModelStudioEndpoint(provider) &&
            string.Equals(model.ModelId, "qwen3.8-omni-flash", StringComparison.OrdinalIgnoreCase);
        var videoUrl = isQwenOmni
            ? VideoAnalysisRequestBuilder.ToQwenVideoUrl(VideoTestAsset.DataUrl)
            : VideoTestAsset.DataUrl;
        var payload = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["model"] = model.UpstreamModelId,
            ["messages"] = new object[]
            {
                new
                {
                    role = "user",
                    content = new object[]
                    {
                        new
                        {
                            type = "text",
                            text = "请读取这段视频。若能读取到至少一帧画面，请回复 VIDEO_FRAME_READ；若无法读取视频，请回复 VIDEO_UNREADABLE。不要只根据这段文字猜测。"
                        },
                        new
                        {
                            type = "video_url",
                            video_url = new { url = videoUrl }
                        }
                    }
                }
            },
            ["stream"] = false
        };
        if (isQwenOmni)
        {
            payload["modalities"] = new[] { "text" };
            payload["reasoning_effort"] = "none";
        }

        return JsonSerializer.Serialize(payload);
    }

    private async Task<ModelTestResult> TestContextLimitAsync(Provider provider, ProviderModel model, ModelTestRunState runState, CancellationToken cancellationToken)
    {
        // 从大到小测试：1M → 512K → ... → 8K。首次成功即为 Maximum Context Tier。
        long[] tiers = [1_000_000, 512_000, 256_000, 128_000, 64_000, 32_000, 16_000, 8_000];
        var lastContextError = 0L;
        foreach (var tier in tiers)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var stopwatch = System.Diagnostics.Stopwatch.StartNew();
            var payload = JsonSerializer.Serialize(new
            {
                model = model.UpstreamModelId,
                messages = new[] { new { role = "user", content = "重复以下内容：" + new string('a', checked((int)Math.Min(tier * 4, 16_000_000))) } },
                max_tokens = 4,
                stream = false
            });
            var (statusCode, body) = await SendAsync(provider, model, payload, runState, cancellationToken).ConfigureAwait(false);
            if (statusCode is >= 200 and < 300)
            {
                var metric = "{\"contextTier\":" + tier + "}";
                return ModelTestResult.Passed(TestCapabilityKeys.ContextLimit,
                    $"Maximum Context Tier ≥ {FormatTier(tier)}（更大档位返回上下文超限）。", TestSource.AutoTest, stopwatch.ElapsedMilliseconds, metric);
            }

            if (IsContextLengthError(statusCode, body))
            {
                lastContextError = tier;
                continue;
            }

            return ModelTestResult.Inconclusive(TestCapabilityKeys.ContextLimit,
                $"HTTP {statusCode}：非上下文超限错误，无法判断上限。", TestSource.AutoTest, stopwatch.ElapsedMilliseconds);
        }

        return ModelTestResult.Failed(TestCapabilityKeys.ContextLimit,
            lastContextError > 0 ? $"最小档 8K 仍返回上下文超限。" : "所有档位均失败。", TestSource.AutoTest);
    }

    /// <summary>
    /// Context Attention Test（设计指标 §35）：在长上下文 5 个位置（开头/25%/50%/75%/末尾）
    /// 插入已知随机标记，最后要求模型提取全部标记。得分反映模型对长上下文的"实际利用能力"；
    /// 与 Context Limit（"能塞多少"）相互独立，Attention 低不影响 Context Limit 结论。
    /// </summary>
    private async Task<ModelTestResult> TestContextAttentionAsync(Provider provider, ProviderModel model, ModelTestRunState runState, CancellationToken cancellationToken)
    {
        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            // 长上下文规模：约 32K tokens（128K 字符填充），5 个标记均匀分布。
            var markers = new[]
            {
                new { token = "GWTOK-START", value = "42" },
                new { token = "GWTOK-P25", value = "17" },
                new { token = "GWTOK-MID", value = "88" },
                new { token = "GWTOK-P75", value = "5" },
                new { token = "GWTOK-END", value = "99" }
            };
            var filler = new string('x', 128_000);
            var builder = new StringBuilder(filler.Length + 256);
            var step = filler.Length / (markers.Length + 1);
            for (var index = 0; index < markers.Length; index++)
            {
                builder.Append(filler, index * step, step);
                builder.Append("\n[").Append(markers[index].token).Append(" 的值是 ").Append(markers[index].value).Append("]\n");
            }

            builder.Append(filler, markers.Length * step, filler.Length - markers.Length * step);
            var payload = JsonSerializer.Serialize(new
            {
                model = model.UpstreamModelId,
                messages = new[]
                {
                    new { role = "user", content = builder.ToString() },
                    new { role = "user", content = "从上面的内容中找出所有形如 [GWTOK-xxx 的值是 yyy] 的标记。只输出每一行的 标记=值，不要解释。" }
                },
                max_tokens = 256,
                stream = false
            });
            var (statusCode, body) = await SendAsync(provider, model, payload, runState, cancellationToken).ConfigureAwait(false);
            if (statusCode is < 200 or >= 300)
            {
                return ModelTestResult.Inconclusive(TestCapabilityKeys.ContextAttention,
                    $"HTTP {statusCode}：长上下文请求被拒绝，无法测试注意力。", TestSource.AutoTest, stopwatch.ElapsedMilliseconds);
            }

            using var document = JsonDocument.Parse(body);
            var answer = document.RootElement.GetProperty("choices")[0].GetProperty("message").GetProperty("content").GetString() ?? string.Empty;
            var hits = markers.Select(marker => answer.Contains(marker.token, StringComparison.OrdinalIgnoreCase)).ToArray();
            var score = hits.Count(static hit => hit);
            var positions = new Dictionary<string, bool>
            {
                ["start"] = hits[0], ["p25"] = hits[1], ["mid"] = hits[2], ["p75"] = hits[3], ["end"] = hits[4]
            };
            var metric = JsonSerializer.Serialize(new { retrievalScore = score, positions });
            var detail = "Retrieval：" + string.Join(" ", new[]
            {
                hits[0] ? "Start ✓" : "Start ✗",
                hits[1] ? "25% ✓" : "25% ✗",
                hits[2] ? "Mid ✓" : "Mid ✗",
                hits[3] ? "75% ✓" : "75% ✗",
                hits[4] ? "End ✓" : "End ✗"
            }) + $" —— {score}/5";
            return score switch
            {
                5 => ModelTestResult.Passed(TestCapabilityKeys.ContextAttention, detail + "（长上下文利用良好，与 Context Limit 相互独立）。", TestSource.AutoTest, stopwatch.ElapsedMilliseconds, metric),
                >= 3 => ModelTestResult.Passed(TestCapabilityKeys.ContextAttention, detail + "（Attention 一般：上下文可读但部分位置被忽略）。", TestSource.AutoTest, stopwatch.ElapsedMilliseconds, metric),
                >= 1 => ModelTestResult.Inconclusive(TestCapabilityKeys.ContextAttention, detail + "（仅个别位置可检索，模型对长上下文的利用能力弱）。", TestSource.AutoTest, stopwatch.ElapsedMilliseconds, metric),
                _ => ModelTestResult.Failed(TestCapabilityKeys.ContextAttention, detail + "（模型无法从长上下文中提取任何标记）。", TestSource.AutoTest, stopwatch.ElapsedMilliseconds, metric)
            };
        }
        catch (Exception exception) { return SanitizedFailure(TestCapabilityKeys.ContextAttention, exception, stopwatch.ElapsedMilliseconds); }
    }

    private async Task<ModelTestResult> TestCacheAsync(Provider provider, ProviderModel model, ModelTestRunState runState, CancellationToken cancellationToken)
    {
        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            var prefix = "稳定前缀缓存测试内容。" + new string('x', 2048) + " ";
            long? firstCached = null;
            long? secondCached = null;
            for (var run = 0; run < 2; run++)
            {
                var payload = JsonSerializer.Serialize(new
                {
                    model = model.UpstreamModelId,
                    messages = new[] { new { role = "user", content = prefix + "第" + run + "次：只回答 ok" } },
                    max_tokens = 4,
                    stream = false
                });
                var (statusCode, body) = await SendAsync(provider, model, payload, runState, cancellationToken).ConfigureAwait(false);
                if (statusCode is < 200 or >= 300)
                {
                    return ModelTestResult.Inconclusive(TestCapabilityKeys.PromptCache, $"HTTP {statusCode}：无法完成缓存测试。", TestSource.AutoTest, stopwatch.ElapsedMilliseconds);
                }

                using var document = JsonDocument.Parse(body);
                var cached = document.RootElement.TryGetProperty("usage", out var usage) &&
                    usage.TryGetProperty("prompt_tokens_details", out var details) &&
                    details.TryGetProperty("cached_tokens", out var cachedTokens)
                        ? cachedTokens.GetInt64()
                        : (long?)null;
                if (run == 0)
                {
                    firstCached = cached;
                }
                else
                {
                    secondCached = cached;
                }
            }

            if (firstCached is null && secondCached is null)
            {
                return ModelTestResult.Inconclusive(TestCapabilityKeys.PromptCache, "响应未返回 cached_tokens 字段。", TestSource.AutoTest, stopwatch.ElapsedMilliseconds);
            }

            var hitRatio = secondCached is > 0 ? "缓存命中（第二次 cached_tokens > 0）" : "两次均无缓存命中";
            var metric = "{\"firstCached\":" + (firstCached?.ToString() ?? "null") + ",\"secondCached\":" + (secondCached?.ToString() ?? "null") + "}";
            return ModelTestResult.Passed(TestCapabilityKeys.PromptCache, hitRatio + "。", TestSource.AutoTest, stopwatch.ElapsedMilliseconds, metric);
        }
        catch (Exception exception) { return SanitizedFailure(TestCapabilityKeys.PromptCache, exception, stopwatch.ElapsedMilliseconds); }
    }

    private async Task<ModelTestResult> TestPerformanceAsync(Provider provider, ProviderModel model, string key, ModelTestRunState runState, CancellationToken cancellationToken)
    {
        // 成本优化（v0.8.6）：TTFT 跑 3 轮并缓存；TokenSpeed 直接复用 TTFT 的
        // 同一次流式测量数据（不再发请求）——"从前项测试一起记录"。
        const int runs = 3;
        IReadOnlyList<(long TtftMs, double TokensPerSecond)> samples;
        string sourceNote;
        if (key == TestCapabilityKeys.TokenSpeed && runState.PerformanceSamples is { Count: > 0 } cached)
        {
            samples = cached;
            sourceNote = $"（复用 TTFT 测量数据）";
        }
        else
        {
            var measured = new List<(long TtftMs, double TokensPerSecond)>();
            for (var run = 0; run < runs; run++)
            {
                var result = await MeasureOneRunAsync(provider, model, runState.ExpectedCredentialRevision, cancellationToken).ConfigureAwait(false);
                if (result is null)
                {
                    continue;
                }

                measured.Add((result.Value.TtftMs, result.Value.TokensPerSecond));
            }

            samples = measured;
            sourceNote = key == TestCapabilityKeys.Ttft ? "" : $"（{runs} 轮）";
            if (key == TestCapabilityKeys.Ttft)
            {
                runState.PerformanceSamples = measured;
            }
        }

        if (samples.Count == 0)
        {
            return ModelTestResult.Failed(key, "所有运行均失败，无法测量性能。", TestSource.AutoTest);
        }

        var ttftSamples = samples.Select(static s => s.TtftMs).ToArray();
        var speedSamples = samples.Select(static s => s.TokensPerSecond).ToArray();
        var medianTtft = Median(ttftSamples);
        var medianSpeed = Median(speedSamples);
        var metric = "{\"ttftMs\":" + medianTtft + ",\"tokensPerSecond\":" + medianSpeed.ToString("F1") + "}";
        if (key == TestCapabilityKeys.Ttft)
        {
            // 单位 ms → s（v0.8.5）。
            var ttftSeconds = medianTtft / 1000.0;
            return ModelTestResult.Passed(TestCapabilityKeys.Ttft, $"TTFT {ttftSeconds:F3} s（{runs} 轮）。", TestSource.AutoTest, null, metric);
        }

        return ModelTestResult.Passed(TestCapabilityKeys.TokenSpeed, $"Token 速度中位数 {medianSpeed:F1} tok/s{sourceNote}。", TestSource.AutoTest, null, metric);
    }

    private async Task<(long TtftMs, double TokensPerSecond)?> MeasureOneRunAsync(Provider provider, ProviderModel model, int? expectedCredentialRevision, CancellationToken cancellationToken)
    {
        try
        {
            var payload = JsonSerializer.Serialize(new
            {
                model = model.UpstreamModelId,
                messages = new[] { new { role = "user", content = "请用 3 句话介绍你自己。" } },
                max_tokens = 128,
                stream = true
            });
            var protocol = GetUpstreamProtocol(provider, model);
            var useResponses = protocol == UpstreamProtocol.Responses;
            var useAnthropic = protocol == UpstreamProtocol.AnthropicMessages;
            payload = useResponses
                ? OpenAiProtocolAdapter.ChatCompletionsToResponses(payload, model.UpstreamModelId)
                : useAnthropic
                    ? AnthropicMessagesProtocolAdapter.ChatCompletionsToAnthropicMessages(payload, model.UpstreamModelId)
                    : ProviderUpstreamRequestFactory.AdaptChatRequest(provider, payload);
            var apiKey = await credentialResolver.GetProviderApiKeyAsync(provider.Id, cancellationToken).ConfigureAwait(false);
            var baseUrl = provider.BaseUrl.TrimEnd('/');
            var endpoints = provider.Kind == ProviderKind.SenseNovaLegacyApiKey
                ? new[] { ProviderUpstreamRequestFactory.ChatCompletionsEndpoint(provider).ToString() }
                : baseUrl.EndsWith("/v1", StringComparison.OrdinalIgnoreCase) || baseUrl.EndsWith("/messages", StringComparison.OrdinalIgnoreCase)
                ? new[] { (useResponses ? ProviderUpstreamRequestFactory.ResponsesEndpoint(provider) : useAnthropic ? ProviderUpstreamRequestFactory.AnthropicMessagesEndpoint(provider) : ProviderUpstreamRequestFactory.ChatCompletionsEndpoint(provider)).ToString() }
                : new[]
                {
                    (useResponses ? ProviderUpstreamRequestFactory.ResponsesEndpoint(provider) : useAnthropic ? ProviderUpstreamRequestFactory.AnthropicMessagesEndpoint(provider) : ProviderUpstreamRequestFactory.ChatCompletionsEndpoint(provider)).ToString(),
                    baseUrl + "/v1" + (useResponses ? "/responses" : useAnthropic ? "/messages" : "/chat/completions")
                };
            using var providerTimeout = CreateProviderTimeout(provider, cancellationToken);
            var requestCancellationToken = providerTimeout?.Token ?? cancellationToken;
            using var clientLease = _httpClientResolver.AcquireClient(provider.NetworkOptions, ProviderHttpPurpose.ModelTest);
            HttpResponseMessage? response = null;
            foreach (var endpoint in endpoints)
            {
                if (GetModelTestValidator(provider) is { } dispatchValidator)
                {
                    var invalidCode = await dispatchValidator.ValidateAsync(provider.Kind, provider.Id,
                        _providerCredentialId, apiKey, provider.BaseUrl, provider.Protocol,
                        expectedCredentialRevision, requestCancellationToken).ConfigureAwait(false);
                    if (invalidCode is not null)
                        return null;
                }
                using var request = new HttpRequestMessage(HttpMethod.Post, endpoint);
                if (useAnthropic)
                {
                    request.Headers.TryAddWithoutValidation("x-api-key", apiKey);
                    AddHeaders(request, ProviderUpstreamRequestFactory.AnthropicHeaders(provider, null, Guid.NewGuid().ToString("N"), preserveDownstreamVersion: false, streaming: true));
                }
                else
                {
                    request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
                    ApplyProviderHeaders(request, provider, payload);
                    if (useResponses) request.Headers.Accept.Add(new System.Net.Http.Headers.MediaTypeWithQualityHeaderValue("text/event-stream"));
                }
                request.Content = new StringContent(payload, Encoding.UTF8, "application/json");
                if (_currentPayloadCapture.Value is { } payloadCapture)
                {
                    payloadCapture.Request = payload;
                }
                response = await clientLease.Client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, requestCancellationToken).ConfigureAwait(false);
                if (response.IsSuccessStatusCode ||
                    ((int)response.StatusCode is not (StatusCodes.Status404NotFound or StatusCodes.Status405MethodNotAllowed)) ||
                    endpoint == endpoints[^1])
                {
                    break;
                }

                response.Dispose();
                response = null;
            }

            if (response is null)
            {
                return null;
            }

            using var responseLease = response;
            if (!response.IsSuccessStatusCode)
            {
                return null;
            }

            var totalStopwatch = System.Diagnostics.Stopwatch.StartNew();
            long? firstContentMs = null;
            long outputTokens = 0;
            var rawResponse = new StringBuilder(8193);
            using var stream = await response.Content.ReadAsStreamAsync(requestCancellationToken).ConfigureAwait(false);
            if (useResponses || useAnthropic)
            {
                await foreach (var upstreamEvent in ServerSentEvents.ReadAsync(stream, requestCancellationToken).ConfigureAwait(false))
                {
                    AppendRawUpstreamEvent(rawResponse, upstreamEvent);
                    var text = useResponses
                        ? ExtractResponsesDeltaContent(upstreamEvent.Data)
                        : ExtractAnthropicDeltaText(upstreamEvent);
                    if (text is { Length: > 0 })
                    {
                        firstContentMs ??= totalStopwatch.ElapsedMilliseconds;
                        outputTokens += Math.Max(1, text.Length / 4);
                    }
                }
            }
            else
            {
                using var reader = new StreamReader(stream, Encoding.UTF8);
                while (await reader.ReadLineAsync(requestCancellationToken).ConfigureAwait(false) is { } line)
                {
                    AppendRawResponseLine(rawResponse, line);
                    line = line.Trim();
                    if (!line.StartsWith("data:", StringComparison.Ordinal) || line.StartsWith("data: [DONE]", StringComparison.Ordinal))
                    {
                        continue;
                    }

                    line = ProviderUpstreamRequestFactory.AdaptChatStreamingData(provider, line);
                    var data = line.StartsWith("data:", StringComparison.Ordinal) ? line["data:".Length..].Trim() : line;
                    var delta = ExtractDeltaContent(data);
                    if (delta is { Length: > 0 })
                    {
                        firstContentMs ??= totalStopwatch.ElapsedMilliseconds;
                        outputTokens += Math.Max(1, delta.Length / 4);
                    }
                }
            }

            totalStopwatch.Stop();
            if (_currentPayloadCapture.Value is { } performanceCapture)
            {
                performanceCapture.Response = ModelTestResult.TruncatePayload(rawResponse.ToString());
            }
            var ttft = firstContentMs ?? totalStopwatch.ElapsedMilliseconds;
            var generationMs = Math.Max(1, totalStopwatch.ElapsedMilliseconds - ttft);
            return (ttft, outputTokens * 1000.0 / generationMs);
        }
        catch
        {
            return null;
        }
    }

    private static bool IsContextLengthError(int statusCode, string body)
        => statusCode == 400 &&
           (body.Contains("context", StringComparison.OrdinalIgnoreCase) ||
            body.Contains("maximum context", StringComparison.OrdinalIgnoreCase) ||
            body.Contains("token", StringComparison.OrdinalIgnoreCase) ||
            body.Contains("length", StringComparison.OrdinalIgnoreCase));

    private static string? ExtractResponsesDeltaContent(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            return root.TryGetProperty("type", out var type) && type.GetString() == "response.output_text.delta" &&
                   root.TryGetProperty("delta", out var delta) && delta.ValueKind == JsonValueKind.String
                ? delta.GetString()
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string? ExtractAnthropicDeltaText(ServerSentEvent item)
    {
        if (!string.Equals(item.Event, "content_block_delta", StringComparison.Ordinal)) return null;
        try
        {
            var root = JsonNode.Parse(item.Data) as JsonObject;
            return root?["delta"]?["type"]?.GetValue<string>() == "text_delta"
                ? root["delta"]?["text"]?.GetValue<string>()
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static CancellationTokenSource? CreateProviderTimeout(Provider provider, CancellationToken cancellationToken)
    {
        if (UpstreamRequestTimeoutPolicy.ResolveSeconds(provider) is not int timeoutSeconds)
        {
            return null;
        }

        var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));
        return timeout;
    }

    private static string FormatTier(long tokens)
        => tokens >= 1_000_000 ? $"{tokens / 1_000_000}M" : $"{tokens / 1000}K";

    private static long Median(IReadOnlyList<long> values)
        => values.OrderBy(static value => value).ElementAt(values.Count / 2);

    private static double Median(IReadOnlyList<double> values)
        => values.OrderBy(static value => value).ElementAt(values.Count / 2);

    private static ModelTestResult SanitizedFailure(string key, Exception exception, long durationMilliseconds)
        => ModelTestResult.Failed(key, exception is InvalidOperationException && exception.Message.Contains("不是单个密钥", StringComparison.Ordinal)
            ? "已保存的 OpenCode API Key 不是单个密钥。请重新保存对应控制台的单个 API Key。"
            : ProviderTransportFailureClassifier.Classify(exception).Detail, TestSource.AutoTest, durationMilliseconds);

    private sealed class ModelTestRunState
    {
        public int? ExpectedCredentialRevision { get; init; }
        public UsageTokens LastUsage { get; set; } = UsageTokens.Unknown;
        public ProviderTransportDiagnostic? Transport { get; set; }
        public IReadOnlyList<(long TtftMs, double TokensPerSecond)>? PerformanceSamples { get; set; }
    }
}
