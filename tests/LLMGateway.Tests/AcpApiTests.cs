using System.Diagnostics;
using System.Text;
using System.Text.Json;
using LLMGateway.Core;
using LLMGateway.Infrastructure;
using LLMGateway.Infrastructure.Persistence;
using LLMGateway.Server.Acp;
using LLMGateway.Providers.Acp;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using LLMGateway.Server;
using LLMGateway.Server.OAuth;
using LLMGateway.Core.Usage;

namespace LLMGateway.Tests;

public sealed class AcpApiTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "LLMGateway.Tests", "acp-" + Guid.NewGuid().ToString("N"));
    private AcpAgentConfigurationStore Store => new(new LocalAppDataDirectoryProvider("data", _root));
    private static string FindDotnet()
    {
        var host = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH");
        if (host is not null && File.Exists(host)) return host;
        var name = OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet";
        foreach (var path in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator))
            if (File.Exists(Path.Combine(path, name))) return Path.GetFullPath(Path.Combine(path, name));
        throw new InvalidOperationException("dotnet host unavailable");
    }
    private static string Peer => Path.Combine(AppContext.BaseDirectory, "AcpPeer", "LLMGateway.AcpTestAgent.dll");
    private void Configure(string mode = "ok", int timeout = 10, int concurrency = 2) => Store.Save("test", new AcpAgentOptions { ExecutablePath = FindDotnet(), Arguments = [Peer, mode], RequestTimeoutSeconds = timeout, MaxConcurrency = concurrency, AuthenticationMethod = "cached" });

    [Theory]
    [InlineData(false, false)] [InlineData(false, true)] [InlineData(true, false)] [InlineData(true, true)]
    public async Task Text_contract_preserves_content_and_usage(bool responses, bool streaming)
    {
        Configure();
        var context = new DefaultHttpContext(); context.Response.Body = new MemoryStream();
        var raw = responses ? "{\"model\":\"public\",\"input\":\"hello\"}" : "{\"model\":\"public\",\"messages\":[{\"role\":\"user\",\"content\":\"hello\"}]}";
        var result = await new AcpApiAdapter(Store).ExecuteAsync(context, new Provider("test", "ACP", "", ProviderKind.AcpAgent), raw, "public", "test-model", streaming, responses, CancellationToken.None);
        Assert.True(result.IsSuccessStatusCode, result.Body);
        Assert.Equal(12, result.Tokens.TotalTokens);
        Assert.DoesNotContain("PRIVATE_THOUGHT", result.Body);
        Assert.Contains(streaming ? "ACP_" : "ACP_OK", result.Body);
        if (streaming) Assert.Contains(responses ? "response.completed" : "[DONE]", result.Body);
        else using (var json = JsonDocument.Parse(result.Body!)) Assert.Equal(responses ? "response" : "chat.completion", json.RootElement.GetProperty("object").GetString());
    }
    [Theory]
    [InlineData("eof", 502)] [InlineData("hang", 504)] [InlineData("cancelled", 502)] [InlineData("tool", 502)] [InlineData("v2", 502)] [InlineData("auth", 502)]
    public async Task Failures_do_not_emit_success(string mode, int status)
    {
        Configure(mode, mode == "hang" ? 5 : 10);
        var context = new DefaultHttpContext(); context.Response.Body = new MemoryStream();
        var result = await new AcpApiAdapter(Store).ExecuteAsync(context, new Provider("test", "ACP", "", ProviderKind.AcpAgent), "{\"model\":\"public\",\"input\":\"hello\"}", "public", "test-model", true, true, CancellationToken.None);
        Assert.False(result.IsSuccessStatusCode);
        Assert.Equal(status, result.StatusCode);
        Assert.DoesNotContain("response.completed", result.Body);
        Assert.DoesNotContain("secret should never escape", result.Body);
        if (mode == "hang" && result.Body?.StartsWith('{') == true)
        {
            // A slow test-agent startup can exhaust the budget before SSE starts.
            using var error = JsonDocument.Parse(result.Body);
            Assert.Equal("acp_timeout", error.RootElement.GetProperty("error").GetProperty("code").GetString());
        }
        else if (mode is "eof" or "hang" or "cancelled" or "tool")
        {
            Assert.Contains("response.failed", result.Body);
        }
    }
    [Theory]
    [InlineData("permission")] [InlineData("config")]
    public async Task Permission_and_model_configuration_requests_complete(string mode)
    {
        Configure(mode);
        var context = new DefaultHttpContext(); context.Response.Body = new MemoryStream();
        var result = await new AcpApiAdapter(Store).ExecuteAsync(context, new Provider("test", "ACP", "", ProviderKind.AcpAgent), "{\"model\":\"public\",\"input\":\"hello\"}", "public", "test-model", false, true, CancellationToken.None);
        Assert.True(result.IsSuccessStatusCode, result.Body);
    }
    [Theory]
    [InlineData("ok", "test-model")]
    [InlineData("config", "test-model")]
    [InlineData("catalog-empty", "")]
    [InlineData("catalog-duplicates", "alpha,beta")]
    public async Task Model_catalog_uses_session_new_without_prompt(string mode, string expected)
    {
        Configure(mode);
        var trace = Path.Combine(_root, "catalog-" + Guid.NewGuid().ToString("N") + ".trace");
        Environment.SetEnvironmentVariable("LLMGATEWAY_ACP_TEST_TRACE", trace);
        try
        {
            var models = await new AcpApiAdapter(Store).GetModelsAsync(
                new Provider("test", "ACP", "", ProviderKind.AcpAgent),
                CancellationToken.None);

            Assert.Equal(
                expected.Split(',', StringSplitOptions.RemoveEmptyEntries),
                models.Select(static model => model.ModelId));
            var methods = await File.ReadAllLinesAsync(trace);
            Assert.Equal(["initialize", "session/new"], methods);
            Assert.DoesNotContain("session/prompt", methods);
        }
        finally
        {
            Environment.SetEnvironmentVariable("LLMGATEWAY_ACP_TEST_TRACE", null);
        }
    }

    [Fact]
    public void Model_catalog_parser_ignores_malformed_entries_and_non_model_options()
    {
        using var document = JsonDocument.Parse("""
            {
              "models": { "availableModels": [
                { "modelId": "first", "name": "First" },
                { "modelId": "FIRST", "name": "Duplicate" },
                { "modelId": "" },
                { "modelId": 42 }
              ] },
              "configOptions": [
                { "category": "model", "options": [
                  { "value": "first", "name": "Again" },
                  { "value": "second" },
                  { "value": "" }
                ] },
                { "category": "reasoning", "options": [ { "value": "ignored" } ] }
              ]
            }
            """);

        var models = AcpModelCatalog.Parse(document.RootElement);

        Assert.Equal(["first", "second"], models.Select(static model => model.ModelId));
        Assert.Equal("First", models[0].DisplayName);
        Assert.Null(models[1].DisplayName);
    }

    [Fact]
    public async Task Model_catalog_authentication_error_does_not_leak_upstream_text()
    {
        Configure("auth");
        var exception = await Assert.ThrowsAsync<AcpApiException>(() => new AcpApiAdapter(Store).GetModelsAsync(
            new Provider("test", "ACP", "", ProviderKind.AcpAgent),
            CancellationToken.None));

        Assert.Equal(401, exception.Status);
        Assert.Equal("acp_authentication_required", exception.Code);
        Assert.DoesNotContain("secret", exception.Message, StringComparison.OrdinalIgnoreCase);
    }
    [Theory]
    [InlineData("{\"tools\":[{\"type\":\"function\"}]}", "acp_tools_unverified")]
    [InlineData("{\"temperature\":0.5}", "acp_parameter_unsupported")]
    [InlineData("{\"tool_choice\":\"auto\"}", "acp_tools_unverified")]
    [InlineData("{\"max_output_tokens\":100}", "acp_parameter_unsupported")]
    [InlineData("{\"text\":{\"format\":{\"type\":\"json_schema\"}}}", "acp_parameter_unsupported")]
    [InlineData("{\"parallel_tool_calls\":true}", "acp_tools_unverified")]
    public void Unsupported_controls_fail_before_start(string raw, string code)
    { Assert.Equal(code, Assert.Throws<AcpApiException>(() => AcpApiAdapter.ValidateRequest(raw, true)).Code); }
    [Fact]
    public async Task Missing_model_never_falls_back_to_default()
    {
        Configure(); var context = new DefaultHttpContext(); context.Response.Body = new MemoryStream();
        var result = await new AcpApiAdapter(Store).ExecuteAsync(context, new Provider("test", "ACP", "", ProviderKind.AcpAgent), "{\"model\":\"public\",\"input\":\"hello\"}", "public", "other-model", false, true, CancellationToken.None);
        Assert.Equal(422, result.StatusCode); Assert.Contains("acp_model_unavailable", result.Body);
    }
    [Fact]
    public void Role_and_media_boundaries_are_explicit()
    {
        var prompt = AcpApiAdapter.BuildPrompt("{\"messages\":[{\"role\":\"system\",\"content\":\"system text\"},{\"role\":\"user\",\"content\":\"hi\"}]}");
        Assert.Contains("system text", prompt);
        Assert.Throws<AcpApiException>(() => AcpApiAdapter.BuildPrompt("{\"messages\":[{\"role\":\"tool\",\"content\":\"x\"}]}"));
        Assert.Throws<AcpApiException>(() => AcpApiAdapter.BuildPrompt("{\"messages\":[{\"role\":\"user\",\"content\":[{\"type\":\"image_url\"}]}]}"));
    }
    [Fact]
    public async Task Busy_and_cancellation_release_process_slot()
    {
        Store.Save("test", new AcpAgentOptions { ExecutablePath = FindDotnet(), Arguments = [Peer, "hang"], MaxConcurrency = 1, RequestTimeoutSeconds = 10, AuthenticationMethod = "cached" });
        var adapter = new AcpApiAdapter(Store);
        using var cancelled = new CancellationTokenSource();
        var firstContext = new DefaultHttpContext { RequestAborted = cancelled.Token }; firstContext.Response.Body = new MemoryStream();
        var first = adapter.ExecuteAsync(firstContext, new Provider("test", "ACP", "", ProviderKind.AcpAgent), "{\"model\":\"public\",\"input\":\"hello\"}", "public", "test-model", true, true, cancelled.Token);
        // ExecuteAsync acquires a slot before its first protocol await.
        var secondContext = new DefaultHttpContext(); secondContext.Response.Body = new MemoryStream();
        var second = await adapter.ExecuteAsync(secondContext, new Provider("test", "ACP", "", ProviderKind.AcpAgent), "{\"model\":\"public\",\"input\":\"hello\"}", "public", "test-model", true, true, CancellationToken.None);
        Assert.Equal(429, second.StatusCode);
        cancelled.Cancel(); await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
        Configure();
        var thirdContext = new DefaultHttpContext(); thirdContext.Response.Body = new MemoryStream();
        var third = await adapter.ExecuteAsync(thirdContext, new Provider("test", "ACP", "", ProviderKind.AcpAgent), "{\"model\":\"public\",\"input\":\"hello\"}", "public", "test-model", false, true, CancellationToken.None);
        Assert.True(third.IsSuccessStatusCode, third.Body);
    }
    [Fact]
    public async Task Provider_persists_without_key_or_url_and_launch_is_local()
    {
        var directories = new LocalAppDataDirectoryProvider("data", _root);
        var repository = new SqliteGatewayConfigurationRepository(directories); await repository.InitializeAsync();
        await repository.UpsertProviderAsync(new StoredProvider("test", "ACP", "", "", true, 0, Kind: ProviderKind.AcpAgent));
        var saved = Assert.Single((await repository.LoadAsync()).Providers);
        Assert.Equal(ProviderKind.AcpAgent, saved.Kind); Assert.Empty(saved.ProtectedApiKey);
        Configure(); Assert.Equal(2, Store.Load("test").MaxConcurrency);
        Assert.DoesNotContain("ExecutablePath", JsonSerializer.Serialize(saved));
    }
    [Theory]
    [InlineData(false, true)] [InlineData(true, true)] [InlineData(true, false)]
    public async Task Gateway_routes_both_apis_and_records_real_usage(bool responses, bool store)
    {
        Configure();
        var directories = new LocalAppDataDirectoryProvider("data", _root);
        var repository = new SqliteGatewayConfigurationRepository(directories); await repository.InitializeAsync();
        await repository.UpsertLocalApiKeyAsync(new StoredLocalApiKey("local", "ACP tests", LocalApiKey.ComputeSecretHash("sk-acp-test"), true, DateTime.UtcNow, null));
        await repository.UpsertLocalApiKeyAsync(new StoredLocalApiKey("other", "Other caller", LocalApiKey.ComputeSecretHash("sk-other"), true, DateTime.UtcNow, null));
        await repository.UpsertProviderAsync(new StoredProvider("test", "ACP", "", "", true, 0, Kind: ProviderKind.AcpAgent));
        await repository.UpsertProviderModelAsync(new StoredProviderModel("test-pm", "test", "test-model", "ACP model", GatewayConfigurationJson.SerializeCapabilities(CapabilityProfile.FromSupported(Capability.TextGeneration, Capability.Streaming)), true, 0));
        await using var app = GatewayHost.CreateHost("http://127.0.0.1:0", directories);
        var services = app.Services;
        var runtime = services.GetRequiredService<GatewayRuntimeConfiguration>(); await runtime.ReloadAsync();
        var model = services.GetRequiredService<GatewayCatalog>().GetEnabledModels().Single().PublicModelId;
        var raw = responses ? JsonSerializer.Serialize(new { model, input = "hello", stream = true, store }) : JsonSerializer.Serialize(new { model, messages = new[] { new { role = "user", content = "hello" } } });
        var context = new DefaultHttpContext { RequestServices = services };
        context.Request.Headers.Authorization = "Bearer sk-acp-test";
        context.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(raw));
        context.Response.Body = new MemoryStream();
        if (responses)
            await ResponsesEndpoint.HandleAsync(context, services.GetRequiredService<GatewayAuthenticator>(), runtime, services.GetRequiredService<GatewayCatalog>(),
                services.GetRequiredService<IHttpClientFactory>(), services.GetRequiredService<IUsageLedger>(), services.GetRequiredService<ILoggerFactory>(),
                services.GetRequiredService<ResponsesChatCompletionsAdapter>(), services.GetRequiredService<ICodexResponsesExecutor>(),
                services.GetRequiredService<CodexAccountResolver>(), services.GetRequiredService<AntigravityResponsesAdapter>());
        else await services.GetRequiredService<ChatCompletionProxy>().ForwardAsync(context);
        var body = Encoding.UTF8.GetString(((MemoryStream)context.Response.Body).ToArray());
        Assert.Equal(200, context.Response.StatusCode);
        Assert.Contains(responses ? "response.completed" : "ACP_OK", body);
        var record = Assert.Single(await services.GetRequiredService<IUsageLedger>().GetRecentAsync());
        Assert.Equal(200, record.FinalStatusCode);
        Assert.Equal(12, Assert.Single(record.Attempts).Tokens.TotalTokens);
        if (responses)
        {
            var completedLine = body.Split('\n').Single(l => l.StartsWith("data: ", StringComparison.Ordinal) && l.Contains("\"type\":\"response.completed\"", StringComparison.Ordinal));
            using var completed = JsonDocument.Parse(completedLine[6..]);
            var previous = completed.RootElement.GetProperty("response").GetProperty("id").GetString();
            foreach (var key in new[] { "sk-other", "sk-acp-test" })
            {
                var next = new DefaultHttpContext { RequestServices = services };
                next.Request.Headers.Authorization = "Bearer " + key;
                next.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new { model, input = "continue", previous_response_id = previous })));
                next.Response.Body = new MemoryStream();
                await ResponsesEndpoint.HandleAsync(next, services.GetRequiredService<GatewayAuthenticator>(), runtime, services.GetRequiredService<GatewayCatalog>(),
                    services.GetRequiredService<IHttpClientFactory>(), services.GetRequiredService<IUsageLedger>(), services.GetRequiredService<ILoggerFactory>(),
                    services.GetRequiredService<ResponsesChatCompletionsAdapter>(), services.GetRequiredService<ICodexResponsesExecutor>(),
                    services.GetRequiredService<CodexAccountResolver>(), services.GetRequiredService<AntigravityResponsesAdapter>());
                Assert.Equal(store && key == "sk-acp-test" ? 200 : 409, next.Response.StatusCode);
            }
        }
    }
    [Theory]
    [InlineData(false, "unconfigured", 503, false)]
    [InlineData(true, "unconfigured", 503, false)]
    [InlineData(false, "parameter", 422, false)]
    [InlineData(true, "parameter", 422, false)]
    [InlineData(false, "eof", 502, true)]
    [InlineData(true, "eof", 502, true)]
    public async Task Gateway_counts_an_upstream_attempt_only_after_sending_prompt(bool responses, string mode, int status, bool sent)
    {
        if (mode != "unconfigured") Configure(mode);
        var directories = new LocalAppDataDirectoryProvider("data", _root);
        var repository = new SqliteGatewayConfigurationRepository(directories);
        await repository.InitializeAsync();
        await repository.UpsertLocalApiKeyAsync(new StoredLocalApiKey("local", "ACP tests", LocalApiKey.ComputeSecretHash("sk-acp-test"), true, DateTime.UtcNow, null));
        await repository.UpsertProviderAsync(new StoredProvider("test", "ACP", "", "", true, 0, Kind: ProviderKind.AcpAgent));
        await repository.UpsertProviderModelAsync(new StoredProviderModel("test-pm", "test", "test-model", "ACP model", GatewayConfigurationJson.SerializeCapabilities(CapabilityProfile.FromSupported(Capability.TextGeneration)), true, 0));
        await using var app = GatewayHost.CreateHost("http://127.0.0.1:0", directories);
        var services = app.Services;
        var runtime = services.GetRequiredService<GatewayRuntimeConfiguration>();
        await runtime.ReloadAsync();
        var catalog = services.GetRequiredService<GatewayCatalog>();
        var model = Assert.Single(catalog.GetEnabledModels()).PublicModelId;
        var raw = responses
            ? JsonSerializer.Serialize(new { model, input = "hello" })
            : JsonSerializer.Serialize(new { model, messages = new[] { new { role = "user", content = "hello" } } });
        if (mode == "parameter")
        {
            var request = System.Text.Json.Nodes.JsonNode.Parse(raw)!.AsObject();
            request["temperature"] = 0.5;
            raw = request.ToJsonString();
        }
        var context = new DefaultHttpContext { RequestServices = services, Response = { Body = new MemoryStream() } };
        context.Request.Headers.Authorization = "Bearer sk-acp-test";
        context.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(raw));
        var ledger = services.GetRequiredService<IUsageLedger>();
        if (responses)
            await ResponsesEndpoint.HandleAsync(context, services.GetRequiredService<GatewayAuthenticator>(), runtime, catalog,
                services.GetRequiredService<IHttpClientFactory>(), ledger, services.GetRequiredService<ILoggerFactory>(),
                services.GetRequiredService<ResponsesChatCompletionsAdapter>(), services.GetRequiredService<ICodexResponsesExecutor>(),
                services.GetRequiredService<CodexAccountResolver>(), services.GetRequiredService<AntigravityResponsesAdapter>());
        else
            await services.GetRequiredService<ChatCompletionProxy>().ForwardAsync(context);

        Assert.Equal(status, context.Response.StatusCode);
        var record = Assert.Single(await ledger.GetRecentAsync());
        Assert.Equal(status, record.FinalStatusCode);
        Assert.Equal(sent ? LogicalRequestStatus.Failed : LogicalRequestStatus.Rejected, record.FinalStatus);
        if (sent)
            Assert.Equal("acp_connection_closed", Assert.Single(record.Attempts).FailureReason);
        else
            Assert.Empty(record.Attempts);
    }

    [Fact]
    public void Text_profile_never_advertises_unimplemented_capabilities()
    {
        var profile = AcpAgentOptions.ConstrainCapabilities(CapabilityProfile.FromSupported(Capability.TextGeneration, Capability.ToolCalling, Capability.Vision));
        Assert.Equal(CapabilityState.Supported, profile.GetState(Capability.TextGeneration));
        Assert.Equal(CapabilityState.Unsupported, profile.GetState(Capability.ToolCalling));
        Assert.Equal(CapabilityState.Unsupported, profile.GetState(Capability.Vision));
    }


    [Fact]
    public async Task Legacy_shared_profile_is_rejected_by_inference_and_model_discovery()
    {
        Store.Save("test", new AcpAgentOptions { ExecutablePath = FindDotnet(), Arguments = [Peer], AuthenticationMethod = "cached", UseIsolatedProfile = false });
        var adapter = new AcpApiAdapter(Store);
        var provider = new Provider("test", "ACP", "", ProviderKind.AcpAgent);
        var capture = new AcpExecutionCapture();
        var context = new DefaultHttpContext { Response = { Body = new MemoryStream() } };
        var result = await adapter.ExecuteAsync(context, provider, """{"model":"public","input":"hello"}""", "public", "test-model", true, true, CancellationToken.None, capture);
        Assert.Equal(503, result.StatusCode);
        Assert.Equal("acp_isolated_profile_required", capture.FailureCode);
        Assert.False(capture.PromptSent);
        var exception = await Assert.ThrowsAsync<AcpApiException>(() => adapter.GetModelsAsync(provider, CancellationToken.None));
        Assert.Equal("acp_isolated_profile_required", exception.Code);
        Assert.False(Directory.Exists(Path.Combine(Store.GetDirectory("test"), "profile")));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Backpressured_stream_times_out_without_holding_the_provider_slot(bool responses)
    {
        Configure("ok", timeout: 5, concurrency: 1);
        var adapter = new AcpApiAdapter(Store);
        var provider = new Provider("test", "ACP", "", ProviderKind.AcpAgent);
        await using var blocked = new BackpressuredStream();
        var context = new DefaultHttpContext { Response = { Body = blocked } };
        var raw = responses ? """{"model":"public","input":"hello"}""" : """{"model":"public","messages":[{"role":"user","content":"hello"}]}""";
        var capture = new AcpExecutionCapture();

        var result = await adapter.ExecuteAsync(context, provider, raw, "public", "test-model", true, responses, CancellationToken.None, capture)
            .WaitAsync(TimeSpan.FromSeconds(20));

        Assert.Equal(504, result.StatusCode);
        Assert.Equal("acp_timeout", capture.FailureCode);
        Assert.True(capture.PromptSent);
        Assert.False(capture.Completed);
        Assert.True(blocked.WriteAttempted);
        Assert.False(blocked.ConcurrentWrite);
        // The independent recovery call launches another test agent process. Give it
        // its own startup budget without changing the adapter, provider, or slot count.
        Configure("ok", timeout: 20, concurrency: 1);
        var next = new DefaultHttpContext { Response = { Body = new MemoryStream() } };
        var recovered = await adapter.ExecuteAsync(next, provider, raw, "public", "test-model", false, responses, CancellationToken.None)
            .WaitAsync(TimeSpan.FromSeconds(25));
        Assert.True(recovered.IsSuccessStatusCode, recovered.Body);
    }

    private sealed class BackpressuredStream : MemoryStream
    {
        private int _writes;
        private int _writeAttempts;
        public bool WriteAttempted => Volatile.Read(ref _writeAttempts) > 0;
        public bool ConcurrentWrite { get; private set; }

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            => WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _writeAttempts);
            if (Interlocked.Increment(ref _writes) > 1) ConcurrentWrite = true;
            try { await Task.Delay(Timeout.Infinite, cancellationToken); }
            finally { Interlocked.Decrement(ref _writes); }
        }
    }
    public void Dispose() { Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools(); if (Directory.Exists(_root)) Directory.Delete(_root, true); }
}
