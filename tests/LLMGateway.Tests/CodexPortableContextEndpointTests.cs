using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using LLMGateway.Core;
using LLMGateway.Core.Usage;
using LLMGateway.Infrastructure;
using LLMGateway.Infrastructure.Persistence;
using LLMGateway.Providers;
using LLMGateway.Providers.Protocols;
using LLMGateway.Server;
using LLMGateway.Server.OAuth;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace LLMGateway.Tests;

public sealed class CodexPortableContextEndpointTests
{
    [Theory]
    [InlineData(false, false, false)]
    [InlineData(false, false, true)]
    [InlineData(false, true, false)]
    [InlineData(false, true, true)]
    [InlineData(true, false, false)]
    [InlineData(true, false, true)]
    [InlineData(true, true, false)]
    [InlineData(true, true, true)]
    public async Task Built_in_title_model_routes_without_a_public_mapping_and_marks_only_when_enabled(
        bool streaming, bool portable, bool marker)
    {
        var root = Path.Combine(Path.GetTempPath(), "llmgateway-native-title-" + Guid.NewGuid().ToString("N"));
        var directories = new LocalAppDataDirectoryProvider("LLMGateway", root);
        var repository = new SqliteGatewayConfigurationRepository(directories);
        await repository.InitializeAsync();
        await repository.UpsertLocalApiKeyAsync(new StoredLocalApiKey(
            "local", "Title tests", LocalApiKey.ComputeSecretHash("sk-portable-test"), true, DateTime.UtcNow, null));
        await repository.UpsertProviderAsync(new StoredProvider(
            "codex-oauth", "OpenAI", "", "", true, 0, Kind: ProviderKind.CodexOAuth));
        await repository.UpsertProviderModelAsync(new StoredProviderModel("codex-model", "codex-oauth", "gpt-test", "GPT test", "{}", true, 0));
        await repository.SetAppSettingAsync(GatewayRuntimeConfiguration.PortableContextSettingKey, portable ? "true" : "false");
        await repository.SetAppSettingAsync(GatewayRuntimeConfiguration.SessionTitlePrefixSettingKey, marker ? "true" : "false");
        var app = GatewayHost.CreateHost("http://127.0.0.1:0", directories);
        try
        {
            var services = app.Services;
            var runtime = services.GetRequiredService<GatewayRuntimeConfiguration>();
            await runtime.ReloadAsync();
            var catalog = services.GetRequiredService<GatewayCatalog>();
            var resolver = new CodexInternalModelRouteResolver(new FakeAccounts());
            const string title = "{\"title\":\"修复标题\",\"description\":\"Keep description\"}";
            var response = JsonNode.Parse($$"""
                {"id":"resp-title","status":"completed","output":[{"type":"message","role":"assistant","content":[{"type":"output_text","text":{{JsonSerializer.Serialize(title)}}}]}]}
                """)!;
            var payload = streaming
                ? "event: response.output_item.done\ndata: " + new JsonObject { ["type"] = "response.output_item.done", ["output_index"] = 0, ["item"] = response["output"]![0]!.DeepClone() }.ToJsonString() +
                  "\n\nevent: response.completed\ndata: " + new JsonObject { ["type"] = "response.completed", ["response"] = response }.ToJsonString() + "\n\n"
                : response.ToJsonString();
            var request = JsonNode.Parse("""{"model":"gpt-5.6-luna","input":"title fixture","client_metadata":{"x-codex-turn-metadata":"{\"request_kind\":\"turn\",\"thread_source\":\"thread_title\"}"}}""")!.AsObject();
            request["stream"] = streaming;
            var executor = new RecordingCodexExecutor(payload);
            var ledger = new InMemoryUsageLedger();
            var result = await SendAsync(request.ToJsonString(), "unused", services, runtime, catalog, ledger, executor, resolver);
            Assert.Equal(200, result.StatusCode);
            var generated = JsonNode.Parse(ReadTitleText(result.Body, streaming))!;
            Assert.Equal(portable && marker ? "G:修复标题" : "修复标题", generated["title"]!.GetValue<string>());
            Assert.Equal("Keep description", generated["description"]!.GetValue<string>());
            Assert.Equal("gpt-5.6-luna", JsonNode.Parse(Assert.Single(executor.Requests))!["model"]!.GetValue<string>());
            Assert.Equal(ProviderKind.CodexOAuth, Assert.Single(executor.Providers).Kind);
            Assert.Equal("account", Assert.Single(executor.AccountIds));
            Assert.Equal("gpt-5.6-luna", Assert.Single(await ledger.GetRecentAsync()).PublicModelId);
            Assert.Null(catalog.FindEnabledByPublicModelId("gpt-5.6-luna"));

            var failed = await SendAsync(request.ToJsonString(), "unused", services, runtime, catalog, new InMemoryUsageLedger(),
                new FailingCodexExecutor(HttpStatusCode.Forbidden, "{\"error\":{\"message\":\"title unavailable\"}}"), resolver);
            Assert.Equal(403, failed.StatusCode);
            Assert.Equal("{\"error\":{\"message\":\"title unavailable\"}}", failed.Body);

            foreach (var unknown in new[] { "gpt-5.6-luna-extra", "gpt-5.6-terra", "GPT-5.6-LUNA" })
            {
                request["model"] = unknown;
                var rejected = await SendAsync(request.ToJsonString(), "unused", services, runtime, catalog, new InMemoryUsageLedger(), new RecordingCodexExecutor(), resolver);
                Assert.Equal(404, rejected.StatusCode);
            }
            request["model"] = "gpt-5.6-luna";
            request.Remove("client_metadata");
            var ordinary = await SendAsync(request.ToJsonString(), "unused", services, runtime, catalog, new InMemoryUsageLedger(), new RecordingCodexExecutor(), resolver);
            Assert.Equal(404, ordinary.StatusCode);

            request["client_metadata"] = new JsonObject { ["x-codex-turn-metadata"] = "{\"thread_source\":\"thread_title\"}" };
            var mappedProvider = new Provider("codex-oauth", "OpenAI", "", ProviderKind.CodexOAuth);
            var mappedModel = new ProviderModel("explicit-title", mappedProvider.Id, "mapped-title-model", CapabilityProfile.Empty);
            catalog.ReplaceAll([mappedProvider], [mappedModel], [ExposedModel.Direct(
                "gpt-5.6-luna", "Explicit title mapping", new DirectModelMapping(mappedModel.Id))]);
            var mappedExecutor = new RecordingCodexExecutor(payload);
            var mapped = await SendAsync(request.ToJsonString(), "unused", services, runtime, catalog,
                new InMemoryUsageLedger(), mappedExecutor, resolver);
            Assert.Equal(200, mapped.StatusCode);
            Assert.Equal("mapped-title-model", JsonNode.Parse(Assert.Single(mappedExecutor.Requests))!["model"]!.GetValue<string>());

            catalog.ReplaceAll([], [], []);
            var unavailable = await SendAsync(request.ToJsonString(), "unused", services, runtime, catalog, new InMemoryUsageLedger(), new RecordingCodexExecutor(), resolver);
            Assert.Equal(503, unavailable.StatusCode);
            Assert.Contains("internal_model_route_unavailable", unavailable.Body);
        }
        finally
        {
            await app.DisposeAsync();
            try { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); }
            catch (IOException) { }
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Hidden_auto_review_uses_the_first_party_codex_oauth_executor_for_json_and_sse(bool streaming)
    {
        var root = Path.Combine(Path.GetTempPath(), "llmgateway-auto-review-route-" + Guid.NewGuid().ToString("N"));
        var directories = new LocalAppDataDirectoryProvider("LLMGateway", root);
        var repository = new SqliteGatewayConfigurationRepository(directories);
        await repository.InitializeAsync();
        await repository.UpsertLocalApiKeyAsync(new StoredLocalApiKey(
            "local", "Reviewer route tests", LocalApiKey.ComputeSecretHash("sk-portable-test"), true, DateTime.UtcNow, null));
        await repository.UpsertProviderAsync(new StoredProvider(
            "codex-oauth", "OpenAI", "", "", true, 0, TimeoutSeconds: 10, Kind: ProviderKind.CodexOAuth));
        await repository.UpsertProviderModelAsync(new StoredProviderModel("codex-model", "codex-oauth", "gpt-test", "GPT test", "{}", true, 0));

        var app = GatewayHost.CreateHost("http://127.0.0.1:0", directories);
        try
        {
            var services = app.Services;
            var runtime = services.GetRequiredService<GatewayRuntimeConfiguration>();
            await runtime.ReloadAsync();
            var catalog = services.GetRequiredService<GatewayCatalog>();
            var message = new JsonObject
            {
                ["type"] = "message",
                ["role"] = "assistant",
                ["content"] = new JsonArray(new JsonObject { ["type"] = "output_text", ["text"] = "approved" })
            };
            var response = new JsonObject
            {
                ["id"] = "resp-review",
                ["object"] = "response",
                ["status"] = "completed",
                ["output"] = new JsonArray(message.DeepClone())
            };
            var responseBody = streaming
                ? "event: response.output_item.done\ndata: " + new JsonObject
                    { ["type"] = "response.output_item.done", ["item"] = message.DeepClone() }.ToJsonString() +
                  "\n\nevent: response.completed\ndata: " + new JsonObject
                    { ["type"] = "response.completed", ["response"] = response }.ToJsonString() + "\n\n"
                : response.ToJsonString();
            var executor = new RecordingCodexExecutor(responseBody);
            var requestBody = JsonSerializer.Serialize(new { model = "codex-auto-review", stream = streaming, input = "review this approval request" });

            var ledger = services.GetRequiredService<IUsageLedger>();
            var result = await SendAsync(requestBody, "codex-auto-review", services, runtime, catalog,
                ledger, executor, new CodexInternalModelRouteResolver(new FakeAccounts()));

            Assert.Equal(StatusCodes.Status200OK, result.StatusCode);
            Assert.Single(executor.Requests);
            using var upstream = JsonDocument.Parse(executor.Requests[0]);
            Assert.Equal("codex-auto-review", upstream.RootElement.GetProperty("model").GetString());
            Assert.Equal("codex-oauth", Assert.Single(executor.Providers).Id);
            Assert.Equal("account", Assert.Single(executor.AccountIds));
            Assert.Equal(streaming, Assert.Single(executor.StreamingRequests));
            Assert.Contains("approved", result.Body, StringComparison.Ordinal);
            var recorded = Assert.Single(await ledger.GetRecentAsync());
            Assert.Equal("codex-auto-review", recorded.PublicModelId);
            Assert.Equal("codex-auto-review", Assert.Single(recorded.Attempts).UpstreamModelId);

            var failed = await SendAsync(requestBody, "codex-auto-review", services, runtime, catalog,
                new InMemoryUsageLedger(), new FailingCodexExecutor(HttpStatusCode.Forbidden, "{\"error\":{\"message\":\"review unavailable\"}}"),
                new CodexInternalModelRouteResolver(new FakeAccounts()));
            Assert.Equal(StatusCodes.Status403Forbidden, failed.StatusCode);
            Assert.DoesNotContain("approved", failed.Body);

            var vendor = new Provider("vendor", "Vendor", "https://example.invalid/v1");
            catalog.ReplaceAll([vendor], [new ProviderModel("vendor-model", vendor.Id, "chat")], []);
            var unexpected = new RecordingCodexExecutor();
            var unavailable = await SendAsync(requestBody, "codex-auto-review", services, runtime, catalog,
                new InMemoryUsageLedger(), unexpected, new CodexInternalModelRouteResolver(new FakeAccounts()));
            Assert.Equal(StatusCodes.Status503ServiceUnavailable, unavailable.StatusCode);
            Assert.Empty(unexpected.Requests);
        }
        finally
        {
            await app.DisposeAsync();
            try { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); }
            catch (IOException) { }
        }
    }


    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Thread_title_marker_requires_both_compatible_context_and_the_title_prefix_setting(bool streaming)
    {
        var root = Path.Combine(Path.GetTempPath(), "llmgateway-title-prefix-endpoint-" + Guid.NewGuid().ToString("N"));
        var directories = new LocalAppDataDirectoryProvider("LLMGateway", root);
        var repository = new SqliteGatewayConfigurationRepository(directories);
        await repository.InitializeAsync();
        await repository.UpsertLocalApiKeyAsync(new StoredLocalApiKey(
            "local", "Title prefix tests", LocalApiKey.ComputeSecretHash("sk-portable-test"), true, DateTime.UtcNow, null));
        await repository.UpsertProviderAsync(new StoredProvider(
            "codex-oauth", "OpenAI", "", "", true, 0, TimeoutSeconds: 10, Kind: ProviderKind.CodexOAuth));
        await repository.UpsertProviderModelAsync(new StoredProviderModel("codex-model", "codex-oauth", "gpt-test", "GPT test", "{}", true, 0));
        await repository.SetAppSettingAsync(GatewayRuntimeConfiguration.PortableContextSettingKey, "true");

        var app = GatewayHost.CreateHost("http://127.0.0.1:0", directories);
        try
        {
            var services = app.Services;
            var runtime = services.GetRequiredService<GatewayRuntimeConfiguration>();
            await runtime.ReloadAsync();
            var catalog = services.GetRequiredService<GatewayCatalog>();
            var modelId = catalog.GetEnabledModels().Single().PublicModelId;
            var ledger = new InMemoryUsageLedger();
            const string titleText = "{\"title\":\"修复登录超时\"}";
            var titleResponse = $$"""
                {"id":"resp-title","object":"response","status":"completed","output":[{"type":"message","role":"assistant","content":[{"type":"output_text","text":{{JsonSerializer.Serialize(titleText)}}}]}]}
                """;
            if (streaming)
            {
                var response = JsonNode.Parse(titleResponse)!;
                titleResponse = "event: response.output_item.done\ndata: " +
                    new JsonObject { ["type"] = "response.output_item.done", ["output_index"] = 0, ["item"] = response["output"]![0]!.DeepClone() }.ToJsonString() +
                    "\n\nevent: response.completed\ndata: " +
                    new JsonObject { ["type"] = "response.completed", ["response"] = response }.ToJsonString() + "\n\n";
            }
            var titleRequest = $$$"""
                {"stream":{{{streaming.ToString().ToLowerInvariant()}}},"input":"title prompt","client_metadata":{"x-codex-turn-metadata":"{\"request_kind\":\"turn\",\"thread_source\":\"thread_title\"}"}}
                """;

            var unmarked = await SendAsync(titleRequest, modelId, services, runtime, catalog, ledger,
                new RecordingCodexExecutor(titleResponse));
            Assert.Equal(StatusCodes.Status200OK, unmarked.StatusCode);
            Assert.Equal(titleText, ReadTitleText(unmarked.Body, streaming));

            await repository.SetAppSettingAsync(GatewayRuntimeConfiguration.SessionTitlePrefixSettingKey, "true");
            await runtime.ReloadAsync();
            var marked = await SendAsync(titleRequest, modelId, services, runtime, catalog, ledger,
                new RecordingCodexExecutor(titleResponse));
            Assert.Equal(StatusCodes.Status200OK, marked.StatusCode);
            Assert.Equal("{\"title\":\"G:修复登录超时\"}", ReadTitleText(marked.Body, streaming));

            var ordinaryRequest = $$$"""
                {"stream":{{{streaming.ToString().ToLowerInvariant()}}},"input":"ordinary","client_metadata":{"x-codex-turn-metadata":"{\"request_kind\":\"turn\",\"thread_source\":\"user\"}"}}
                """;
            var ordinary = await SendAsync(ordinaryRequest, modelId, services, runtime, catalog, ledger,
                new RecordingCodexExecutor(titleResponse));
            Assert.Equal(titleText, ReadTitleText(ordinary.Body, streaming));

            await repository.SetAppSettingAsync(GatewayRuntimeConfiguration.PortableContextSettingKey, "false");
            await runtime.ReloadAsync();
            var native = await SendAsync(titleRequest, modelId, services, runtime, catalog, ledger,
                new RecordingCodexExecutor(titleResponse));
            Assert.Equal(StatusCodes.Status200OK, native.StatusCode);
            Assert.Equal(titleText, ReadTitleText(native.Body, streaming));
            Assert.True(runtime.SessionTitlePrefixEnabled);
        }
        finally
        {
            await app.DisposeAsync();
            try { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); }
            catch (IOException) { }
        }
    }

    [Fact]
    public async Task Thread_title_marker_restores_the_client_response_stream_for_upstream_errors()
    {
        var root = Path.Combine(Path.GetTempPath(), "llmgateway-title-error-endpoint-" + Guid.NewGuid().ToString("N"));
        var directories = new LocalAppDataDirectoryProvider("LLMGateway", root);
        var repository = new SqliteGatewayConfigurationRepository(directories);
        await repository.InitializeAsync();
        await repository.UpsertLocalApiKeyAsync(new StoredLocalApiKey(
            "local", "Title error tests", LocalApiKey.ComputeSecretHash("sk-portable-test"), true, DateTime.UtcNow, null));
        await repository.UpsertProviderAsync(new StoredProvider(
            "codex-oauth", "OpenAI", "", "", true, 0, TimeoutSeconds: 10, Kind: ProviderKind.CodexOAuth));
        await repository.UpsertProviderModelAsync(new StoredProviderModel("codex-model", "codex-oauth", "gpt-test", "GPT test", "{}", true, 0));
        await repository.SetAppSettingAsync(GatewayRuntimeConfiguration.PortableContextSettingKey, "true");
        await repository.SetAppSettingAsync(GatewayRuntimeConfiguration.SessionTitlePrefixSettingKey, "true");

        var app = GatewayHost.CreateHost("http://127.0.0.1:0", directories);
        try
        {
            var services = app.Services;
            var runtime = services.GetRequiredService<GatewayRuntimeConfiguration>();
            await runtime.ReloadAsync();
            var catalog = services.GetRequiredService<GatewayCatalog>();
            var modelId = catalog.GetEnabledModels().Single().PublicModelId;
            const string errorBody = """{"error":{"message":"title rejected","code":"bad_request"}}""";
            const string titleRequest = """
                {"stream":false,"input":"title prompt","client_metadata":{"x-codex-turn-metadata":"{\"request_kind\":\"turn\",\"thread_source\":\"thread_title\"}"}}
                """;

            var response = await SendAsync(titleRequest, modelId, services, runtime, catalog, new InMemoryUsageLedger(),
                new FailingCodexExecutor(HttpStatusCode.BadRequest, errorBody));

            Assert.Equal(StatusCodes.Status400BadRequest, response.StatusCode);
            Assert.Equal(errorBody, response.Body);
        }
        finally
        {
            await app.DisposeAsync();
            try { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); }
            catch (IOException) { }
        }
    }
    [Fact]
    public async Task First_party_tool_continuation_uses_portable_history_and_keeps_verified_native_reasoning_route_bound()
    {
        var root = Path.Combine(Path.GetTempPath(), "llmgateway-portable-endpoint-" + Guid.NewGuid().ToString("N"));
        var directories = new LocalAppDataDirectoryProvider("LLMGateway", root);
        var repository = new SqliteGatewayConfigurationRepository(directories);
        await repository.InitializeAsync();
        await repository.UpsertLocalApiKeyAsync(new StoredLocalApiKey(
            "local",
            "Portable context tests",
            LocalApiKey.ComputeSecretHash("sk-portable-test"),
            true,
            DateTime.UtcNow,
            null));
        await repository.UpsertProviderAsync(new StoredProvider(
            "codex-oauth", "OpenAI", "", "", true, 0, TimeoutSeconds: 10, Kind: ProviderKind.CodexOAuth));
        await repository.UpsertProviderModelAsync(new StoredProviderModel("codex-model", "codex-oauth", "gpt-test", "GPT test", "{}", true, 0));
        await repository.SetAppSettingAsync(GatewayRuntimeConfiguration.PortableContextSettingKey, "true");

        var app = GatewayHost.CreateHost("http://127.0.0.1:0", directories);
        try
        {
            var services = app.Services;
            var runtime = services.GetRequiredService<GatewayRuntimeConfiguration>();
            await runtime.ReloadAsync();
            Assert.True(runtime.PortableContextEnabled);
            var catalog = services.GetRequiredService<GatewayCatalog>();
            var modelId = catalog.GetEnabledModels().Single().PublicModelId;
            var executor = new RecordingCodexExecutor(
                """{"id":"resp-first-tool","object":"response","status":"completed","output":[{"type":"reasoning","id":"r1","encrypted_content":"source-route-state"},{"type":"function_call","id":"fc1","call_id":"call-weather","name":"weather","arguments":"{}"}]}""",
                """{"id":"resp-tool-result","object":"response","status":"completed","output":[{"type":"reasoning","id":"r2","encrypted_content":"ordinary-answer-state"},{"type":"message","role":"assistant","content":[{"type":"output_text","text":"The forecast is clear."}]}]}""",
                """{"id":"resp-full-history","object":"response","status":"completed","output":[{"type":"message","role":"assistant","content":[{"type":"output_text","text":"Still clear."}]}]}""",
                """
                event: response.output_text.delta
                data: {"type":"response.output_text.delta","delta":"The forecast remains clear."}

                event: response.completed
                data: {"type":"response.completed","response":{"id":"resp-source-summary","object":"response","status":"completed","output":[{"type":"message","role":"assistant","content":[{"type":"output_text","text":"The forecast remains clear."}]}]}}

                """);
            var ledger = new InMemoryUsageLedger();

            var first = await SendAsync("""{"input":"Check the weather."}""", modelId, services, runtime, catalog, ledger, executor);
            Assert.Equal(StatusCodes.Status200OK, first.StatusCode);
            using var firstResponse = JsonDocument.Parse(first.Body);
            var firstResponseId = firstResponse.RootElement.GetProperty("id").GetString();

            var second = await SendAsync(
                $$"""{"previous_response_id":"{{firstResponseId}}","input":[{"type":"function_call_output","call_id":"call-weather","output":"sunny"}]}""",
                modelId,
                services,
                runtime,
                catalog,
                ledger,
                executor);
            Assert.Equal(StatusCodes.Status200OK, second.StatusCode);
            Assert.Equal(2, executor.Requests.Count);
            using var secondResponse = JsonDocument.Parse(second.Body);
            var secondResponseId = secondResponse.RootElement.GetProperty("id").GetString();

            using var nativeRequest = JsonDocument.Parse(executor.Requests[1]);
            Assert.True(nativeRequest.RootElement.TryGetProperty("previous_response_id", out var prevIdVal));
            Assert.Equal(firstResponseId, prevIdVal.GetString());
            Assert.Equal("function_call_output", nativeRequest.RootElement.GetProperty("input")[0].GetProperty("type").GetString());
            Assert.Single(nativeRequest.RootElement.GetProperty("input").EnumerateArray());

            var stores = services.GetRequiredService<ResponsesReplayStores>();
            var thirdParty = stores.Portable.PreparePortableRequest(
                """{"model":"vendor","previous_response_id":"resp-tool-result","input":"And tomorrow?"}""",
                "vendor/model",
                "Bearer sk-portable-test",
                includeNativeToolReasoning: false);
            Assert.DoesNotContain("source-route-state", thirdParty.UpstreamRequestJson, StringComparison.Ordinal);
            Assert.DoesNotContain("encrypted_content", thirdParty.UpstreamRequestJson, StringComparison.Ordinal);
            Assert.Contains("The forecast is clear.", thirdParty.UpstreamRequestJson, StringComparison.Ordinal);

            const string fullInput = """[{"type":"message","role":"user","content":[{"type":"input_text","text":"Check the weather."}]},{"type":"tool_search_call","call_id":"search-weather","arguments":{"query":"weather"}},{"type":"tool_search_output","call_id":"search-weather","tools":[]},{"type":"reasoning","id":"r1","encrypted_content":"source-route-state"},{"type":"function_call","id":"fc1","call_id":"call-weather","name":"weather","arguments":"{}"},{"type":"function_call_output","call_id":"call-weather","output":"sunny"},{"type":"reasoning","id":"r2","encrypted_content":"ordinary-answer-state"},{"type":"message","role":"assistant","content":[{"type":"output_text","text":"The forecast is clear."}]},{"type":"message","role":"user","content":[{"type":"input_text","text":"Continue"}]}]""";
            var fullHistory = await SendAsync($$"""{"store":false,"prompt_cache_key":"thread-one","client_metadata":{"session_id":"cli-session-one"},"input":{{fullInput}}}""",
                modelId, services, runtime, catalog, ledger, executor);
            Assert.Equal(StatusCodes.Status200OK, fullHistory.StatusCode);
            using var fullUpstream = JsonDocument.Parse(executor.Requests[2]);
            var fullUpstreamInput = fullUpstream.RootElement.GetProperty("input");
            Assert.Equal(9, fullUpstreamInput.GetArrayLength());
            Assert.Contains(fullUpstreamInput.EnumerateArray(), item =>
                item.TryGetProperty("type", out var type) &&
                type.GetString() == "tool_search_output");
            Assert.Contains(fullUpstreamInput.EnumerateArray(), item =>
                item.GetProperty("type").GetString() == "reasoning" &&
                item.GetProperty("encrypted_content").GetString() == "source-route-state");
            Assert.Equal("cli-session-one", executor.Sessions[2]);

            var compacted = await SendAsync(
                $$"""{"previous_response_id":"{{secondResponseId}}","input":[{"type":"compaction_trigger"}]}""",
                modelId,
                services,
                runtime,
                catalog,
                ledger,
                executor);
            Assert.Equal(StatusCodes.Status200OK, compacted.StatusCode);
            Assert.True(executor.StreamingRequests[3]);
            using var compactRequest = JsonDocument.Parse(executor.Requests[3]);
            Assert.True(compactRequest.RootElement.GetProperty("stream").GetBoolean());
            using var compactResponse = JsonDocument.Parse(compacted.Body);
            var compactResponseId = compactResponse.RootElement.GetProperty("id").GetString();
            Assert.Equal("compaction", compactResponse.RootElement.GetProperty("output")[0].GetProperty("type").GetString());
            var afterCompaction = stores.Portable.PreparePortableRequest(
                $$"""{"model":"vendor","previous_response_id":"{{compactResponseId}}","input":"And tomorrow?"}""",
                "vendor/model",
                "Bearer sk-portable-test",
                includeNativeToolReasoning: false);
            Assert.Contains("The forecast remains clear.", afterCompaction.UpstreamRequestJson, StringComparison.Ordinal);
            Assert.Equal(4, (await ledger.GetRecentAsync()).Count);
        }
        finally
        {
            await app.DisposeAsync();
            try { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); }
            catch (IOException) { }
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Native_shell_round_continues_on_source_and_rejects_incomplete_cross_route_history(bool streaming)
    {
        var root = Path.Combine(Path.GetTempPath(), "llmgateway-native-endpoint-" + Guid.NewGuid().ToString("N"));
        var directories = new LocalAppDataDirectoryProvider("LLMGateway", root);
        var repository = new SqliteGatewayConfigurationRepository(directories);
        await repository.InitializeAsync();
        await repository.UpsertLocalApiKeyAsync(new StoredLocalApiKey("local", "Fixture", LocalApiKey.ComputeSecretHash("sk-portable-test"), true, DateTime.UtcNow, null));
        await repository.UpsertProviderAsync(new StoredProvider("codex-oauth", "OpenAI", "", "", true, 0, TimeoutSeconds: 10, Kind: ProviderKind.CodexOAuth));
        await repository.UpsertProviderModelAsync(new StoredProviderModel("codex-model", "codex-oauth", "gpt-test", "GPT test", "{}", true, 0));
        await repository.SetAppSettingAsync(GatewayRuntimeConfiguration.PortableContextSettingKey, "true");
        var app = GatewayHost.CreateHost("http://127.0.0.1:0", directories);
        try
        {
            var services = app.Services;
            var runtime = services.GetRequiredService<GatewayRuntimeConfiguration>();
            await runtime.ReloadAsync();
            var catalog = services.GetRequiredService<GatewayCatalog>();
            var modelId = catalog.GetEnabledModels().Single().PublicModelId;
            const string nativeItem = """{"type":"shell_call","id":"shell1","call_id":"call1","action":{"commands":["echo fixture"]},"status":"completed"}""";
            var firstResponse = $$"""{"id":"resp-native-shell","object":"response","status":"completed","output":[{{nativeItem}}]}""";
            const string secondResponse = """{"id":"resp-native-answer","object":"response","status":"completed","output":[{"type":"message","role":"assistant","content":[{"type":"output_text","text":"fixture complete"}]}]}""";
            string Wire(string response) => streaming ? "event: response.completed\ndata: {\"type\":\"response.completed\",\"response\":" + response + "}\n\n" : response;
            var executor = new RecordingCodexExecutor(Wire(firstResponse), Wire(secondResponse), Wire(secondResponse));
            var ledger = new InMemoryUsageLedger();
            var first = await SendAsync($$"""{"stream":{{streaming.ToString().ToLowerInvariant()}},"input":"run fixture"}""", modelId, services, runtime, catalog, ledger, executor);
            Assert.Equal(StatusCodes.Status200OK, first.StatusCode);
            var nextRequest = $$$"""{"stream":{{{streaming.ToString().ToLowerInvariant()}}},"previous_response_id":"resp-native-shell","input":[{"type":"shell_call_output","call_id":"call1","output":[{"stdout":"fixture","stderr":"","outcome":{"type":"exit","exit_code":0}}]}]}""";
            var next = await SendAsync(nextRequest, modelId, services, runtime, catalog, ledger, executor);
            Assert.Equal(StatusCodes.Status200OK, next.StatusCode);
            Assert.Equal(2, executor.Requests.Count);
            using var sent = JsonDocument.Parse(executor.Requests[1]);
            Assert.Equal("resp-native-shell", sent.RootElement.GetProperty("previous_response_id").GetString());
            Assert.Equal("shell_call_output", sent.RootElement.GetProperty("input")[0].GetProperty("type").GetString());
            Assert.Equal("native_item_not_portable", Assert.Throws<ProtocolAdapterException>(() =>
                services.GetRequiredService<ResponsesReplayStores>().Portable.PreparePortableRequest(
                    """{"model":"vendor","previous_response_id":"resp-native-answer","input":"switch"}""", "vendor/model", "Bearer sk-portable-test", false)).Code);
            var rejected = await SendAsync("""{"input":[{"role":"user","content":"private body"},{"type":"future_native_item"}]}""", modelId, services, runtime, catalog, ledger, executor);
            Assert.Equal(StatusCodes.Status409Conflict, rejected.StatusCode);
            using var error = JsonDocument.Parse(rejected.Body);
            Assert.Equal("input[1].type", error.RootElement.GetProperty("error").GetProperty("param").GetString());
            Assert.Contains("future_native_item", error.RootElement.GetProperty("error").GetProperty("message").GetString());
            Assert.DoesNotContain("private body", rejected.Body);
            Assert.Equal(2, executor.Requests.Count);
            var malformed = await SendAsync("""{"input":[{"type":"shell_call","call_id":"c","action":{}}]}""", modelId, services, runtime, catalog, ledger, executor);
            Assert.Equal(StatusCodes.Status400BadRequest, malformed.StatusCode);
            Assert.Equal(2, executor.Requests.Count);
            await repository.SetAppSettingAsync(GatewayRuntimeConfiguration.PortableContextSettingKey, "false");
            await runtime.ReloadAsync();
            var disabled = await SendAsync($$"""{"stream":{{streaming.ToString().ToLowerInvariant()}},"input":[{{nativeItem}}]}""", modelId, services, runtime, catalog, ledger, executor);
            Assert.Equal(StatusCodes.Status200OK, disabled.StatusCode);
            Assert.Equal(3, executor.Requests.Count);
        }
        finally
        {
            await app.DisposeAsync();
            try { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); }
            catch (IOException) { }
        }
    }

    private static async Task<(int StatusCode, string Body)> SendAsync(
        string requestBody,
        string modelId,
        IServiceProvider services,
        GatewayRuntimeConfiguration runtime,
        GatewayCatalog catalog,
        IUsageLedger ledger,
        ICodexResponsesExecutor executor,
        CodexInternalModelRouteResolver? internalResolver = null)
    {
        using var parsed = JsonDocument.Parse(requestBody);
        var input = parsed.RootElement.TryGetProperty("model", out _) ? requestBody : AddModel(requestBody, modelId);
        var context = new DefaultHttpContext
        {
            RequestServices = services,
            RequestAborted = CancellationToken.None,
            TraceIdentifier = Guid.NewGuid().ToString("N")
        };
        context.Request.Method = HttpMethods.Post;
        context.Request.ContentType = "application/json";
        context.Request.Headers.Authorization = "Bearer sk-portable-test";
        context.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(input));
        using var responseBody = new MemoryStream();
        context.Response.Body = responseBody;

        await ResponsesEndpoint.HandleAsync(
            context,
            services.GetRequiredService<GatewayAuthenticator>(),
            runtime,
            catalog,
            services.GetRequiredService<IHttpClientFactory>(),
            ledger,
            services.GetRequiredService<ILoggerFactory>(),
            services.GetRequiredService<ResponsesChatCompletionsAdapter>(),
            executor,
            new CodexAccountResolver(new FakeAccounts()),
            services.GetRequiredService<AntigravityResponsesAdapter>(), internalRouteResolver: internalResolver);

        return (context.Response.StatusCode, Encoding.UTF8.GetString(responseBody.ToArray()));
    }

    private static string ReadAssistantText(string responseBody)
    {
        using var document = JsonDocument.Parse(responseBody);
        return document.RootElement.GetProperty("output")[0].GetProperty("content")[0].GetProperty("text").GetString()!;
    }

    private static string ReadTitleText(string responseBody, bool streaming)
    {
        if (!streaming) return ReadAssistantText(responseBody);
        foreach (var line in responseBody.Split('\n'))
        {
            if (!line.StartsWith("data:", StringComparison.Ordinal)) continue;
            using var document = JsonDocument.Parse(line["data:".Length..]);
            if (document.RootElement.GetProperty("type").GetString() == "response.completed")
                return ReadAssistantText(document.RootElement.GetProperty("response").GetRawText());
        }
        throw new InvalidOperationException("The title stream did not complete.");
    }
    private static string AddModel(string requestBody, string modelId)
    {
        var request = JsonNode.Parse(requestBody)!.AsObject();
        request["model"] = modelId;
        return request.ToJsonString();
    }

    private sealed class RecordingCodexExecutor(params string[] responses) : ICodexResponsesExecutor
    {
        private readonly Queue<string> _responses = new(responses);
        public List<string> Requests { get; } = [];
        public List<bool> StreamingRequests { get; } = [];
        public List<string?> Sessions { get; } = [];
        public List<Provider> Providers { get; } = [];
        public List<string> AccountIds { get; } = [];

        public Task<UpstreamResponse> ExecuteAsync(Provider provider, string accountId, string rawJson, bool streaming,
            bool useFastMode, bool allowTransportRetry, CodexExecutionCapture? executionCapture, string? sessionId,
            CancellationToken cancellationToken = default)
        {
            Sessions.Add(sessionId);
            return ExecuteAsync(provider, accountId, rawJson, streaming, cancellationToken);
        }

        public Task<UpstreamResponse> ExecuteAsync(Provider provider, string accountId, string rawJson, bool streaming, CancellationToken cancellationToken = default)
        {
            Providers.Add(provider);
            AccountIds.Add(accountId);
            Requests.Add(rawJson);
            StreamingRequests.Add(streaming);
            var response = _responses.Dequeue();
            var content = new StringContent(response, Encoding.UTF8,
                response.StartsWith("event:", StringComparison.Ordinal) ? "text/event-stream" : "application/json");
            return Task.FromResult(new UpstreamResponse(new HttpResponseMessage(HttpStatusCode.OK) { Content = content }));
        }
    }

    private sealed class FailingCodexExecutor(HttpStatusCode statusCode, string responseBody) : ICodexResponsesExecutor
    {
        public Task<UpstreamResponse> ExecuteAsync(Provider provider, string accountId, string rawJson, bool streaming, CancellationToken cancellationToken = default)
            => Task.FromResult(CreateResponse());

        public Task<UpstreamResponse> ExecuteAsync(Provider provider, string accountId, string rawJson, bool streaming,
            bool useFastMode, bool allowTransportRetry, CodexExecutionCapture? executionCapture, string? sessionId,
            CancellationToken cancellationToken = default)
            => Task.FromResult(CreateResponse());

        private UpstreamResponse CreateResponse()
            => new(new HttpResponseMessage(statusCode)
            {
                Content = new StringContent(responseBody, Encoding.UTF8, "application/json")
            });
    }
    private sealed class FakeAccounts : IOAuthCredentialRepository
    {
        public Task<OAuthAccount?> FindAccountAsync(string id, CancellationToken cancellationToken = default)
            => Task.FromResult<OAuthAccount?>(new OAuthAccount("account", "codex-oauth", OAuthProviderKind.Codex,
                "Test", null, null, true, OAuthAccountState.Ready, DateTimeOffset.UtcNow.AddHours(1), null, null, null, null, null, "{}"));
        public Task<OAuthCredential?> GetCredentialAsync(string id, CancellationToken cancellationToken = default)
            => Task.FromResult<OAuthCredential?>(new OAuthCredential(id, "protected", null, null, "Bearer", DateTimeOffset.UtcNow.AddHours(1), null, 1));
        public Task SaveAsync(OAuthAccount account, OAuthCredential credential, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task UpdateCredentialAsync(OAuthCredential credential, long expectedRevision, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task UpdateAccountStateAsync(string id, OAuthAccountState state, string? errorCode = null, DateTimeOffset? cooldownUntilUtc = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task DeleteAsync(string id, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }
}

