using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using LLMGateway.Core;
using LLMGateway.Providers.Antigravity;
using LLMGateway.Server;
using LLMGateway.Server.Compatibility;
using LLMGateway.Server.OAuth;
using Microsoft.AspNetCore.Http;

namespace LLMGateway.Tests;

public sealed class AntigravityChatCompletionsAdapterTests
{
    [Fact]
    public async Task ExecuteAsync_Replaces_verified_codex_template_before_cloud_code_envelope()
    {
        const string fullTemplate = "FULL TEMPLATE\nLINE TWO";
        const string compactTemplate = "COMPACT INSTRUCTIONS\n";
        string? sentBody = null;
        var handler = new Handler(request =>
        {
            sentBody = request.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
            return JsonResponse("""
                {"candidates":[{"content":{"role":"model","parts":[{"text":"hello"}]},"finishReason":"STOP"}],"usageMetadata":{"promptTokenCount":3,"candidatesTokenCount":2,"totalTokenCount":5}}
                """);
        });
        var fingerprint = new CodexInstructionTemplateFingerprint(
            "test-template",
            fullTemplate.Length,
            Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(fullTemplate))));
        var normalizer = new AntigravityCodexInstructionNormalizer([fingerprint], compactTemplate);
        var adapter = CreateAdapter(handler, new FakeTokenCoordinator(), normalizer);

        var result = await adapter.ExecuteAsync(
            CreateContext(),
            CreateProvider(),
            """{"model":"public-model","stream":false,"messages":[{"role":"system","content":"FULL TEMPLATE\nLINE TWO\nProject rules"},{"role":"user","content":"hi"}]}""",
            "gemini-3-pro",
            streaming: false);

        Assert.True(result.IsSuccessStatusCode);
        using var upstream = JsonDocument.Parse(sentBody!);
        var systemInstruction = upstream.RootElement.GetProperty("request").GetProperty("systemInstruction");
        Assert.Equal(compactTemplate + "\nProject rules", systemInstruction.GetProperty("parts")[0].GetProperty("text").GetString());
        Assert.Equal("hi", upstream.RootElement.GetProperty("request").GetProperty("contents")[0].GetProperty("parts")[0].GetProperty("text").GetString());
    }

    [Fact]
    public async Task ExecuteAsync_Uses_portable_history_and_does_not_inherit_first_party_instructions()
    {
        const string fullTemplate = "FULL TEMPLATE\nLINE TWO";
        const string compactTemplate = "COMPACT INSTRUCTIONS\n";
        string? sentBody = null;
        var handler = new Handler(request =>
        {
            sentBody = request.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
            return JsonResponse("""
                {"candidates":[{"content":{"role":"model","parts":[{"text":"hello"}]},"finishReason":"STOP"}],"usageMetadata":{"promptTokenCount":3,"candidatesTokenCount":2,"totalTokenCount":5}}
                """);
        });
        var fingerprint = new CodexInstructionTemplateFingerprint(
            "test-template",
            fullTemplate.Length,
            Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(fullTemplate))));
        var normalizer = new AntigravityCodexInstructionNormalizer([fingerprint], compactTemplate);
        var adapter = CreateAdapter(handler, new FakeTokenCoordinator(), normalizer);
        var store = new ResponsesConversationReplayStore();

        Assert.True(store.TryStorePortableCompleted(
            """{"model":"gpt","instructions":"FULL TEMPLATE\nLINE TWO\nOLD RULES","input":"first question"}""",
            """{"id":"resp-first","object":"response","status":"completed","output":[{"type":"message","role":"assistant","content":[{"type":"output_text","text":"first answer"}]}]}""",
            streaming: false,
            "codex/gpt",
            "Bearer local-key"));

        var prepared = store.PreparePortableRequest(
            """{"model":"antigravity","previous_response_id":"resp-first","instructions":"FULL TEMPLATE\nLINE TWO\nCURRENT RULES","input":"second question"}""",
            "antigravity/route",
            "Bearer local-key",
            includeNativeToolReasoning: false);
        var responsesAdapter = new AntigravityResponsesAdapter(adapter);

        var result = await responsesAdapter.ExecuteAsync(
            CreateContext(),
            CreateProvider(),
            prepared.UpstreamRequestJson,
            "public-model",
            "gemini-3-pro",
            streaming: false);

        Assert.True(result.IsSuccessStatusCode);
        Assert.DoesNotContain("OLD RULES", sentBody!, StringComparison.Ordinal);
        using var upstream = JsonDocument.Parse(sentBody!);
        var request = upstream.RootElement.GetProperty("request");
        Assert.Equal(compactTemplate + "\nCURRENT RULES", request.GetProperty("systemInstruction").GetProperty("parts")[0].GetProperty("text").GetString());
        var contents = request.GetProperty("contents");
        Assert.Contains(contents.EnumerateArray(), item => item.GetProperty("parts")[0].GetProperty("text").GetString() == "first question");
        Assert.Contains(contents.EnumerateArray(), item => item.GetProperty("parts")[0].GetProperty("text").GetString() == "second question");
    }

    [Fact]
    public async Task ExecuteAsync_SendsCloudCodeEnvelopeAndConvertsJsonResponse()
    {
        Uri? sentUri = null;
        string? sentAuthorization = null;
        string? sentUserAgent = null;
        string? sentBody = null;
        var handler = new Handler(request =>
        {
            sentUri = request.RequestUri;
            sentAuthorization = request.Headers.Authorization?.ToString();
            sentUserAgent = request.Headers.UserAgent.ToString();
            sentBody = request.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
            return JsonResponse("""
                {"candidates":[{"content":{"role":"model","parts":[{"text":"hello"}]},"finishReason":"STOP"}],"usageMetadata":{"promptTokenCount":3,"candidatesTokenCount":2,"totalTokenCount":5}}
                """);
        });
        var adapter = CreateAdapter(handler, new FakeTokenCoordinator());
        var context = CreateContext();

        var result = await adapter.ExecuteAsync(
            context,
            CreateProvider(),
            """{"model":"public-model","stream":false,"messages":[{"role":"user","content":"hi"}]}""",
            "gemini-3-pro",
            streaming: false);

        Assert.Equal(200, result.StatusCode);
        Assert.True(result.IsSuccessStatusCode);
        Assert.Equal(3, result.Tokens.InputTokens);
        Assert.Equal(2, result.Tokens.OutputTokens);
        Assert.Equal("Bearer access-token", sentAuthorization);
        Assert.Equal(AntigravityOAuthOptions.CreateDefault().UserAgent, sentUserAgent);
        Assert.Equal("https://daily-cloudcode-pa.googleapis.com/v1internal:generateContent", sentUri!.AbsoluteUri);
        using var upstream = JsonDocument.Parse(sentBody!);
        Assert.Equal("gateway-project", upstream.RootElement.GetProperty("project").GetString());
        Assert.Equal("gemini-3-pro", upstream.RootElement.GetProperty("model").GetString());
        Assert.Equal("antigravity", upstream.RootElement.GetProperty("userAgent").GetString());
        Assert.Equal("agent", upstream.RootElement.GetProperty("requestType").GetString());
        Assert.StartsWith("agent-", upstream.RootElement.GetProperty("requestId").GetString());
        Assert.StartsWith("-", upstream.RootElement.GetProperty("request").GetProperty("sessionId").GetString());
        Assert.False(upstream.RootElement.TryGetProperty("stream", out _));
        Assert.Contains("hello", await ReadResponseAsync(context));
    }

    [Fact]
    public async Task ExecuteAsync_ReplaysCapturedThoughtSignatureWhenTheClientDropsTheExtension()
    {
        var sentBodies = new List<string>();
        var requestNumber = 0;
        var handler = new Handler(request =>
        {
            sentBodies.Add(request.Content!.ReadAsStringAsync().GetAwaiter().GetResult());
            requestNumber++;
            return requestNumber == 1
                ? JsonResponse("""
                    {"candidates":[{"content":{"role":"model","parts":[
                      {"functionCall":{"id":"call_signed","name":"glob","args":{"pattern":"*.cs"}},"thoughtSignature":"AQIDBA=="}
                    ]},"finishReason":"STOP"}]}
                    """)
                : JsonResponse("""{"candidates":[{"content":{"parts":[{"text":"ok"}]},"finishReason":"STOP"}]}""");
        });
        var adapter = CreateAdapter(handler, new FakeTokenCoordinator());
        var provider = CreateProvider();

        var first = await adapter.ExecuteAsync(
            CreateContext(),
            provider,
            """{"model":"public-model","messages":[{"role":"user","content":"Find C# files"}]}""",
            "gemini-3-pro",
            streaming: false);
        var second = await adapter.ExecuteAsync(
            CreateContext(),
            provider,
            """
            {"model":"public-model","messages":[
              {"role":"user","content":"Find C# files"},
              {"role":"assistant","tool_calls":[{"id":"call_signed","type":"function","function":{"name":"glob","arguments":"{\"pattern\":\"*.cs\"}"}}]},
              {"role":"tool","tool_call_id":"call_signed","name":"glob","content":"Program.cs"}
            ]}
            """,
            "gemini-3-pro",
            streaming: false);

        Assert.True(first.IsSuccessStatusCode);
        Assert.True(second.IsSuccessStatusCode);
        using var envelope = JsonDocument.Parse(sentBodies[1]);
        var part = envelope.RootElement.GetProperty("request").GetProperty("contents")[1].GetProperty("parts")[0];
        Assert.Equal("glob", part.GetProperty("functionCall").GetProperty("name").GetString());
        Assert.Equal("AQIDBA==", part.GetProperty("thoughtSignature").GetString());
    }

    [Fact]
    public async Task ResponsesAdapter_ReplaysThoughtSignatureWhenCodexDoesNotEchoExtraContent()
    {
        var sentBodies = new List<string>();
        var requestNumber = 0;
        var handler = new Handler(request =>
        {
            sentBodies.Add(request.Content!.ReadAsStringAsync().GetAwaiter().GetResult());
            requestNumber++;
            return requestNumber == 1
                ? JsonResponse("""
                    {"responseId":"resp_signed","candidates":[{"content":{"role":"model","parts":[
                      {"functionCall":{"id":"call_signed","name":"glob","args":{"pattern":"*.cs"}},"thoughtSignature":"AQIDBA=="}
                    ]},"finishReason":"STOP"}]}
                    """)
                : JsonResponse("""{"responseId":"resp_done","candidates":[{"content":{"parts":[{"text":"ok"}]},"finishReason":"STOP"}]}""");
        });
        var responsesAdapter = new AntigravityResponsesAdapter(CreateAdapter(handler, new FakeTokenCoordinator()));
        const string tools = """[{"type":"function","name":"glob","parameters":{"type":"object","properties":{"pattern":{"type":"string"}}}}]""";
        var firstContext = CreateContext();

        var first = await responsesAdapter.ExecuteAsync(
            firstContext,
            CreateProvider(),
            $$"""{"model":"public-gemini","input":"Find C# files","tools":{{tools}}}""",
            "public-gemini",
            "gemini-3-pro",
            streaming: false);
        var firstBody = await ReadResponseAsync(firstContext);

        var second = await responsesAdapter.ExecuteAsync(
            CreateContext(),
            CreateProvider(),
            $$"""
            {"model":"public-gemini","input":[
              {"type":"function_call","call_id":"call_signed","name":"glob","arguments":"{\"pattern\":\"*.cs\"}"},
              {"type":"function_call_output","call_id":"call_signed","output":"Program.cs"}
            ],"tools":{{tools}}}
            """,
            "public-gemini",
            "gemini-3-pro",
            streaming: false);

        Assert.True(first.IsSuccessStatusCode);
        Assert.True(second.IsSuccessStatusCode);
        Assert.Contains("\"thought_signature\":\"AQIDBA==\"", firstBody, StringComparison.Ordinal);
        using var envelope = JsonDocument.Parse(sentBodies[1]);
        var part = envelope.RootElement.GetProperty("request").GetProperty("contents")[0].GetProperty("parts")[0];
        Assert.Equal("AQIDBA==", part.GetProperty("thoughtSignature").GetString());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ResponsesAdapter_SendsGeminiToolsAsJsonSchema(bool streaming)
    {
        const string schema = """
            {"$defs":{"Value":{"type":["string","null"]}},"type":"object","properties":{"value":{"oneOf":[{"$ref":"#/$defs/Value"},{"type":"array","items":{"enum":[true,false]}}]}}}
            """;
        string? sentBody = null;
        var handler = new Handler(request =>
        {
            sentBody = request.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
            return streaming
                ? new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        "data: {\"response\":{\"candidates\":[{\"content\":{\"parts\":[{\"text\":\"done\"}]}}]}}\n\n" +
                        "data: {\"response\":{\"candidates\":[{\"finishReason\":\"STOP\"}],\"usageMetadata\":{\"promptTokenCount\":1,\"candidatesTokenCount\":1,\"totalTokenCount\":2}}}\n\n",
                        Encoding.UTF8, "text/event-stream")
                }
                : JsonResponse("""
                    {"candidates":[{"content":{"role":"model","parts":[{"text":"done"}]},"finishReason":"STOP"}],"usageMetadata":{"promptTokenCount":1,"candidatesTokenCount":1,"totalTokenCount":2}}
                    """);
        });
        var adapter = new AntigravityResponsesAdapter(CreateAdapter(handler, new FakeTokenCoordinator()));
        var context = CreateContext();
        var requestJson = new JsonObject
        {
            ["model"] = "public-gemini",
            ["input"] = "hello",
            ["stream"] = streaming,
            ["tools"] = new JsonArray(new JsonObject
            {
                ["type"] = "function",
                ["name"] = "inspect_schema",
                ["description"] = "schema probe",
                ["parameters"] = JsonNode.Parse(schema)
            })
        }.ToJsonString();

        var result = await adapter.ExecuteAsync(context, CreateProvider(), requestJson,
            "public-gemini", "gemini-3-pro", streaming);

        Assert.True(result.IsSuccessStatusCode);
        using var envelope = JsonDocument.Parse(sentBody!);
        var declaration = envelope.RootElement.GetProperty("request").GetProperty("tools")[0].GetProperty("functionDeclarations")[0];
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(schema), JsonNode.Parse(declaration.GetProperty("parametersJsonSchema").GetRawText())));
        Assert.False(declaration.TryGetProperty("parameters", out _));
    }

    [Fact]
    public async Task InvalidGeminiToolSchema_IsRejectedBeforeTheInferenceRequestIsSent()
    {
        var sendCount = 0;
        var handler = new Handler(_ =>
        {
            sendCount++;
            return JsonResponse("{}");
        });
        var adapter = CreateAdapter(handler, new FakeTokenCoordinator());
        var context = CreateContext();
        const string requestJson = """
            {"model":"public-gemini","messages":[{"role":"user","content":"hello"}],"tools":[{"type":"function","function":{"name":"bad_schema","parameters":true}}]}
            """;

        await Assert.ThrowsAsync<AntigravityProtocolException>(() => adapter.ExecuteAsync(
            context, CreateProvider(), requestJson, "gemini-3-pro", streaming: false));

        Assert.Equal(0, sendCount);
    }

    [Fact]
    public async Task ResponsesAdapter_InvalidGeminiToolSchema_IsRejectedBeforeTheInferenceRequestIsSent()
    {
        var sendCount = 0;
        var handler = new Handler(_ =>
        {
            sendCount++;
            return JsonResponse("{}");
        });
        var adapter = new AntigravityResponsesAdapter(CreateAdapter(handler, new FakeTokenCoordinator()));
        var context = CreateContext();
        const string requestJson = """
            {"model":"public-gemini","input":"hello","tools":[{"type":"function","name":"bad_schema","parameters":true}]}
            """;

        await Assert.ThrowsAsync<AntigravityProtocolException>(() => adapter.ExecuteAsync(
            context, CreateProvider(), requestJson, "public-gemini", "gemini-3-pro", streaming: false));

        Assert.Equal(0, sendCount);
    }

    [Fact]
    public async Task ClaudeNonStreamingModelTest_UsesDailySseAndCombinesTextToolAndVisionResults()
    {
        var call = 0;
        var handler = new Handler(request =>
        {
            Assert.Equal("https://daily-cloudcode-pa.googleapis.com/v1internal:streamGenerateContent?alt=sse",
                request.RequestUri!.AbsoluteUri);
            var envelope = request.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
            using var document = JsonDocument.Parse(envelope);
            Assert.False(document.RootElement.TryGetProperty("stream", out _));
            Assert.Equal("VALIDATED", document.RootElement.GetProperty("request").GetProperty("toolConfig")
                .GetProperty("functionCallingConfig").GetProperty("mode").GetString());
            call++;
            var firstEvent = call switch
            {
                1 => """{"response":{"candidates":[{"content":{"parts":[{"text":"1"}]}}]}}""",
                2 => """{"response":{"candidates":[{"content":{"parts":[{"functionCall":{"name":"lookup_test_value","args":{"code":"42"}}}]}}]}}""",
                _ => """{"response":{"candidates":[{"content":{"parts":[{"text":"BLUE_CIRCLE_RED_TRIANGLE"}]}}]}}"""
            };
            var secondEvent = call == 1
                ? """{"response":{"candidates":[{"content":{"parts":[{"text":"2"}]},"finishReason":"STOP"}],"usageMetadata":{"promptTokenCount":4,"candidatesTokenCount":2,"totalTokenCount":6}}}"""
                : """{"response":{"candidates":[{"finishReason":"STOP"}],"usageMetadata":{"promptTokenCount":4,"candidatesTokenCount":2,"totalTokenCount":6}}}""";
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent($"data: {firstEvent}\n\ndata: {secondEvent}\n\n", Encoding.UTF8, "text/event-stream")
            };
        });
        var service = new AntigravityOAuthModelTestService(
            CreateAdapter(handler, new FakeTokenCoordinator()), new LLMGateway.Server.Testing.TestConcurrencyGate());
        var provider = CreateProvider();
        var model = new ProviderModel("model", provider.Id, "claude-sonnet-4-6");

        var results = await service.RunAsync(provider, model,
            [TestCapabilityKeys.Text, TestCapabilityKeys.ToolCalling, TestCapabilityKeys.Vision]);

        Assert.Equal(3, call);
        Assert.Equal(TestStatus.Passed, results[TestCapabilityKeys.Text].Status);
        Assert.Contains("contents", results[TestCapabilityKeys.Text].RawRequest, StringComparison.Ordinal);
        Assert.Contains("candidates", results[TestCapabilityKeys.Text].RawResponse, StringComparison.Ordinal);
        Assert.Equal(TestStatus.Passed, results[TestCapabilityKeys.ToolCalling].Status);
        Assert.Equal(TestStatus.Passed, results[TestCapabilityKeys.Vision].Status);
    }

    [Fact]
    public async Task ArgonNonStreamingModelTest_UsesDailySseAndCombinesTextToolAndVisionResults()
    {
        var call = 0;
        var handler = new Handler(request =>
        {
            Assert.Equal("https://daily-cloudcode-pa.googleapis.com/v1internal:streamGenerateContent?alt=sse",
                request.RequestUri!.AbsoluteUri);
            var envelope = request.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
            using var document = JsonDocument.Parse(envelope);
            Assert.False(document.RootElement.TryGetProperty("stream", out _));
            Assert.Equal("gemini-4-argon-medium", document.RootElement.GetProperty("model").GetString());
            Assert.Equal("MEDIUM", document.RootElement.GetProperty("request").GetProperty("generationConfig").GetProperty("thinkingConfig").GetProperty("thinkingLevel").GetString());
            call++;
            var firstEvent = call switch
            {
                1 => """{"response":{"candidates":[{"content":{"parts":[{"text":"1"}]}}]}}""",
                2 => """{"response":{"candidates":[{"content":{"parts":[{"functionCall":{"name":"lookup_test_value","args":{"code":"42"}}}]}}]}}""",
                _ => """{"response":{"candidates":[{"content":{"parts":[{"text":"BLUE_CIRCLE_RED_TRIANGLE"}]}}]}}"""
            };
            var secondEvent = call == 1
                ? """{"response":{"candidates":[{"content":{"parts":[{"text":"2"}]},"finishReason":"STOP"}],"usageMetadata":{"promptTokenCount":4,"candidatesTokenCount":2,"totalTokenCount":6}}}"""
                : """{"response":{"candidates":[{"finishReason":"STOP"}],"usageMetadata":{"promptTokenCount":4,"candidatesTokenCount":2,"totalTokenCount":6}}}""";
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent($"data: {firstEvent}\n\ndata: {secondEvent}\n\n", Encoding.UTF8, "text/event-stream")
            };
        });
        var service = new AntigravityOAuthModelTestService(
            CreateAdapter(handler, new FakeTokenCoordinator()), new LLMGateway.Server.Testing.TestConcurrencyGate());
        var provider = CreateProvider();
        var model = new ProviderModel("model", provider.Id, "gemini-4-argon");

        var results = await service.RunAsync(provider, model,
            [TestCapabilityKeys.Text, TestCapabilityKeys.ToolCalling, TestCapabilityKeys.Vision]);

        Assert.Equal(3, call);
        Assert.Equal(TestStatus.Passed, results[TestCapabilityKeys.Text].Status);
        Assert.Equal(TestStatus.Passed, results[TestCapabilityKeys.ToolCalling].Status);
        Assert.Equal(TestStatus.Passed, results[TestCapabilityKeys.Vision].Status);
    }

    [Fact]
    public async Task ExecuteAsync_RetriesOnceAfterUnauthorizedToken()
    {
        var coordinator = new FakeTokenCoordinator();
        var seenTokens = new List<string?>();
        var handler = new Handler(request =>
        {
            seenTokens.Add(request.Headers.Authorization?.Parameter);
            return seenTokens.Count == 1
                ? new HttpResponseMessage(HttpStatusCode.Unauthorized) { Content = new StringContent("{}") }
                : JsonResponse("""{"candidates":[{"content":{"parts":[{"text":"ok"}]},"finishReason":"STOP"}]}""");
        });
        var adapter = CreateAdapter(handler, coordinator);
        var context = CreateContext();

        var result = await adapter.ExecuteAsync(
            context,
            CreateProvider(),
            """{"model":"m","stream":false,"messages":[{"role":"user","content":"hi"}]}""",
            "m",
            streaming: false);

        Assert.True(result.IsSuccessStatusCode);
        Assert.Equal(new[] { "access-token", "refreshed-token" }, seenTokens);
        Assert.Equal("access-token", coordinator.RejectedLease?.AccessToken);
        Assert.Equal(0, coordinator.InvalidationCount);
    }

    [Fact]
    public async Task ExecuteAsync_RetriesResponseEndedBeforeHeadersAndCapturesEachSend()
    {
        var calls = 0;
        var capture = new AntigravityExecutionCapture();
        var handler = new Handler(_ =>
        {
            calls++;
            if (calls == 1)
            {
                throw new HttpRequestException(HttpRequestError.ResponseEnded, "response ended", new IOException("response ended"));
            }

            return JsonResponse("""{"candidates":[{"content":{"parts":[{"text":"ok"}]},"finishReason":"STOP"}]}""");
        });

        var result = await CreateAdapter(handler, new FakeTokenCoordinator()).ExecuteAsync(
            CreateContext(), CreateProvider(),
            """{"model":"m","stream":false,"messages":[{"role":"user","content":"hi"}]}""",
            "m", streaming: false, executionCapture: capture);

        Assert.True(result.IsSuccessStatusCode);
        Assert.Equal(2, calls);
        Assert.Equal(2, result.SendAttempts);
        Assert.Collection(capture.Attempts.Attempts,
            first => { Assert.Equal(0, first.StatusCode); Assert.Equal("ResponseEnded", first.FailureReason); },
            second => Assert.Equal((int)HttpStatusCode.OK, second.StatusCode));
    }

    [Fact]
    public async Task ExecuteAsync_RetriesHttpIOExceptionResponseEndedBeforeHeaders()
    {
        var calls = 0;
        var capture = new AntigravityExecutionCapture();
        var handler = new Handler(_ =>
        {
            calls++;
            if (calls == 1)
            {
                throw new HttpIOException(HttpRequestError.ResponseEnded, "response ended", new IOException("response ended"));
            }

            return JsonResponse("""{"candidates":[{"content":{"parts":[{"text":"ok"}]},"finishReason":"STOP"}]}""");
        });

        var result = await CreateAdapter(handler, new FakeTokenCoordinator()).ExecuteAsync(
            CreateContext(), CreateProvider(),
            """{"model":"m","stream":false,"messages":[{"role":"user","content":"hi"}]}""",
            "m", streaming: false, executionCapture: capture);

        Assert.True(result.IsSuccessStatusCode);
        Assert.Equal(2, calls);
        Assert.Collection(capture.Attempts.Attempts,
            first => { Assert.Equal(0, first.StatusCode); Assert.Equal("ResponseEnded", first.FailureReason); },
            second => Assert.Equal((int)HttpStatusCode.OK, second.StatusCode));
    }

    [Fact]
    public async Task ExecuteAsync_401And429ShareTransportSendBudget()
    {
        var calls = 0;
        var capture = new AntigravityExecutionCapture();
        var handler = new Handler(_ =>
        {
            calls++;
            return calls switch
            {
                1 => new HttpResponseMessage(HttpStatusCode.Unauthorized) { Content = new StringContent("{}") },
                2 => new HttpResponseMessage(HttpStatusCode.TooManyRequests)
                {
                    Content = new StringContent(
                        """{"error":{"status":"RESOURCE_EXHAUSTED","details":[{"@type":"type.googleapis.com/google.rpc.RetryInfo","retryDelay":"0.050s"}]}}""")
                },
                _ => throw new HttpRequestException(HttpRequestError.ResponseEnded, "response ended", null)
            };
        });

        var coordinator = new FakeTokenCoordinator();
        var exception = await Assert.ThrowsAsync<AntigravityTransportException>(() =>
            CreateAdapter(handler, coordinator).ExecuteAsync(
                CreateContext(), CreateProvider(),
                """{"model":"m","stream":false,"messages":[{"role":"user","content":"hi"}]}""",
                "m", streaming: false, executionCapture: capture));

        Assert.Equal(3, calls);
        Assert.Equal(3, exception.SendAttempts);
        Assert.Equal("access-token", coordinator.RejectedLease?.AccessToken);
        Assert.Equal(0, coordinator.InvalidationCount);
        Assert.Equal(new[] { 401, 429, 0 }, capture.Attempts.Attempts.Select(attempt => attempt.StatusCode));
    }

    [Fact]
    public async Task ExecuteAsync_DisabledTransportRetryUsesSingleSend()
    {
        var calls = 0;
        var handler = new Handler(_ =>
        {
            calls++;
            throw new HttpRequestException(HttpRequestError.ResponseEnded, "response ended", null);
        });
        var capture = new AntigravityExecutionCapture();

        var exception = await Assert.ThrowsAsync<AntigravityTransportException>(() =>
            CreateAdapter(handler, new FakeTokenCoordinator()).ExecuteAsync(
                CreateContext(), CreateProvider(),
                """{"model":"m","stream":false,"messages":[{"role":"user","content":"hi"}]}""",
                "m", streaming: false, allowTransportRetry: false, executionCapture: capture));

        Assert.Equal(1, calls);
        Assert.Single(capture.Attempts.Attempts);
        Assert.Equal(1, exception.SendAttempts);
    }

    [Fact]
    public async Task ExecuteAsync_RetriesOnceAfterShortRateLimitThenSucceeds()
    {
        var coordinator = new FakeTokenCoordinator();
        var calls = 0;
        var handler = new Handler(_ =>
        {
            calls++;
            return calls == 1
                ? new HttpResponseMessage(HttpStatusCode.TooManyRequests)
                {
                    Content = new StringContent(
                        """{"error":{"status":"RESOURCE_EXHAUSTED","message":"private upstream message","details":[{"@type":"type.googleapis.com/google.rpc.RetryInfo","retryDelay":"0.050s"}]}}""",
                        Encoding.UTF8,
                        "application/json")
                }
                : JsonResponse("""{"candidates":[{"content":{"parts":[{"text":"ok"}]},"finishReason":"STOP"}]}""");
        });
        var context = CreateContext();

        var result = await CreateAdapter(handler, coordinator).ExecuteAsync(
            context,
            CreateProvider(),
            """{"model":"m","stream":false,"messages":[{"role":"user","content":"hi"}]}""",
            "m",
            streaming: false);

        Assert.True(result.IsSuccessStatusCode);
        Assert.Equal(2, calls);
        Assert.Equal(2, result.SendAttempts);
        Assert.Null(result.Failure);
        Assert.Equal(0, coordinator.InvalidationCount);
        Assert.Contains("ok", await ReadResponseAsync(context));
    }

    [Fact]
    public async Task ExecuteAsync_RetriesTransientRateLimitWithoutRetryInfoThenSucceeds()
    {
        var calls = 0;
        var handler = new Handler(_ =>
        {
            calls++;
            return calls < 3
                ? new HttpResponseMessage(HttpStatusCode.TooManyRequests)
                {
                    Content = new StringContent(
                        """{"error":{"status":"RESOURCE_EXHAUSTED","message":"private upstream message"}}""",
                        Encoding.UTF8,
                        "application/json")
                }
                : JsonResponse("""{"candidates":[{"content":{"parts":[{"text":"ok"}]},"finishReason":"STOP"}]}""");
        });

        var result = await CreateAdapter(handler, new FakeTokenCoordinator()).ExecuteAsync(
            CreateContext(),
            CreateProvider(),
            """{"model":"m","stream":false,"messages":[{"role":"user","content":"hi"}]}""",
            "m",
            streaming: false);

        Assert.True(result.IsSuccessStatusCode);
        Assert.Equal(3, calls);
        Assert.Equal(3, result.SendAttempts);
        Assert.Null(result.Failure);
    }

    [Fact]
    public async Task ExecuteAsync_StopsAfterBoundedTransientRateLimitRetries()
    {
        var calls = 0;
        var handler = new Handler(_ =>
        {
            calls++;
            return new HttpResponseMessage(HttpStatusCode.TooManyRequests)
            {
                Content = new StringContent(
                    """{"error":{"status":"RESOURCE_EXHAUSTED","message":"private upstream message"}}""",
                    Encoding.UTF8,
                    "application/json")
            };
        });

        var context = CreateContext();
        var result = await CreateAdapter(handler, new FakeTokenCoordinator()).ExecuteAsync(
            context,
            CreateProvider(),
            """{"model":"m","stream":false,"messages":[{"role":"user","content":"hi"}]}""",
            "m",
            streaming: false);

        var body = await ReadResponseAsync(context);
        Assert.False(result.IsSuccessStatusCode);
        Assert.Equal(429, result.StatusCode);
        Assert.Equal(3, calls);
        Assert.Equal(3, result.SendAttempts);
        Assert.Equal(AntigravityFailureKind.RateLimited, result.Failure!.Kind);
        Assert.Contains("antigravity_rate_limited", body);
        Assert.DoesNotContain("private upstream message", body);
    }

    [Fact]
    public async Task ExecuteAsync_LongRateLimitReturnsSafeErrorAndRetryAfter()
    {
        var calls = 0;
        var handler = new Handler(_ =>
        {
            calls++;
            return new HttpResponseMessage(HttpStatusCode.TooManyRequests)
            {
                Content = new StringContent(
                    """{"error":{"status":"RESOURCE_EXHAUSTED","message":"private upstream message","details":[{"@type":"type.googleapis.com/google.rpc.RetryInfo","retryDelay":"10s"}]}}""",
                    Encoding.UTF8,
                    "application/json")
            };
        });
        var context = CreateContext();

        var result = await CreateAdapter(handler, new FakeTokenCoordinator()).ExecuteAsync(
            context,
            CreateProvider(),
            """{"model":"m","stream":false,"messages":[{"role":"user","content":"hi"}]}""",
            "m",
            streaming: false);

        var body = await ReadResponseAsync(context);
        Assert.False(result.IsSuccessStatusCode);
        Assert.Equal(429, result.StatusCode);
        Assert.Equal(1, calls);
        Assert.Equal(1, result.SendAttempts);
        Assert.Equal(AntigravityFailureKind.RateLimited, result.Failure!.Kind);
        Assert.Equal("10", context.Response.Headers["Retry-After"].ToString());
        Assert.Contains("antigravity_rate_limited", body);
        Assert.DoesNotContain("private upstream message", body);
    }

    [Fact]
    public async Task ExecuteAsync_ExplicitQuotaExhaustionIsNotRetried()
    {
        var calls = 0;
        var handler = new Handler(_ =>
        {
            calls++;
            return new HttpResponseMessage(HttpStatusCode.TooManyRequests)
            {
                Content = new StringContent(
                    """{"error":{"status":"RESOURCE_EXHAUSTED","message":"private upstream message","details":[{"@type":"type.googleapis.com/google.rpc.QuotaExhausted"},{"@type":"type.googleapis.com/google.rpc.RetryInfo","retryDelay":"0.050s"}]}}""",
                    Encoding.UTF8,
                    "application/json")
            };
        });
        var context = CreateContext();

        var result = await CreateAdapter(handler, new FakeTokenCoordinator()).ExecuteAsync(
            context,
            CreateProvider(),
            """{"model":"m","stream":false,"messages":[{"role":"user","content":"hi"}]}""",
            "m",
            streaming: false);

        var body = await ReadResponseAsync(context);
        Assert.False(result.IsSuccessStatusCode);
        Assert.Equal(429, result.StatusCode);
        Assert.Equal(1, calls);
        Assert.Equal(AntigravityFailureKind.QuotaExhausted, result.Failure!.Kind);
        Assert.Contains("antigravity_quota_exhausted", body);
        Assert.DoesNotContain("private upstream message", body);
    }

    [Fact]
    public async Task ExecuteAsync_TransientRateLimitRetryCanBeDisabled()
    {
        var calls = 0;
        var handler = new Handler(_ =>
        {
            calls++;
            return new HttpResponseMessage(HttpStatusCode.TooManyRequests)
            {
                Content = new StringContent(
                    """{"error":{"status":"RESOURCE_EXHAUSTED","details":[{"@type":"type.googleapis.com/google.rpc.RetryInfo","retryDelay":"0.050s"}]}}""",
                    Encoding.UTF8,
                    "application/json")
            };
        });
        var context = CreateContext();

        var result = await CreateAdapter(handler, new FakeTokenCoordinator()).ExecuteAsync(
            context,
            CreateProvider(),
            """{"model":"m","stream":false,"messages":[{"role":"user","content":"hi"}]}""",
            "m",
            streaming: false,
            allowTransient429Retry: false);

        Assert.False(result.IsSuccessStatusCode);
        Assert.Equal(429, result.StatusCode);
        Assert.Equal(1, calls);
        Assert.Equal(1, result.SendAttempts);
    }

    [Fact]
    public async Task ExecuteAsync_ConvertsAntigravitySseIntoOpenAiChunks()
    {
        var handler = new Handler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(
                "data: {\"response\":{\"candidates\":[{\"content\":{\"parts\":[{\"text\":\"hello\"}]}}]}}\n\n" +
                "data: {\"response\":{\"candidates\":[{\"finishReason\":\"STOP\"}],\"usageMetadata\":{\"promptTokenCount\":4,\"candidatesTokenCount\":1,\"totalTokenCount\":5}}}\n\n",
                Encoding.UTF8,
                "text/event-stream")
        });
        var adapter = CreateAdapter(handler, new FakeTokenCoordinator());
        var context = CreateContext();

        var result = await adapter.ExecuteAsync(
            context,
            CreateProvider(),
            """{"model":"m","stream":true,"messages":[{"role":"user","content":"hi"}]}""",
            "m",
            streaming: true);

        var body = await ReadResponseAsync(context);
        Assert.Equal(200, result.StatusCode);
        Assert.Equal("text/event-stream", context.Response.ContentType);
        Assert.Contains("\"object\":\"chat.completion.chunk\"", body);
        Assert.Contains("\"content\":\"hello\"", body);
        Assert.Contains("\"finish_reason\":\"stop\"", body);
        Assert.EndsWith("data: [DONE]\r\n\r\n", body, StringComparison.Ordinal);
        Assert.Equal(4, result.Tokens.InputTokens);
    }

    [Fact]
    public async Task ExecuteAsync_ReportsMalformedEventAfterStartingStreamAsAnErrorFrame()
    {
        var handler = new Handler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(
                "data: {\"response\":{\"candidates\":[{\"content\":{\"parts\":[{\"text\":\"partial\"}]}}]}}\n\n" +
                "data: this-is-not-json\n\n",
                Encoding.UTF8,
                "text/event-stream")
        });
        var adapter = CreateAdapter(handler, new FakeTokenCoordinator());
        var context = CreateContext();

        var result = await adapter.ExecuteAsync(
            context,
            CreateProvider(),
            """{"model":"m","stream":true,"messages":[{"role":"user","content":"hi"}]}""",
            "m",
            streaming: true);

        var body = await ReadResponseAsync(context);
        Assert.False(result.IsSuccessStatusCode);
        Assert.Equal(502, result.StatusCode);
        Assert.Contains("upstream_protocol_error", body);
        Assert.Contains("[DONE]", body);
    }

    [Fact]
    public async Task ModelTestService_RunsTextToolImageAndVideoProbesThroughAntigravityAdapter()
    {
        var call = 0;
        var handler = new Handler(_ =>
        {
            call++;
            var body = call switch
            {
                1 => """{"candidates":[{"content":{"parts":[{"text":"2"}]},"finishReason":"STOP"}]}""",
                2 => """{"candidates":[{"content":{"parts":[{"functionCall":{"name":"lookup_test_value","args":{"code":"42"}}}]},"finishReason":"STOP"}]}""",
                3 => """{"candidates":[{"content":{"parts":[{"text":"VIDEO_FRAME_READ"}]},"finishReason":"STOP"}]}""",
                _ => """{"candidates":[{"content":{"parts":[{"text":"BLUE_CIRCLE_RED_TRIANGLE"}]},"finishReason":"STOP"}]}"""
            };
            return JsonResponse(body);
        });
        var adapter = CreateAdapter(handler, new FakeTokenCoordinator());
        var service = new AntigravityOAuthModelTestService(adapter, new LLMGateway.Server.Testing.TestConcurrencyGate());
        var provider = CreateProvider();
        var model = new ProviderModel("model", provider.Id, "gemini-3.8-flash");

        var results = await service.RunAsync(provider, model,
            [TestCapabilityKeys.Text, TestCapabilityKeys.ToolCalling, TestCapabilityKeys.Video, TestCapabilityKeys.Vision]);

        Assert.Equal(TestStatus.Passed, results[TestCapabilityKeys.Text].Status);
        Assert.Equal(TestStatus.Passed, results[TestCapabilityKeys.ToolCalling].Status);
        Assert.Equal(TestStatus.Inconclusive, results[TestCapabilityKeys.Video].Status);
        Assert.Contains("仅验证传输接受", results[TestCapabilityKeys.Video].Detail, StringComparison.Ordinal);
        Assert.Equal(TestStatus.Passed, results[TestCapabilityKeys.Vision].Status);
        Assert.Equal(4, call);
    }

    [Theory]
    [InlineData("VIDEO_FRAME_READ")]
    [InlineData("VIDEO_UNREADABLE")]
    [InlineData("无法读取视频，因此不能回复 VIDEO_FRAME_READ")]
    [InlineData("VIDEO_UNREADABLE (not VIDEO_FRAME_READ)")]
    [InlineData("VIDEO_FRAME_READ VIDEO_UNREADABLE")]
    public async Task ModelTestService_VideoSelfReportsNeverProveVisualUnderstanding(string answer)
    {
        var handler = new Handler(_ => JsonResponse(JsonSerializer.Serialize(new
        {
            candidates = new[] { new { content = new { parts = new[] { new { text = answer } } }, finishReason = "STOP" } }
        })));
        var service = new AntigravityOAuthModelTestService(
            CreateAdapter(handler, new FakeTokenCoordinator()), new LLMGateway.Server.Testing.TestConcurrencyGate());
        var provider = CreateProvider();

        var results = await service.RunAsync(provider, new ProviderModel("model", provider.Id, "gemini-3.8-flash"),
            [TestCapabilityKeys.Video]);

        Assert.Equal(TestStatus.Inconclusive, results[TestCapabilityKeys.Video].Status);
        Assert.Contains("transport_accepted_visual_unverified", results[TestCapabilityKeys.Video].MetricJson!, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("data:video/mp4;base64,AQID", "inlineData")]
    [InlineData("https://example.test/opaque", "fileData")]
    public async Task ExecuteAsync_PreservesVideoAndJsonMimeInFinalCloudCodeEnvelope(string url, string partKind)
    {
        string? sent = null;
        var handler = new Handler(request =>
        {
            sent = request.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
            return JsonResponse("""{"candidates":[{"content":{"parts":[{"text":"{}"}]},"finishReason":"STOP"}]}""");
        });
        var adapter = CreateAdapter(handler, new FakeTokenCoordinator());
        var body = JsonSerializer.Serialize(new
        {
            model = "public-video-alias",
            response_format = new { type = "json_object" },
            messages = new[] { new { role = "user", content = new[] { new { type = "video_url", video_url = new { url, mime_type = "video/mp4" } } } } }
        });

        var response = await adapter.ExecuteAsync(CreateContext(), CreateProvider(), body, "gemini-3.8-flash", streaming: false);

        Assert.True(response.IsSuccessStatusCode);
        using var envelope = JsonDocument.Parse(sent!);
        Assert.Equal("gemini-3.8-flash", envelope.RootElement.GetProperty("model").GetString());
        var request = envelope.RootElement.GetProperty("request");
        Assert.Equal("application/json", request.GetProperty("generationConfig").GetProperty("responseMimeType").GetString());
        var part = request.GetProperty("contents")[0].GetProperty("parts")[0];
        Assert.Equal("video/mp4", part.GetProperty(partKind).GetProperty("mimeType").GetString());
        if (partKind == "inlineData")
        {
            Assert.Equal("AQID", part.GetProperty(partKind).GetProperty("data").GetString());
            Assert.False(part.TryGetProperty("fileData", out _));
        }
        else
        {
            Assert.Equal(url, part.GetProperty(partKind).GetProperty("fileUri").GetString());
            Assert.False(part.TryGetProperty("inlineData", out _));
        }
    }

    [Fact]
    public async Task ModelTestService_ReportsUpstreamStatusWithoutExposingMessage()
    {
        var handler = new Handler(_ => new HttpResponseMessage(HttpStatusCode.BadRequest)
        {
            Content = new StringContent("""{"error":{"status":"INVALID_ARGUMENT","message":"private account detail"}}""")
        });
        var provider = CreateProvider();
        var service = new AntigravityOAuthModelTestService(
            CreateAdapter(handler, new FakeTokenCoordinator()), new LLMGateway.Server.Testing.TestConcurrencyGate());

        var results = await service.RunAsync(provider, new ProviderModel("model", provider.Id, "claude-sonnet-4-6"),
            [TestCapabilityKeys.Text]);

        Assert.Equal(TestStatus.Inconclusive, results[TestCapabilityKeys.Text].Status);
        Assert.Contains("HTTP 400 · INVALID_ARGUMENT", results[TestCapabilityKeys.Text].Detail);
        Assert.DoesNotContain("private account detail", results[TestCapabilityKeys.Text].Detail);
    }

    [Fact]
    public async Task ModelTestService_DoesNotRetryShortRateLimit()
    {
        var calls = 0;
        var handler = new Handler(_ =>
        {
            calls++;
            return new HttpResponseMessage(HttpStatusCode.TooManyRequests)
            {
                Content = new StringContent(
                    """{"error":{"status":"RESOURCE_EXHAUSTED","message":"private account detail","details":[{"@type":"type.googleapis.com/google.rpc.RetryInfo","retryDelay":"0.050s"}]}}""",
                    Encoding.UTF8,
                    "application/json")
            };
        });
        var provider = CreateProvider();
        var service = new AntigravityOAuthModelTestService(
            CreateAdapter(handler, new FakeTokenCoordinator()), new LLMGateway.Server.Testing.TestConcurrencyGate());

        var results = await service.RunAsync(provider, new ProviderModel("model", provider.Id, "claude-sonnet-4-6"),
            [TestCapabilityKeys.Text]);

        Assert.Equal(TestStatus.Inconclusive, results[TestCapabilityKeys.Text].Status);
        Assert.Equal(1, calls);
        Assert.Contains("HTTP 429 · RESOURCE_EXHAUSTED", results[TestCapabilityKeys.Text].Detail);
        Assert.DoesNotContain("private account detail", results[TestCapabilityKeys.Text].Detail);
    }

    [Fact]
    public async Task ResponsesAdapter_ConvertsClaudeNonStreamingSseToResponsesJson()
    {
        var handler = new Handler(request =>
        {
            Assert.Equal("https://daily-cloudcode-pa.googleapis.com/v1internal:streamGenerateContent?alt=sse",
                request.RequestUri!.AbsoluteUri);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    "data: {\"response\":{\"candidates\":[{\"content\":{\"parts\":[{\"text\":\"hello\"}]}}]}}\n\n" +
                    "data: {\"response\":{\"candidates\":[{\"finishReason\":\"STOP\"}],\"usageMetadata\":{\"promptTokenCount\":2,\"candidatesTokenCount\":1,\"totalTokenCount\":3}}}\n\n",
                    Encoding.UTF8, "text/event-stream")
            };
        });
        var adapter = new AntigravityResponsesAdapter(CreateAdapter(handler, new FakeTokenCoordinator()));
        var context = CreateContext();

        var result = await adapter.ExecuteAsync(context, CreateProvider(),
            """{"model":"public-model","input":"hi","stream":false}""",
            "public-model", "claude-sonnet-4-6", streaming: false);

        Assert.True(result.IsSuccessStatusCode);
        Assert.Equal("application/json", context.Response.ContentType);
        Assert.Contains("hello", await ReadResponseAsync(context));
        Assert.Equal(2, result.Tokens.InputTokens);
    }

    [Fact]
    public async Task ResponsesAdapter_ForwardsConvertedEventsAsTheUpstreamStreamArrives()
    {
        var handler = new Handler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(
                "data: {\"response\":{\"candidates\":[{\"content\":{\"parts\":[{\"text\":\"hello\"}]}}]}}\n\n" +
                "data: {\"response\":{\"candidates\":[{\"finishReason\":\"STOP\"}],\"usageMetadata\":{\"promptTokenCount\":2,\"candidatesTokenCount\":1,\"totalTokenCount\":3}}}\n\n",
                Encoding.UTF8,
                "text/event-stream")
        });
        var adapter = new AntigravityResponsesAdapter(CreateAdapter(handler, new FakeTokenCoordinator()));
        var context = CreateContext();

        var result = await adapter.ExecuteAsync(
            context,
            CreateProvider(),
            """{"model":"public-model","input":"hi","stream":true}""",
            "public-model",
            "upstream-model",
            streaming: true);

        var body = await ReadResponseAsync(context);
        Assert.True(result.IsSuccessStatusCode);
        Assert.Equal("text/event-stream", context.Response.ContentType);
        Assert.Contains("response.output_text.delta", body);
        Assert.Contains("response.completed", body);
        Assert.Contains("hello", body);
        Assert.Equal(2, result.Tokens.InputTokens);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ResponsesAdapter_RateLimitReturnsSafeJsonWithoutStartingSse(bool streaming)
    {
        var calls = 0;
        var handler = new Handler(_ =>
        {
            calls++;
            return new HttpResponseMessage(HttpStatusCode.TooManyRequests)
            {
                Content = new StringContent(
                    """{"error":{"status":"RESOURCE_EXHAUSTED","message":"private account detail"}}""",
                    Encoding.UTF8,
                    "application/json")
            };
        });
        var adapter = new AntigravityResponsesAdapter(CreateAdapter(handler, new FakeTokenCoordinator()));
        var context = CreateContext();
        var requestJson = streaming
            ? """{"model":"public-model","input":"hi","stream":true}"""
            : """{"model":"public-model","input":"hi","stream":false}""";

        var result = await adapter.ExecuteAsync(
            context,
            CreateProvider(),
            requestJson,
            "public-model",
            "gemini-3-pro",
            streaming);

        var body = await ReadResponseAsync(context);
        Assert.False(result.IsSuccessStatusCode);
        Assert.Equal(429, result.StatusCode);
        Assert.Equal(3, calls);
        Assert.Equal("application/json", context.Response.ContentType);
        Assert.Contains("antigravity_rate_limited", body);
        Assert.DoesNotContain("private account detail", body);
    }

    private static AntigravityChatCompletionsAdapter CreateAdapter(
        Handler handler,
        FakeTokenCoordinator coordinator,
        AntigravityCodexInstructionNormalizer? instructionNormalizer = null)
    {
        var account = new OAuthAccount("provider", "provider", OAuthProviderKind.Antigravity,
            "Antigravity", "user@example.test", "subject", true, OAuthAccountState.Ready,
            DateTimeOffset.UtcNow.AddHours(1), null, null, null, null, null, "{}");
        var credentials = new FakeCredentialRepository(account);
        var resolver = new AntigravityOAuthAccountResolver(credentials, coordinator);
        var client = new HttpClient(handler, disposeHandler: false);
        return new AntigravityChatCompletionsAdapter(
            new FakeHttpClientFactory(client),
            resolver,
            coordinator,
            AntigravityOAuthOptions.CreateDefault(),
            instructionNormalizer: instructionNormalizer);
    }

    private static Provider CreateProvider()
        => new("provider", "Antigravity OAuth", string.Empty, ProviderKind.AntigravityOAuth);

    private static DefaultHttpContext CreateContext()
    {
        var context = new DefaultHttpContext();
        context.Response.Body = new MemoryStream();
        return context;
    }

    private static async Task<string> ReadResponseAsync(HttpContext context)
    {
        context.Response.Body.Position = 0;
        using var reader = new StreamReader(context.Response.Body, leaveOpen: true);
        return await reader.ReadToEndAsync();
    }

    private static HttpResponseMessage JsonResponse(string json)
    {
        var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
        return response;
    }

    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> create) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(create(request));
    }

    private sealed class FakeHttpClientFactory(HttpClient client) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => client;
    }

    private sealed class FakeCredentialRepository(OAuthAccount account) : IOAuthCredentialRepository
    {
        public Task<OAuthAccount?> FindAccountAsync(string accountId, CancellationToken cancellationToken = default)
            => Task.FromResult<OAuthAccount?>(string.Equals(accountId, account.Id, StringComparison.Ordinal) ? account : null);
        public Task<OAuthCredential?> GetCredentialAsync(string accountId, CancellationToken cancellationToken = default)
            => Task.FromResult<OAuthCredential?>(null);
        public Task SaveAsync(OAuthAccount value, OAuthCredential credential, CancellationToken cancellationToken = default)
            => Task.CompletedTask;
        public Task UpdateCredentialAsync(OAuthCredential credential, long expectedRevision, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
        public Task UpdateAccountStateAsync(string accountId, OAuthAccountState state, string? errorCode = null,
            DateTimeOffset? cooldownUntilUtc = null, CancellationToken cancellationToken = default)
            => Task.CompletedTask;
        public Task DeleteAsync(string accountId, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
    }

    private sealed class FakeTokenCoordinator : IOAuthTokenCoordinator
    {
        private int _acquireCount;
        public int InvalidationCount { get; private set; }
        public OAuthAccessTokenLease? RejectedLease { get; private set; }

        public Task<OAuthAccessTokenLease> AcquireAsync(string accountId, CancellationToken cancellationToken = default)
        {
            _acquireCount++;
            var token = _acquireCount == 1 ? "access-token" : "refreshed-token";
            return Task.FromResult(new OAuthAccessTokenLease(accountId, token, DateTimeOffset.UtcNow.AddHours(1),
                Metadata: new Dictionary<string, string> { ["projectId"] = "gateway-project" },
                AccountSubjectId: "subject"));
        }

        public Task<OAuthAccessTokenLease> AcquireAfterRejectedAsync(
            string accountId, OAuthAccessTokenLease rejectedLease, CancellationToken cancellationToken = default)
        {
            RejectedLease = rejectedLease;
            return AcquireAsync(accountId, cancellationToken);
        }

        public Task InvalidateAsync(string accountId, OAuthInvalidationReason reason, CancellationToken cancellationToken = default)
        {
            InvalidationCount++;
            return Task.CompletedTask;
        }
    }
}
