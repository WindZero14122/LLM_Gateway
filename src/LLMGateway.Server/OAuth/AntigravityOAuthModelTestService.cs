using System.Text.Json;
using LLMGateway.Core;
using LLMGateway.Core.Antigravity;
using LLMGateway.Server.Testing;
using Microsoft.AspNetCore.Http;

namespace LLMGateway.Server.OAuth;

/// <summary>Runs the basic model probes through the Antigravity OAuth protocol adapter.</summary>
public sealed class AntigravityOAuthModelTestService(
    AntigravityChatCompletionsAdapter adapter,
    TestConcurrencyGate concurrencyGate)
{
    private readonly AsyncLocal<ModelTestPayloadCapture?> _currentPayloadCapture = new();
    private static readonly HashSet<string> KnownKeys = new(ModelTestService.AllTestKeys, StringComparer.Ordinal);
    private readonly AntigravityChatCompletionsAdapter _adapter = adapter ?? throw new ArgumentNullException(nameof(adapter));
    private readonly TestConcurrencyGate _concurrencyGate = concurrencyGate ?? throw new ArgumentNullException(nameof(concurrencyGate));

    public async Task<IReadOnlyDictionary<string, ModelTestResult>> RunAsync(
        Provider provider,
        ProviderModel model,
        IReadOnlyCollection<string> testKeys,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(provider);
        ArgumentNullException.ThrowIfNull(model);
        ArgumentNullException.ThrowIfNull(testKeys);
        if (provider.Kind != ProviderKind.AntigravityOAuth)
        {
            throw new InvalidOperationException("The Antigravity model test service requires an Antigravity OAuth provider.");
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

        using var gate = await _concurrencyGate.AcquireAsync(provider.Id, provider.TestConcurrency, cancellationToken).ConfigureAwait(false);
        var results = new Dictionary<string, ModelTestResult>(StringComparer.Ordinal);
        foreach (var key in keys)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var previousCapture = _currentPayloadCapture.Value;
            var payloadCapture = new ModelTestPayloadCapture();
            _currentPayloadCapture.Value = payloadCapture;
            try
            {
                var result = await RunOneAsync(provider, model, key, cancellationToken).ConfigureAwait(false);
                results[key] = result with
                {
                    RawRequest = ModelTestResult.TruncatePayload(payloadCapture.Request ?? result.RawRequest),
                    RawResponse = ModelTestResult.TruncatePayload(payloadCapture.Response ?? result.RawResponse)
                };
            }
            finally
            {
                _currentPayloadCapture.Value = previousCapture;
            }
        }
        return results;
    }

    private Task<ModelTestResult> RunOneAsync(Provider provider, ProviderModel model, string key, CancellationToken cancellationToken)
        => key switch
        {
            TestCapabilityKeys.Text => RunTextAsync(provider, model, stream: false, cancellationToken),
            TestCapabilityKeys.Streaming => RunTextAsync(provider, model, stream: true, cancellationToken),
            TestCapabilityKeys.ToolCalling => RunToolCallingAsync(provider, model, cancellationToken),
            TestCapabilityKeys.Vision => RunVisionAsync(provider, model, cancellationToken),
            TestCapabilityKeys.Video => RunVideoAsync(provider, model, cancellationToken),
            _ => Task.FromResult(ModelTestResult.Inconclusive(
                key,
                "Antigravity 的此测试项尚无可比对的安全探针；未判定，不代表模型不支持。",
                TestSource.AutoTest))
        };

    private async Task<ModelTestResult> RunTextAsync(
        Provider provider,
        ProviderModel model,
        bool stream,
        CancellationToken cancellationToken)
    {
        var key = stream ? TestCapabilityKeys.Streaming : TestCapabilityKeys.Text;
        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        string? body = null;
        try
        {
            body = JsonSerializer.Serialize(new
            {
                model = model.UpstreamModelId,
                messages = new[] { new { role = "user", content = "请只回答：2" } },
                stream
            });
            var response = await ExecuteAsync(provider, model, body, stream, cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                return ModelTestResult.Inconclusive(key, DescribeUpstreamFailure("Antigravity 请求未完成", response), TestSource.AutoTest, stopwatch.ElapsedMilliseconds, rawRequest: body, rawResponse: response.Body);
            }

            var output = stream ? ExtractStreamedText(response.Body) : ExtractMessageText(response.Body);
            return string.IsNullOrWhiteSpace(output)
                ? ModelTestResult.Inconclusive(key, "请求成功但没有收到可判断的文本输出。", TestSource.AutoTest, stopwatch.ElapsedMilliseconds, rawRequest: body, rawResponse: response.Body)
                : ModelTestResult.Passed(key, stream ? "流式文本输出正常。" : "文本生成正常。", TestSource.AutoTest, stopwatch.ElapsedMilliseconds);
        }
        catch (OAuthTokenException)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            return ModelTestResult.Inconclusive(key, "请求超时或被取消。", TestSource.AutoTest, stopwatch.ElapsedMilliseconds, rawRequest: body);
        }
        catch (Exception exception)
        {
            return ModelTestResult.Failed(key, "Antigravity 测试请求异常：" + exception.Message, TestSource.AutoTest, stopwatch.ElapsedMilliseconds, rawRequest: body);
        }
    }

    private async Task<ModelTestResult> RunToolCallingAsync(Provider provider, ProviderModel model, CancellationToken cancellationToken)
    {
        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        string? body = null;
        try
        {
            body = JsonSerializer.Serialize(new
            {
                model = model.UpstreamModelId,
                messages = new[] { new { role = "user", content = "请调用 lookup_test_value 查询 code=42，不要直接回答。" } },
                stream = false,
                tool_choice = "required",
                tools = new[]
                {
                    new
                    {
                        type = "function",
                        function = new
                        {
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
                }
            });
            var response = await ExecuteAsync(provider, model, body, streaming: false, cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                return ModelTestResult.Inconclusive(TestCapabilityKeys.ToolCalling,
                    DescribeUpstreamFailure("Antigravity 工具探针未完成", response), TestSource.AutoTest, stopwatch.ElapsedMilliseconds, rawRequest: body, rawResponse: response.Body);
            }

            return ContainsToolCall(response.Body, "lookup_test_value")
                ? ModelTestResult.Passed(TestCapabilityKeys.ToolCalling, "工具调用正常。", TestSource.AutoTest, stopwatch.ElapsedMilliseconds, rawRequest: body, rawResponse: response.Body)
                : ModelTestResult.Inconclusive(TestCapabilityKeys.ToolCalling, "请求成功但模型没有发起预期的工具调用。", TestSource.AutoTest, stopwatch.ElapsedMilliseconds, rawRequest: body, rawResponse: response.Body);
        }
        catch (OAuthTokenException)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            return ModelTestResult.Inconclusive(TestCapabilityKeys.ToolCalling, "请求超时或被取消。", TestSource.AutoTest, stopwatch.ElapsedMilliseconds, rawRequest: body);
        }
        catch (Exception exception)
        {
            return ModelTestResult.Failed(TestCapabilityKeys.ToolCalling, "工具调用测试异常：" + exception.Message, TestSource.AutoTest, stopwatch.ElapsedMilliseconds, rawRequest: body);
        }
    }

    private async Task<ModelTestResult> RunVisionAsync(Provider provider, ProviderModel model, CancellationToken cancellationToken)
    {
        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        string? body = null;
        try
        {
            var image = VisionTestImage.BlueCircleRedTriangle();
            body = JsonSerializer.Serialize(new
            {
                model = model.UpstreamModelId,
                messages = new[]
                {
                    new
                    {
                        role = "user",
                        content = new object[]
                        {
                            new { type = "text", text = "请读取图片并回答 BLUE_CIRCLE_RED_TRIANGLE；如果无法识别则回答 IMAGE_UNREADABLE。不要根据文字猜测。" },
                            new { type = "image_url", image_url = new { url = "data:image/png;base64," + image } }
                        }
                    }
                },
                stream = false
            });
            var response = await ExecuteAsync(provider, model, body, streaming: false, cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                return ModelTestResult.Inconclusive(TestCapabilityKeys.Vision,
                    DescribeUpstreamFailure("Antigravity 视觉探针未完成", response), TestSource.AutoTest, stopwatch.ElapsedMilliseconds, rawRequest: body, rawResponse: response.Body);
            }

            var answer = ExtractMessageText(response.Body) ?? string.Empty;
            return answer.Contains("BLUE_CIRCLE_RED_TRIANGLE", StringComparison.OrdinalIgnoreCase)
                ? ModelTestResult.Passed(TestCapabilityKeys.Vision, "识别出蓝色圆形和红色三角形。", TestSource.AutoTest, stopwatch.ElapsedMilliseconds, rawRequest: body, rawResponse: response.Body)
                : ModelTestResult.Inconclusive(TestCapabilityKeys.Vision,
                    answer.Contains("IMAGE_UNREADABLE", StringComparison.OrdinalIgnoreCase)
                        ? "请求接受了图片，但模型无法读取图片内容。"
                        : "请求成功，但回答未能确认图片中的图形。",
                    TestSource.AutoTest, stopwatch.ElapsedMilliseconds, rawRequest: body, rawResponse: response.Body);
        }
        catch (OAuthTokenException)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            return ModelTestResult.Inconclusive(TestCapabilityKeys.Vision, "请求超时或被取消。", TestSource.AutoTest, stopwatch.ElapsedMilliseconds, rawRequest: body);
        }
        catch (Exception exception)
        {
            return ModelTestResult.Failed(TestCapabilityKeys.Vision, "视觉测试异常：" + exception.Message, TestSource.AutoTest, stopwatch.ElapsedMilliseconds, rawRequest: body);
        }
    }

    private async Task<ModelTestResult> RunVideoAsync(Provider provider, ProviderModel model, CancellationToken cancellationToken)
    {
        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        if (AntigravityModelFamily.FromModelId(model.ModelId) != AntigravityModelFamily.Gemini)
        {
            return ModelTestResult.Inconclusive(
                TestCapabilityKeys.Video,
                "Antigravity 的视频探针目前仅用于 Gemini 模型；未判定不代表模型不支持。",
                TestSource.AutoTest);
        }

        string? body = null;
        try
        {
            body = JsonSerializer.Serialize(new
            {
                model = model.UpstreamModelId,
                messages = new[]
                {
                    new
                    {
                        role = "user",
                        content = new object[]
                        {
                            new
                            {
                                type = "text",
                                text = "请读取附带视频中的画面。若确实读到至少一帧画面，只回复 VIDEO_FRAME_READ；若无法读取视频，只回复 VIDEO_UNREADABLE。不要根据提示文本猜测。"
                            },
                            new
                            {
                                type = "video_url",
                                video_url = new { url = VideoTestAsset.DataUrl }
                            }
                        }
                    }
                },
                stream = false
            });
            var response = await ExecuteAsync(provider, model, body, streaming: false, cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                return ModelTestResult.Inconclusive(
                    TestCapabilityKeys.Video,
                    DescribeUpstreamFailure("Gemini 视频视觉探针未完成", response),
                    TestSource.AutoTest,
                    stopwatch.ElapsedMilliseconds,
                    $"{{\"statusCode\":{response.StatusCode},\"assetBytes\":{VideoTestAsset.ByteLength}}}");
            }

            var answer = ExtractMessageText(response.Body) ?? string.Empty;
            return ModelTestResult.Inconclusive(
                TestCapabilityKeys.Video,
                answer.Trim().Equals("VIDEO_UNREADABLE", StringComparison.OrdinalIgnoreCase)
                    ? "请求接受了视频，但 Gemini 报告无法读取画面帧；未验证视频理解能力。"
                    : "视频请求已被上游接受；此探针仅验证传输接受，模型自述不能证明读取了画面或音轨。",
                TestSource.AutoTest,
                stopwatch.ElapsedMilliseconds,
                $"{{\"statusCode\":{response.StatusCode},\"assetBytes\":{VideoTestAsset.ByteLength},\"judge\":\"transport_accepted_visual_unverified\"}}");
        }
        catch (OAuthTokenException)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            return ModelTestResult.Inconclusive(TestCapabilityKeys.Video, "视频探针超时或被取消。", TestSource.AutoTest, stopwatch.ElapsedMilliseconds);
        }
        catch (Exception exception)
        {
            return ModelTestResult.Failed(TestCapabilityKeys.Video, "Gemini 视频探针异常：" + exception.Message, TestSource.AutoTest, stopwatch.ElapsedMilliseconds);
        }
    }

    private async Task<AntigravityChatCompletionResult> ExecuteAsync(
        Provider provider,
        ProviderModel model,
        string rawJson,
        bool streaming,
        CancellationToken cancellationToken)
    {
        var timeoutSeconds = UpstreamRequestTimeoutPolicy.ResolveSeconds(provider);
        using var timeout = timeoutSeconds is int
            ? CancellationTokenSource.CreateLinkedTokenSource(cancellationToken)
            : null;
        if (timeout is not null)
        {
            timeout.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds!.Value));
        }

        var context = new DefaultHttpContext();
        context.RequestAborted = timeout?.Token ?? cancellationToken;
        context.Response.Body = new MemoryStream();
        var executionCapture = new AntigravityExecutionCapture();
        var response = await _adapter.ExecuteAsync(context, provider, rawJson, model.UpstreamModelId, streaming,
                context.RequestAborted, allowTransient429Retry: false, allowTransportRetry: false, executionCapture: executionCapture)
            .ConfigureAwait(false);
        if (_currentPayloadCapture.Value is { } payloadCapture)
        {
            payloadCapture.Request = executionCapture.RawRequestJson ?? rawJson;
            payloadCapture.Response = executionCapture.RawResponseBody ?? response.Body;
        }
        return response;
    }

    private sealed class ModelTestPayloadCapture
    {
        public string? Request { get; set; }
        public string? Response { get; set; }
    }

    private static string? ExtractMessageText(string? body)
    {
        if (string.IsNullOrWhiteSpace(body)) return null;
        using var document = JsonDocument.Parse(body);
        if (!document.RootElement.TryGetProperty("choices", out var choices) || choices.GetArrayLength() == 0) return null;
        var message = choices[0].GetProperty("message");
        return message.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.String
            ? content.GetString()
            : null;
    }

    private static string DescribeUpstreamFailure(string prefix, AntigravityChatCompletionResult response)
    {
        var status = response.Failure?.UpstreamStatus is { Length: > 0 } safeStatus
            ? $" · {safeStatus}"
            : string.Empty;
        if (status.Length == 0 && !string.IsNullOrWhiteSpace(response.Body))
        {
            try
            {
                using var document = JsonDocument.Parse(response.Body);
                if (document.RootElement.TryGetProperty("error", out var error) &&
                    error.ValueKind == JsonValueKind.Object &&
                    error.TryGetProperty("status", out var value) && value.ValueKind == JsonValueKind.String)
                {
                    var candidate = value.GetString();
                    if (candidate is { Length: > 0 and <= 80 } &&
                        candidate.All(static c => c is >= 'A' and <= 'Z' or >= '0' and <= '9' or '_'))
                    {
                        status = $" · {candidate}";
                    }
                }
            }
            catch (JsonException)
            {
                // Untrusted upstream text is never shown verbatim in test details.
            }
        }
        return $"{prefix}（HTTP {response.StatusCode}{status}）。";
    }

    private static bool ContainsToolCall(string? body, string name)
    {
        if (string.IsNullOrWhiteSpace(body)) return false;
        using var document = JsonDocument.Parse(body);
        return document.RootElement.TryGetProperty("choices", out var choices) && choices.GetArrayLength() > 0 &&
               choices[0].GetProperty("message").TryGetProperty("tool_calls", out var calls) &&
               calls.ValueKind == JsonValueKind.Array && calls.EnumerateArray().Any(call =>
                   call.TryGetProperty("function", out var function) &&
                   function.TryGetProperty("name", out var toolName) && toolName.GetString() == name);
    }

    private static string? ExtractStreamedText(string? body)
    {
        if (string.IsNullOrWhiteSpace(body)) return null;
        var text = new System.Text.StringBuilder();
        foreach (var line in body.Split('\n'))
        {
            if (!line.StartsWith("data:", StringComparison.Ordinal)) continue;
            var data = line[5..].Trim();
            if (data.Length == 0 || data == "[DONE]") continue;
            using var document = JsonDocument.Parse(data);
            if (document.RootElement.TryGetProperty("choices", out var choices) && choices.GetArrayLength() > 0 &&
                choices[0].TryGetProperty("delta", out var delta) &&
                delta.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.String)
            {
                text.Append(content.GetString());
            }
        }
        return text.ToString();
    }
}
