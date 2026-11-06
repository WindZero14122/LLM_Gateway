using System.Text.Json;
using LLMGateway.Core;
using LLMGateway.Providers;
using LLMGateway.Server.Testing;

namespace LLMGateway.Server.OAuth;

/// <summary>
/// Runs the model-test center against a Codex OAuth account through the
/// Responses protocol. OAuth credentials stay inside the gateway process; the
/// desktop UI receives only ordinary test results.
/// </summary>
public sealed class CodexOAuthModelTestService(
    ICodexResponsesExecutor executor,
    TestConcurrencyGate concurrencyGate)
{
    private readonly AsyncLocal<ModelTestPayloadCapture?> _currentPayloadCapture = new();
    private static readonly HashSet<string> KnownKeys =
        new(ModelTestService.AllTestKeys, StringComparer.Ordinal);

    public async Task<IReadOnlyDictionary<string, ModelTestResult>> RunAsync(
        Provider provider,
        ProviderModel model,
        string accountId,
        IReadOnlyCollection<string> testKeys,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(provider);
        ArgumentNullException.ThrowIfNull(model);
        ArgumentException.ThrowIfNullOrWhiteSpace(accountId);
        ArgumentNullException.ThrowIfNull(testKeys);
        if (provider.Kind != ProviderKind.CodexOAuth)
        {
            throw new InvalidOperationException("The Codex OAuth model test service requires a CodexOAuth provider.");
        }

        if (!string.Equals(provider.Id, model.ProviderId, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("The provider model does not belong to the requested OAuth provider.");
        }

        var keys = testKeys
            .Where(static key => !string.IsNullOrWhiteSpace(key))
            .Select(static key => key.Trim())
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        var unknown = keys.Where(key => !KnownKeys.Contains(key)).ToArray();
        if (unknown.Length > 0)
        {
            throw new ArgumentException("Unknown model test key: " + string.Join(", ", unknown), nameof(testKeys));
        }

        if (keys.Length == 0)
        {
            throw new ArgumentException("At least one model test key is required.", nameof(testKeys));
        }

        using var gate = await concurrencyGate.AcquireAsync(provider.Id, provider.TestConcurrency, cancellationToken).ConfigureAwait(false);
        var results = new Dictionary<string, ModelTestResult>(StringComparer.Ordinal);
        foreach (var key in keys)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var previousCapture = _currentPayloadCapture.Value;
            var payloadCapture = new ModelTestPayloadCapture();
            _currentPayloadCapture.Value = payloadCapture;
            try
            {
                var result = await RunOneAsync(provider, model, accountId, key, cancellationToken).ConfigureAwait(false);
                results[key] = result with
                {
                    RawRequest = ModelTestResult.TruncatePayload(payloadCapture.Request),
                    RawResponse = ModelTestResult.TruncatePayload(payloadCapture.Response)
                };
            }
            finally
            {
                _currentPayloadCapture.Value = previousCapture;
            }
        }

        return results;
    }

    private async Task<ModelTestResult> RunOneAsync(
        Provider provider,
        ProviderModel model,
        string accountId,
        string key,
        CancellationToken cancellationToken)
        => key switch
        {
            TestCapabilityKeys.Text => await TestTextAsync(provider, model, accountId, cancellationToken).ConfigureAwait(false),
            TestCapabilityKeys.Streaming => await TestStreamingAsync(provider, model, accountId, cancellationToken).ConfigureAwait(false),
            TestCapabilityKeys.Reasoning => await TestReasoningAsync(provider, model, accountId, cancellationToken).ConfigureAwait(false),
            TestCapabilityKeys.ToolCalling => await TestToolsAsync(provider, model, accountId, cancellationToken).ConfigureAwait(false),
            TestCapabilityKeys.Vision => await TestVisionAsync(provider, model, accountId, cancellationToken).ConfigureAwait(false),
            _ => ModelTestResult.Inconclusive(
                key,
                "Codex OAuth 当前使用 Responses 协议；该测试项没有等价的安全探针，未判定，不代表模型不支持。",
                TestSource.AutoTest)
        };

    private async Task<ModelTestResult> TestTextAsync(
        Provider provider,
        ProviderModel model,
        string accountId,
        CancellationToken cancellationToken)
    {
        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        string? payload = null;
        try
        {
            payload = BuildPayload(
                model.UpstreamModelId,
                "请只回答一个数字：1+1 等于几？",
                stream: true);
            var response = await SendAsync(provider, accountId, payload, streaming: true, model.UseFastMode, cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                return ModelTestResult.Failed(
                    TestCapabilityKeys.Text,
                    "Responses 请求失败：" + FormatUpstreamFailure(response),
                    TestSource.AutoTest,
                    stopwatch.ElapsedMilliseconds,
                    rawRequest: payload,
                    rawResponse: response.Body);
            }

            var text = ExtractText(response.Body);
            return string.IsNullOrWhiteSpace(text)
                ? ModelTestResult.Inconclusive(TestCapabilityKeys.Text, "Responses 请求成功但未收到文本输出。", TestSource.AutoTest, stopwatch.ElapsedMilliseconds, rawRequest: payload, rawResponse: response.Body)
                : ModelTestResult.Passed(TestCapabilityKeys.Text, $"Responses 文本生成正常（{text.Length} 字符）。", TestSource.AutoTest, stopwatch.ElapsedMilliseconds, rawRequest: payload, rawResponse: response.Body);
        }
        catch (OAuthTokenException)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            return ModelTestResult.Inconclusive(TestCapabilityKeys.Text, "请求超时或被取消。", TestSource.AutoTest, stopwatch.ElapsedMilliseconds, rawRequest: payload);
        }
        catch (Exception exception)
        {
            return ModelTestResult.Failed(TestCapabilityKeys.Text, "请求异常：" + exception.Message, TestSource.AutoTest, stopwatch.ElapsedMilliseconds, rawRequest: payload);
        }
    }

    private async Task<ModelTestResult> TestStreamingAsync(
        Provider provider,
        ProviderModel model,
        string accountId,
        CancellationToken cancellationToken)
    {
        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        string? payload = null;
        try
        {
            payload = BuildPayload(
                model.UpstreamModelId,
                "请只回答一个数字：2+2 等于几？",
                stream: true);
            var response = await SendAsync(provider, accountId, payload, streaming: true, model.UseFastMode, cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                return ModelTestResult.Failed(
                    TestCapabilityKeys.Streaming,
                    "Responses 流式请求失败：" + FormatUpstreamFailure(response),
                    TestSource.AutoTest,
                    stopwatch.ElapsedMilliseconds,
                    rawRequest: payload,
                    rawResponse: response.Body);
            }

            return string.IsNullOrWhiteSpace(ExtractText(response.Body))
                ? ModelTestResult.Inconclusive(TestCapabilityKeys.Streaming, "Responses 流式连接成功但没有文本增量。", TestSource.AutoTest, stopwatch.ElapsedMilliseconds, rawRequest: payload, rawResponse: response.Body)
                : ModelTestResult.Passed(TestCapabilityKeys.Streaming, "Responses 流式输出正常，收到有效文本增量。", TestSource.AutoTest, stopwatch.ElapsedMilliseconds, rawRequest: payload, rawResponse: response.Body);
        }
        catch (OAuthTokenException)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            return ModelTestResult.Inconclusive(TestCapabilityKeys.Streaming, "请求超时或被取消。", TestSource.AutoTest, stopwatch.ElapsedMilliseconds, rawRequest: payload);
        }
        catch (Exception exception)
        {
            return ModelTestResult.Failed(TestCapabilityKeys.Streaming, "请求异常：" + exception.Message, TestSource.AutoTest, stopwatch.ElapsedMilliseconds, rawRequest: payload);
        }
    }

    private async Task<ModelTestResult> TestReasoningAsync(
        Provider provider,
        ProviderModel model,
        string accountId,
        CancellationToken cancellationToken)
    {
        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        string? payload = null;
        try
        {
            payload = JsonSerializer.Serialize(new
            {
                model = model.UpstreamModelId,
                input = BuildInput("只回答：3+3 等于几？"),
                store = false,
                stream = true,
                text = new { format = new { type = "text" } },
                reasoning = new { effort = "low" }
            });
            var response = await SendAsync(provider, accountId, payload, streaming: true, model.UseFastMode, cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                return ModelTestResult.Inconclusive(
                    TestCapabilityKeys.Reasoning,
                    "Responses 接受 reasoning 参数失败：" + FormatUpstreamFailure(response),
                    TestSource.AutoTest,
                    stopwatch.ElapsedMilliseconds,
                    rawRequest: payload,
                    rawResponse: response.Body);
            }

            var text = ExtractText(response.Body);
            return HasReasoningEvidence(response.Body)
                ? ModelTestResult.Passed(TestCapabilityKeys.Reasoning, "Responses reasoning=low 已接受并返回推理输出。", TestSource.AutoTest, stopwatch.ElapsedMilliseconds, rawRequest: payload, rawResponse: response.Body)
                : string.IsNullOrWhiteSpace(text)
                    ? ModelTestResult.Inconclusive(TestCapabilityKeys.Reasoning, "请求成功但没有返回可判断的推理或文本输出。", TestSource.AutoTest, stopwatch.ElapsedMilliseconds, rawRequest: payload, rawResponse: response.Body)
                    : ModelTestResult.Inconclusive(TestCapabilityKeys.Reasoning, "请求成功并返回文本，但响应没有暴露可判断的推理输出。", TestSource.AutoTest, stopwatch.ElapsedMilliseconds, rawRequest: payload, rawResponse: response.Body);
        }
        catch (OAuthTokenException)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            return ModelTestResult.Inconclusive(TestCapabilityKeys.Reasoning, "请求超时或被取消。", TestSource.AutoTest, stopwatch.ElapsedMilliseconds, rawRequest: payload);
        }
        catch (Exception exception)
        {
            return ModelTestResult.Failed(TestCapabilityKeys.Reasoning, "请求异常：" + exception.Message, TestSource.AutoTest, stopwatch.ElapsedMilliseconds, rawRequest: payload);
        }
    }

    private async Task<ModelTestResult> TestToolsAsync(
        Provider provider,
        ProviderModel model,
        string accountId,
        CancellationToken cancellationToken)
    {
        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        string? payload = null;
        try
        {
            payload = JsonSerializer.Serialize(new
            {
                model = model.UpstreamModelId,
                input = BuildInput("请调用 lookup_test_value 查询 code=42。"),
                store = false,
                stream = true,
                text = new { format = new { type = "text" } },
                tool_choice = "required",
                tools = new[]
                {
                    new
                    {
                        type = "function",
                        name = "lookup_test_value",
                        description = "查询测试值。",
                        parameters = new
                        {
                            type = "object",
                            properties = new { code = new { type = "string" } },
                            required = new[] { "code" }
                        }
                    }
                }
            });
            var response = await SendAsync(provider, accountId, payload, streaming: true, model.UseFastMode, cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                return ModelTestResult.Inconclusive(
                    TestCapabilityKeys.ToolCalling,
                    "Responses 工具调用探针未完成：" + FormatUpstreamFailure(response),
                    TestSource.AutoTest,
                    stopwatch.ElapsedMilliseconds,
                    rawRequest: payload,
                    rawResponse: response.Body);
            }

            return HasFunctionCall(response.Body, "lookup_test_value")
                ? ModelTestResult.Passed(TestCapabilityKeys.ToolCalling, "Responses 正确发起了 lookup_test_value 工具调用。", TestSource.AutoTest, stopwatch.ElapsedMilliseconds, rawRequest: payload, rawResponse: response.Body)
                : ModelTestResult.Inconclusive(TestCapabilityKeys.ToolCalling, "Responses 请求成功但没有发起预期的工具调用。", TestSource.AutoTest, stopwatch.ElapsedMilliseconds, rawRequest: payload, rawResponse: response.Body);
        }
        catch (OAuthTokenException)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            return ModelTestResult.Inconclusive(TestCapabilityKeys.ToolCalling, "请求超时或被取消。", TestSource.AutoTest, stopwatch.ElapsedMilliseconds, rawRequest: payload);
        }
        catch (Exception exception)
        {
            return ModelTestResult.Failed(TestCapabilityKeys.ToolCalling, "请求异常：" + exception.Message, TestSource.AutoTest, stopwatch.ElapsedMilliseconds, rawRequest: payload);
        }
    }

    private async Task<ModelTestResult> TestVisionAsync(
        Provider provider,
        ProviderModel model,
        string accountId,
        CancellationToken cancellationToken)
    {
        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        string? payload = null;
        try
        {
            var imageData = VisionTestImage.BlueCircleRedTriangle();
            payload = JsonSerializer.Serialize(new
            {
                model = model.UpstreamModelId,
                input = new object[]
                {
                    new
                    {
                        role = "user",
                        content = new object[]
                        {
                            new
                            {
                                type = "input_text",
                                text = "请读取图片并回答：左侧是蓝色圆形，右侧是红色三角形。请只返回 BLUE_CIRCLE_RED_TRIANGLE；如果你无法读取图片则返回 IMAGE_UNREADABLE。不要根据文字猜测。"
                            },
                            new
                            {
                                type = "input_image",
                                image_url = "data:image/png;base64," + imageData
                            }
                        }
                    }
                },
                store = false,
                stream = true,
                text = new { format = new { type = "text" } }
            });
            var response = await SendAsync(provider, accountId, payload, streaming: true, model.UseFastMode, cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                return ModelTestResult.Inconclusive(
                    TestCapabilityKeys.Vision,
                    $"HTTP {response.StatusCode}：Responses API 未能完成视觉探针。",
                    TestSource.AutoTest,
                    stopwatch.ElapsedMilliseconds,
                    "{\"judge\":\"request_inconclusive\"}",
                    rawRequest: payload,
                    rawResponse: response.Body);
            }

            var answer = ExtractText(response.Body).Trim();
            if (IsExpectedVisionAnswer(answer))
            {
                return ModelTestResult.Passed(
                    TestCapabilityKeys.Vision,
                    "识别出蓝色圆形和红色三角形。",
                    TestSource.AutoTest,
                    stopwatch.ElapsedMilliseconds,
                    "{\"judge\":\"blue_circle_red_triangle\",\"answerChars\":" + answer.Length + "}",
                    rawRequest: payload,
                    rawResponse: response.Body);
            }

            if (IsImageUnreadableAnswer(answer))
            {
                return ModelTestResult.Inconclusive(
                    TestCapabilityKeys.Vision,
                    "Responses API 接受了图片请求，但模型明确表示无法读取图片。",
                    TestSource.AutoTest,
                    stopwatch.ElapsedMilliseconds,
                    "{\"judge\":\"image_unreadable\"}",
                    rawRequest: payload,
                    rawResponse: response.Body);
            }

            return ModelTestResult.Inconclusive(
                TestCapabilityKeys.Vision,
                answer.Length == 0
                    ? "Responses API 请求成功但没有返回可判断的视觉文本。"
                    : "Responses API 请求成功，但回答未能确认图片中的蓝色圆形和红色三角形。",
                TestSource.AutoTest,
                stopwatch.ElapsedMilliseconds,
                "{\"judge\":\"unrecognized\",\"answerChars\":" + answer.Length + "}",
                rawRequest: payload,
                rawResponse: response.Body);
        }
        catch (OAuthTokenException)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            return ModelTestResult.Inconclusive(TestCapabilityKeys.Vision, "请求超时或被取消。", TestSource.AutoTest, stopwatch.ElapsedMilliseconds, rawRequest: payload);
        }
        catch (Exception exception)
        {
            return ModelTestResult.Failed(TestCapabilityKeys.Vision, "请求异常：" + exception.Message, TestSource.AutoTest, stopwatch.ElapsedMilliseconds, rawRequest: payload);
        }
    }

    private static bool IsExpectedVisionAnswer(string answer)
    {
        if (answer.Contains("BLUE_CIRCLE_RED_TRIANGLE", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var hasBlueCircle = ContainsAny(answer,
            "蓝色圆", "蓝色的圆", "blue circle", "blue-colored circle", "circle is blue");
        var hasRedTriangle = ContainsAny(answer,
            "红色三角", "红色的三角", "red triangle", "red-colored triangle", "triangle is red");
        return hasBlueCircle && hasRedTriangle;
    }

    private static bool IsImageUnreadableAnswer(string answer)
        => answer.Contains("IMAGE_UNREADABLE", StringComparison.OrdinalIgnoreCase) ||
           answer.Contains("无法读取图片", StringComparison.Ordinal) ||
           answer.Contains("无法识别图片", StringComparison.Ordinal) ||
           answer.Contains("无法查看图片", StringComparison.Ordinal) ||
           answer.Contains("无法看到图片", StringComparison.Ordinal) ||
           answer.Contains("看不清图片", StringComparison.Ordinal) ||
           answer.Contains("cannot read the image", StringComparison.OrdinalIgnoreCase) ||
           answer.Contains("unable to read the image", StringComparison.OrdinalIgnoreCase) ||
           answer.Contains("can't read the image", StringComparison.OrdinalIgnoreCase) ||
           answer.Contains("cannot see the image", StringComparison.OrdinalIgnoreCase) ||
           answer.Contains("can't see the image", StringComparison.OrdinalIgnoreCase) ||
           answer.Contains("unable to view the image", StringComparison.OrdinalIgnoreCase);

    private static bool ContainsAny(string value, params string[] candidates)
        => candidates.Any(candidate => value.Contains(candidate, StringComparison.OrdinalIgnoreCase));

    private async Task<ProbeResponse> SendAsync(
        Provider provider,
        string accountId,
        string payload,
        bool streaming,
        bool useFastMode,
        CancellationToken cancellationToken)
    {
        if (_currentPayloadCapture.Value is { } payloadCapture)
        {
            payloadCapture.Request = payload;
        }
        var timeoutSeconds = provider.TimeoutSeconds;
        using var timeout = timeoutSeconds is not null
            ? CancellationTokenSource.CreateLinkedTokenSource(cancellationToken)
            : null;
        if (timeout is not null)
        {
            timeout.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds!.Value));
        }

        var requestCancellationToken = timeout?.Token ?? cancellationToken;
        var executionCapture = new CodexExecutionCapture();
        await using var response = await executor.ExecuteAsync(
            provider,
            accountId,
            payload,
            streaming,
            useFastMode,
            allowTransportRetry: true,
            executionCapture: executionCapture,
            cancellationToken: requestCancellationToken).ConfigureAwait(false);
        if (_currentPayloadCapture.Value is { } requestCapture)
        {
            requestCapture.Request = executionCapture.RawRequestJson ?? requestCapture.Request;
        }
        var body = await response.Content.ReadAsStringAsync(requestCancellationToken).ConfigureAwait(false);
        if (_currentPayloadCapture.Value is { } responseCapture)
        {
            responseCapture.Response = body;
        }
        return new ProbeResponse(response.StatusCode, body);
    }

    private sealed class ModelTestPayloadCapture
    {
        public string? Request { get; set; }
        public string? Response { get; set; }
    }

    private static string BuildPayload(string modelId, string input, bool stream)
        => JsonSerializer.Serialize(new
        {
            model = modelId,
            input = BuildInput(input),
            store = false,
            stream,
            text = new { format = new { type = "text" } }
        });

    private static object[] BuildInput(string text)
        =>
        [
            new
            {
                role = "user",
                content = new[]
                {
                    new { type = "input_text", text }
                }
            }
        ];

    private static string FormatUpstreamFailure(ProbeResponse response)
    {
        var detail = ExtractUpstreamErrorDetail(response.Body);
        return string.IsNullOrWhiteSpace(detail)
            ? $"HTTP {response.StatusCode}。"
            : $"HTTP {response.StatusCode}（{detail}）。";
    }

    private static string? ExtractUpstreamErrorDetail(string body)
    {
        try
        {
            using var document = JsonDocument.Parse(body);
            var root = document.RootElement;
            var error = root.TryGetProperty("error", out var errorElement) && errorElement.ValueKind == JsonValueKind.Object
                ? errorElement
                : root;
            var code = error.TryGetProperty("code", out var codeElement) && codeElement.ValueKind == JsonValueKind.String
                ? codeElement.GetString()
                : null;
            var message = error.TryGetProperty("message", out var messageElement) && messageElement.ValueKind == JsonValueKind.String
                ? messageElement.GetString()
                : error.TryGetProperty("detail", out var detailElement) && detailElement.ValueKind == JsonValueKind.String
                    ? detailElement.GetString()
                    : null;
            if (string.IsNullOrWhiteSpace(code) && string.IsNullOrWhiteSpace(message))
            {
                return null;
            }

            var value = string.Join(" ", new[] { code, message }.Where(static item => !string.IsNullOrWhiteSpace(item)));
            value = string.Join(" ", value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
            return value.Length <= 240 ? value : value[..240] + "…";
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string ExtractText(string body)
    {
        var parts = new List<string>();
        if (TryParseJson(body, out var document))
        {
            CollectText(document.RootElement, parts);
            document.Dispose();
        }

        if (parts.Count == 0)
        {
            foreach (var line in body.Split('\n'))
            {
                var data = line.Trim();
                if (!data.StartsWith("data:", StringComparison.Ordinal) || data.StartsWith("data: [DONE]", StringComparison.Ordinal))
                {
                    continue;
                }

                if (TryParseJson(data["data:".Length..].Trim(), out var eventDocument))
                {
                    CollectText(eventDocument.RootElement, parts);
                    eventDocument.Dispose();
                }
            }
        }

        return string.Join(string.Empty, parts);
    }

    private static bool HasReasoningEvidence(string body)
        => body.Contains("\"type\"", StringComparison.OrdinalIgnoreCase) &&
           body.Contains("reasoning", StringComparison.OrdinalIgnoreCase) ||
           body.Contains("\"reasoning\"", StringComparison.OrdinalIgnoreCase);

    private static bool HasFunctionCall(string body, string expectedName)
        => body.Contains("function_call", StringComparison.OrdinalIgnoreCase) &&
           body.Contains(expectedName, StringComparison.OrdinalIgnoreCase);

    private static void CollectText(JsonElement element, ICollection<string> parts)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                foreach (var property in element.EnumerateObject())
                {
                    if (property.Value.ValueKind == JsonValueKind.String &&
                        property.Name is "output_text" or "delta" or "text" or "summary_text")
                    {
                        var value = property.Value.GetString();
                        if (!string.IsNullOrEmpty(value))
                        {
                            parts.Add(value);
                        }
                    }
                    else if (property.Value.ValueKind is JsonValueKind.Object or JsonValueKind.Array)
                    {
                        CollectText(property.Value, parts);
                    }
                }

                break;
            case JsonValueKind.Array:
                foreach (var item in element.EnumerateArray())
                {
                    CollectText(item, parts);
                }

                break;
        }
    }

    private static bool TryParseJson(string value, out JsonDocument document)
    {
        try
        {
            document = JsonDocument.Parse(value);
            return true;
        }
        catch (JsonException)
        {
            document = null!;
            return false;
        }
    }

    private sealed record ProbeResponse(int StatusCode, string Body)
    {
        public bool IsSuccessStatusCode => StatusCode is >= 200 and < 300;
    }
}
