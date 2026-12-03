using System.Text;
using System.Text.Json;
using LLMGateway.Core;
using LLMGateway.Infrastructure;
using LLMGateway.Infrastructure.Persistence;
using LLMGateway.Server;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace LLMGateway.Tests;

/// <summary>
/// DeepSeek 思考模式 reasoning_content 回传兼容层。
/// 上游规则（api-docs.deepseek.com/guides/thinking_mode）：请求带 tools 时，工具循环里的
/// assistant(tool_calls) 必须回传 reasoning_content，缺字段直接 400
/// 「The `reasoning_content` in the thinking mode must be passed back to the API.」，
/// 客户端（含 DSH 的 pi-ai 适配器）普遍会丢该字段，所以由网关补齐。
/// 使用临时数据目录 + 本地假上游，不触碰真实 %LOCALAPPDATA%\LLMGateway 与运行中的网关。
/// </summary>
public sealed class DeepSeekThinkingReplayTests : IAsyncLifetime
{
    private const string ApiKey = "sk-local-thinking-replay-test";
    private const string UpstreamReasoning = "THINK: 需要先调用工具";
    private const string ToolCallId = "call_replay_0001";

    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), "llm-gateway-replay-tests-" + Guid.NewGuid().ToString("N"));
    private readonly List<string> _upstreamBodies = [];
    private WebApplication _app = null!;
    private WebApplication _upstream = null!;
    private HttpClient _client = null!;

    public async Task InitializeAsync()
    {
        _upstream = await StartFakeUpstreamAsync();

        var dataDirectories = new LocalAppDataDirectoryProvider("LLMGateway", _tempDir);
        var repository = new SqliteGatewayConfigurationRepository(dataDirectories);
        await repository.InitializeAsync();

        var protector = new WindowsDpapiSecretProtector();
        await repository.UpsertLocalApiKeyAsync(new StoredLocalApiKey(
            "test-key", "Desktop", LocalApiKey.ComputeSecretHash(ApiKey), true, DateTime.UtcNow, null));
        // 本地假上游不是 api.deepseek.com，用配置把它登记为需要回传的「等价位」上游。
        await repository.SetAppSettingAsync("Upstream.ThinkingReplayHosts", "127.0.0.1");
        await repository.UpsertProviderAsync(new StoredProvider(
            "deepseek-stub", "DeepSeek Stub", _upstream.Urls.First() + "/v1", protector.Protect("stub-secret"), true, 0));
        await repository.UpsertProviderModelAsync(new StoredProviderModel(
            "deepseek-stub-model", "deepseek-stub", "deepseek-flash", "DeepSeek-V4.1-Flash",
            GatewayConfigurationJson.SerializeCapabilities(CapabilityProfile.FromSupported(Capability.TextGeneration, Capability.ToolCalling)),
            true, 0));

        _app = GatewayHost.CreateHost("http://127.0.0.1:0", dataDirectories);
        await _app.StartAsync();
        _client = new HttpClient { BaseAddress = new Uri(_app.Urls.First()) };
    }

    public async Task DisposeAsync()
    {
        _client?.Dispose();
        if (_app is not null)
        {
            await _app.StopAsync();
            await _app.DisposeAsync();
        }

        if (_upstream is not null)
        {
            await _upstream.StopAsync();
            await _upstream.DisposeAsync();
        }

        try
        {
            Directory.Delete(_tempDir, recursive: true);
        }
        catch
        {
            // 临时目录清理失败不影响测试结论。
        }
    }

    [Fact]
    public void Apply_fills_missing_reasoning_content_with_cached_reasoning()
    {
        const string body = """
            {"model":"deepseek-flash","messages":[
              {"role":"user","content":"hi"},
              {"role":"assistant","content":"","tool_calls":[{"id":"c1","type":"function","function":{"name":"f","arguments":"{}"}}]},
              {"role":"tool","tool_call_id":"c1","content":"ok"}]}
            """;

        var rewritten = DeepSeekThinkingReplay.Apply(body, id => id == "c1" ? "REAL" : null);
        using var document = JsonDocument.Parse(rewritten);
        var assistant = document.RootElement.GetProperty("messages")[1];
        Assert.Equal("REAL", assistant.GetProperty("reasoning_content").GetString());
        // 其余字段原样保留。
        Assert.Equal(string.Empty, assistant.GetProperty("content").GetString());
        Assert.Equal("c1", assistant.GetProperty("tool_calls")[0].GetProperty("id").GetString());
    }

    [Fact]
    public void Apply_uses_empty_string_when_nothing_is_cached()
    {
        const string body = """
            {"model":"deepseek-flash","messages":[
              {"role":"assistant","content":"","tool_calls":[{"id":"c9","type":"function","function":{"name":"f","arguments":"{}"}}]}]}
            """;

        var rewritten = DeepSeekThinkingReplay.Apply(body, _ => null);
        using var document = JsonDocument.Parse(rewritten);
        Assert.Equal(string.Empty, document.RootElement.GetProperty("messages")[0].GetProperty("reasoning_content").GetString());
    }

    [Fact]
    public void Apply_normalizes_null_reasoning_and_drops_empty_reasoning_details()
    {
        const string body = """
            {"model":"deepseek-flash","messages":[
              {"role":"assistant","content":"","reasoning_content":null,"reasoning_details":[],
               "tool_calls":[{"id":"c2","type":"function","function":{"name":"f","arguments":"{}"}}]}]}
            """;

        var rewritten = DeepSeekThinkingReplay.Apply(body, _ => "REAL");
        using var document = JsonDocument.Parse(rewritten);
        var assistant = document.RootElement.GetProperty("messages")[0];
        Assert.Equal("REAL", assistant.GetProperty("reasoning_content").GetString());
        Assert.False(assistant.TryGetProperty("reasoning_details", out _));
    }

    [Fact]
    public void Apply_leaves_requests_without_tool_call_assistants_untouched()
    {
        const string body = """
            {"model":"deepseek-flash","messages":[{"role":"user","content":"hi"},{"role":"assistant","content":"hello"}]}
            """;

        Assert.False(DeepSeekThinkingReplay.NeedsReplay(body));
        Assert.Equal(body, DeepSeekThinkingReplay.Apply(body, _ => "REAL"));
    }

    [Fact]
    public void Apply_preserves_empty_reasoning_details_on_assistant_without_replay()
    {
        const string body = """
            {"messages":[{"role":"assistant","content":"hello","reasoning_details":[]}]}
            """;

        using var document = JsonDocument.Parse(DeepSeekThinkingReplay.Apply(body));
        Assert.True(document.RootElement.GetProperty("messages")[0].TryGetProperty("reasoning_details", out var details));
        Assert.Equal(JsonValueKind.Array, details.ValueKind);
    }

    [Fact]
    public void NeedsReplay_is_false_when_reasoning_content_is_already_a_string()
    {
        const string body = """
            {"messages":[{"role":"assistant","content":"","reasoning_content":"","tool_calls":[{"id":"c3"}]}]}
            """;

        Assert.False(DeepSeekThinkingReplay.NeedsReplay(body));
    }

    [Theory]
    [InlineData("https://api.deepseek.com/v1", true)]
    [InlineData("https://api.deepseek.com", true)]
    [InlineData("https://deepseek.com/v1", false)]
    [InlineData("https://api.siliconflow.cn/v1", false)]
    [InlineData("not-a-url", false)]
    public void IsDeepSeekHost_only_matches_the_official_host(string baseUrl, bool expected)
        => Assert.Equal(expected, DeepSeekThinkingReplay.IsDeepSeekHost(baseUrl));

    [Fact]
    public void IsDeepSeekHost_matches_configured_extra_hosts()
        => Assert.True(DeepSeekThinkingReplay.IsDeepSeekHost("https://deepseek-mirror.example/v1", ["deepseek-mirror.example"]));

    [Fact]
    public void ReasoningCache_round_trips_and_scopes_per_provider()
    {
        var cache = new DeepSeekReasoningCache();
        var caller = GatewayAuthenticationPartition.ForLocalApiKey("client");
        cache.Remember(caller, "p1", ["c1", "c2"], "THINK");
        Assert.Equal("THINK", cache.TryGetReasoning(caller, "p1", "c1"));
        Assert.Equal("THINK", cache.TryGetReasoning(caller, "p1", "c2"));
        Assert.Null(cache.TryGetReasoning(caller, "p2", "c1"));
        Assert.Null(cache.TryGetReasoning(caller, "p1", "unknown"));
    }

    [Fact]
    public void ReasoningCache_scopes_per_provider_credential()
    {
        var cache = new DeepSeekReasoningCache();
        var caller = GatewayAuthenticationPartition.ForLocalApiKey("client");
        cache.Remember(caller, "provider", ["call"], "first-key reasoning", "credential-1");
        cache.Remember(caller, "provider", ["call"], "second-key reasoning", "credential-2");

        Assert.Equal("first-key reasoning", cache.TryGetReasoning(caller, "provider", "call", "credential-1"));
        Assert.Equal("second-key reasoning", cache.TryGetReasoning(caller, "provider", "call", "credential-2"));
        Assert.Null(cache.TryGetReasoning(caller, "provider", "call"));
    }

    [Fact]
    public void Cache_requires_the_authenticated_caller_partition()
    {
        var cache = new DeepSeekReasoningCache();
        var first = GatewayAuthenticationPartition.ForLocalApiKey("first");
        var second = GatewayAuthenticationPartition.ForLocalApiKey("second");

        cache.Remember(first, "provider", ["call"], "first", "credential");
        cache.Remember(second, "provider", ["call"], "second", "credential");
        cache.Remember(null, "provider", ["call"], "internal", "credential");

        Assert.Equal("first", cache.TryGetReasoning(first, "provider", "call", "credential"));
        Assert.Equal("second", cache.TryGetReasoning(second, "provider", "call", "credential"));
        Assert.Null(cache.TryGetReasoning(null, "provider", "call", "credential"));
    }

    [Fact]
    public void ReasoningCache_does_not_collide_when_parts_contain_separator_like_text()
    {
        var cache = new DeepSeekReasoningCache();
        var caller = GatewayAuthenticationPartition.ForLocalApiKey("client");
        cache.Remember(caller, "a|b", ["c"], "first");
        cache.Remember(caller, "a", ["b|c"], "second");

        Assert.Equal("first", cache.TryGetReasoning(caller, "a|b", "c"));
        Assert.Equal("second", cache.TryGetReasoning(caller, "a", "b|c"));
    }

    [Fact]
    public void ReasoningCache_cleanup_releases_expired_entries()
    {
        var now = DateTimeOffset.UtcNow;
        var cache = new DeepSeekReasoningCache(10, 4096, () => now);
        var caller = GatewayAuthenticationPartition.ForLocalApiKey("client");
        cache.Remember(caller, "provider", ["call"], "reasoning");

        now = now.AddHours(2);

        Assert.Equal(1, cache.CleanupExpiredEntries());
        Assert.Null(cache.TryGetReasoning(caller, "provider", "call"));
        Assert.Equal(0, cache.CurrentBytes);
    }

    [Fact]
    public void ReasoningCache_evicts_oldest_entries_to_stay_within_total_byte_budget()
    {
        const int budget = 150;
        var cache = new DeepSeekReasoningCache(10, budget, () => DateTimeOffset.UtcNow);
        var caller = GatewayAuthenticationPartition.ForLocalApiKey("client");
        cache.Remember(caller, "p", ["c1"], "reasoning");

        Assert.Equal("reasoning", cache.TryGetReasoning(caller, "p", "c1"));

        cache.Remember(caller, "p", ["c2"], "reasoning");

        Assert.Null(cache.TryGetReasoning(caller, "p", "c1"));
        Assert.Equal("reasoning", cache.TryGetReasoning(caller, "p", "c2"));
        Assert.InRange(cache.CurrentBytes, 1, budget);
    }

    [Fact]
    public void ReasoningReader_collects_streaming_reasoning_and_tool_call_ids()
    {
        var reasoning = new StringBuilder();
        var toolCallIds = new List<string>();
        DeepSeekReasoningReader.ReadChunk("{\"choices\":[{\"delta\":{\"reasoning_content\":\"AB\"}}]}", reasoning, toolCallIds);
        DeepSeekReasoningReader.ReadChunk("{\"choices\":[{\"delta\":{\"reasoning_content\":\"C\",\"tool_calls\":[{\"index\":0,\"id\":\"call_x\"}]}}]}", reasoning, toolCallIds);
        DeepSeekReasoningReader.ReadChunk("[DONE]", reasoning, toolCallIds);

        Assert.Equal("ABC", reasoning.ToString());
        Assert.Equal(["call_x"], toolCallIds);
    }

    [Fact]
    public async Task Gateway_replays_reasoning_content_for_the_following_tool_loop_request()
    {
        // 第 1 轮：上游返回 reasoning_content + tool_calls，网关应把它按 tool_call id 记住。
        var (firstStatus, firstResponseBody) = await PostAsync(ToolRequest());
        Assert.Equal(System.Net.HttpStatusCode.OK, firstStatus);
        Assert.True(ReadForwardedRequestByteCount(firstResponseBody) > 0);

        // 第 2 轮：客户端（模拟 DSH/pi-ai）回传的 assistant 丢了 reasoning_content，网关必须补齐。
        _upstreamBodies.Clear();
        var (secondStatus, secondResponseBody) = await PostAsync(ToolFollowUpRequest());
        Assert.Equal(System.Net.HttpStatusCode.OK, secondStatus);
        Assert.True(ReadForwardedRequestByteCount(secondResponseBody) > 0);

        var forwarded = Assert.Single(_upstreamBodies);
        using var document = JsonDocument.Parse(forwarded);
        var assistant = document.RootElement.GetProperty("messages")
            .EnumerateArray()
            .Single(message => message.GetProperty("role").GetString() == "assistant" && message.TryGetProperty("tool_calls", out _));
        Assert.Equal(UpstreamReasoning, assistant.GetProperty("reasoning_content").GetString());
    }

    private static string ToolRequest() =>
        "{\"model\":\"DeepSeek Stub/DeepSeek-V4.1-Flash\",\"max_tokens\":16,\"messages\":[{\"role\":\"user\",\"content\":\"调用工具\"}]," +
        "\"tools\":[{\"type\":\"function\",\"function\":{\"name\":\"lookup\",\"description\":\"d\",\"parameters\":{\"type\":\"object\",\"properties\":{}}}}]}";

    private static string ToolFollowUpRequest() =>
        "{\"model\":\"DeepSeek Stub/DeepSeek-V4.1-Flash\",\"max_tokens\":16,\"messages\":[" +
        "{\"role\":\"user\",\"content\":\"调用工具\"}," +
        "{\"role\":\"assistant\",\"content\":\"\",\"tool_calls\":[{\"id\":\"" + ToolCallId + "\",\"type\":\"function\",\"function\":{\"name\":\"lookup\",\"arguments\":\"{}\"}}]}," +
        "{\"role\":\"tool\",\"tool_call_id\":\"" + ToolCallId + "\",\"content\":\"ok\"}]," +
        "\"tools\":[{\"type\":\"function\",\"function\":{\"name\":\"lookup\",\"description\":\"d\",\"parameters\":{\"type\":\"object\",\"properties\":{}}}}]}";

    private async Task<(System.Net.HttpStatusCode Status, string Body)> PostAsync(string payload)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/v1/chat/completions");
        request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", ApiKey);
        request.Content = new StringContent(payload, Encoding.UTF8, "application/json");
        var response = await _client.SendAsync(request);
        return (response.StatusCode, await response.Content.ReadAsStringAsync());
    }

    /// <summary>本地假上游：记录请求体，并按「思考模式 + 工具调用」返回 reasoning_content + tool_calls。</summary>
    private async Task<WebApplication> StartFakeUpstreamAsync()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        var app = builder.Build();
        app.MapPost("/v1/chat/completions", async (HttpContext context) =>
        {
            using var reader = new StreamReader(context.Request.Body);
            var body = await reader.ReadToEndAsync();
            _upstreamBodies.Add(body);
            return Results.Json(new
            {
                fixture_request_bytes = Encoding.UTF8.GetByteCount(body),
                id = "stub-completion",
                @object = "chat.completion",
                model = "deepseek-flash",
                choices = new[]
                {
                    new
                    {
                        index = 0,
                        message = new
                        {
                            role = "assistant",
                            content = string.Empty,
                            reasoning_content = UpstreamReasoning,
                            tool_calls = new[]
                            {
                                new { id = ToolCallId, type = "function", function = new { name = "lookup", arguments = "{}" } },
                            },
                        },
                        finish_reason = "tool_calls",
                    },
                },
                usage = new { prompt_tokens = 1, completion_tokens = 1, total_tokens = 2 },
            });
        });
        await app.StartAsync();
        return app;
    }

    private static int ReadForwardedRequestByteCount(string responseBody)
    {
        using var document = JsonDocument.Parse(responseBody);
        return document.RootElement.GetProperty("fixture_request_bytes").GetInt32();
    }
}
