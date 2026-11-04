using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using LLMGateway.Core;
using LLMGateway.Core.Usage;
using LLMGateway.Infrastructure;
using LLMGateway.Infrastructure.Persistence;
using LLMGateway.Providers;
using LLMGateway.Server;
using LLMGateway.Server.OAuth;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace LLMGateway.Tests;

public sealed class CodexPortableContextEndpointTests
{
    [Theory]
    [InlineData(false, true)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(true, false)]
    public async Task Thread_title_uses_a_marked_local_fallback_only_for_quota_protection(bool streaming, bool supportedSchema)
    {
        var root = Path.Combine(Path.GetTempPath(), "llmgateway-title-quota-fallback-" + Guid.NewGuid().ToString("N"));
        var directories = new LocalAppDataDirectoryProvider("LLMGateway", root);
        var repository = new SqliteGatewayConfigurationRepository(directories);
        await repository.InitializeAsync();
        await repository.UpsertLocalApiKeyAsync(new StoredLocalApiKey(
            "local", "Title quota fallback tests", LocalApiKey.ComputeSecretHash("sk-portable-test"), true, DateTime.UtcNow, null));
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
            var body = streaming
                ? """{"stream":true,"input":"title prompt","client_metadata":{"x-codex-turn-metadata":"{\"request_kind\":\"turn\",\"thread_source\":\"thread_title\"}"}}"""
                : """{"stream":false,"input":"title prompt","client_metadata":{"x-codex-turn-metadata":"{\"request_kind\":\"turn\",\"thread_source\":\"thread_title\"}"}}""";

            var requestNode = JsonNode.Parse(body)!.AsObject();
            requestNode["text"] = JsonNode.Parse("""{"format":{"type":"json_schema","schema":{"type":"object","properties":{"title":{"type":"string"},"description":{"type":"string"}},"required":["title","description"],"additionalProperties":false}}}""");
            if (!supportedSchema) requestNode["text"]!["format"]!["schema"]!["required"]!.AsArray().Add("unknown");
            body = requestNode.ToJsonString();
            var response = await SendAsync(body, modelId, services, runtime, catalog,
                new InMemoryUsageLedger(), new QuotaBlockingCodexExecutor());

            if (!supportedSchema)
            {
                Assert.Equal(409, response.StatusCode);
                Assert.DoesNotContain("G:新会话", response.Body);
                return;
            }
            Assert.Equal(StatusCodes.Status200OK, response.StatusCode);
            Assert.Contains("G:新会话", response.Body, StringComparison.Ordinal);
            Assert.DoesNotContain("codex_quota_protection_blocked", response.Body, StringComparison.Ordinal);
            Assert.Equal(streaming, response.ContentType?.StartsWith("text/event-stream", StringComparison.OrdinalIgnoreCase) == true);
            if (streaming)
            {
                Assert.Contains("response.completed", response.Body, StringComparison.Ordinal);
                Assert.Contains("data: [DONE]", response.Body, StringComparison.Ordinal);
            }
            else
            {
                Assert.Equal("G:新会话", JsonNode.Parse(ReadAssistantText(response.Body))!["title"]!.GetValue<string>());
                Assert.Equal("新建会话", JsonNode.Parse(ReadAssistantText(response.Body))!["description"]!.GetValue<string>());
            }
        }
        finally
        {
            await app.DisposeAsync();
            try { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); }
            catch (IOException) { }
        }
    }

    [Fact]
    public async Task Thread_title_does_not_convert_an_unclassified_conflict_to_a_fallback()
    {
        var root = Path.Combine(Path.GetTempPath(), "llmgateway-title-unknown-conflict-" + Guid.NewGuid().ToString("N"));
        var directories = new LocalAppDataDirectoryProvider("LLMGateway", root);
        var repository = new SqliteGatewayConfigurationRepository(directories);
        await repository.InitializeAsync();
        await repository.UpsertLocalApiKeyAsync(new StoredLocalApiKey(
            "local", "Title conflict tests", LocalApiKey.ComputeSecretHash("sk-portable-test"), true, DateTime.UtcNow, null));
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
            const string request = """{"stream":false,"input":"title prompt","client_metadata":{"x-codex-turn-metadata":"{\"request_kind\":\"turn\",\"thread_source\":\"thread_title\"}"}}""";
            const string error = """{"error":{"code":"other_conflict","message":"keep this error"}}""";

            var response = await SendAsync(request, modelId, services, runtime, catalog,
                new InMemoryUsageLedger(), new FailingCodexExecutor(HttpStatusCode.Conflict, error));

            Assert.Equal(StatusCodes.Status409Conflict, response.StatusCode);
            Assert.Equal(error, response.Body);
        }
        finally
        {
            await app.DisposeAsync();
            try { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); }
            catch (IOException) { }
        }
    }

    [Fact]
    public async Task First_party_context_budget_is_not_rejected_when_the_codex_normalizer_removes_it()
    {
        var root = Path.Combine(Path.GetTempPath(), "llmgateway-first-party-context-budget-" + Guid.NewGuid().ToString("N"));
        var directories = new LocalAppDataDirectoryProvider("LLMGateway", root);
        var repository = new SqliteGatewayConfigurationRepository(directories);
        await repository.InitializeAsync();
        await repository.UpsertLocalApiKeyAsync(new StoredLocalApiKey(
            "local", "Context budget tests", LocalApiKey.ComputeSecretHash("sk-portable-test"), true, DateTime.UtcNow, null));
        await repository.UpsertProviderAsync(new StoredProvider(
            "codex-oauth", "OpenAI", "", "", true, 0, TimeoutSeconds: 10, Kind: ProviderKind.CodexOAuth));
        await repository.UpsertProviderModelAsync(new StoredProviderModel(
            "codex-model", "codex-oauth", "gpt-test", "GPT test", "{}", true, 0, ContextWindowTokens: 256_000));

        var app = GatewayHost.CreateHost("http://127.0.0.1:0", directories);
        try
        {
            var services = app.Services;
            var runtime = services.GetRequiredService<GatewayRuntimeConfiguration>();
            await runtime.ReloadAsync();
            var catalog = services.GetRequiredService<GatewayCatalog>();
            var modelId = catalog.GetEnabledModels().Single().PublicModelId;
            var executor = new RecordingCodexExecutor(
                """{"id":"resp-budget-first-party","object":"response","status":"completed","output":[{"type":"message","role":"assistant","content":[{"type":"output_text","text":"ok"}]}]}""");

            var result = await SendAsync(
                """{"input":"continue","max_output_tokens":256000,"stream":false}""",
                modelId, services, runtime, catalog, new InMemoryUsageLedger(), executor);

            Assert.Equal(StatusCodes.Status200OK, result.StatusCode);
            Assert.Single(executor.Requests);
        }
        finally
        {
            await app.DisposeAsync();
            try { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); }
            catch (IOException) { }
        }
    }

    [Fact]
    public async Task Thread_title_marker_requires_both_compatible_context_and_the_title_prefix_setting()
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
            const string titleRequest = """
                {"stream":false,"input":"title prompt","client_metadata":{"x-codex-turn-metadata":"{\"request_kind\":\"turn\",\"thread_source\":\"thread_title\"}"}}
                """;

            var unmarked = await SendAsync(titleRequest, modelId, services, runtime, catalog, ledger,
                new RecordingCodexExecutor(titleResponse));
            Assert.Equal(StatusCodes.Status200OK, unmarked.StatusCode);
            Assert.Equal(titleText, ReadAssistantText(unmarked.Body));

            await repository.SetAppSettingAsync(GatewayRuntimeConfiguration.SessionTitlePrefixSettingKey, "true");
            await runtime.ReloadAsync();
            var marked = await SendAsync(titleRequest, modelId, services, runtime, catalog, ledger,
                new RecordingCodexExecutor(titleResponse));
            Assert.Equal(StatusCodes.Status200OK, marked.StatusCode);
            Assert.Equal("{\"title\":\"G:修复登录超时\"}", ReadAssistantText(marked.Body));

            const string ordinaryRequest = """
                {"stream":false,"input":"ordinary","client_metadata":{"x-codex-turn-metadata":"{\"request_kind\":\"turn\",\"thread_source\":\"user\"}"}}
                """;
            var ordinary = await SendAsync(ordinaryRequest, modelId, services, runtime, catalog, ledger,
                new RecordingCodexExecutor(titleResponse));
            Assert.Equal(titleText, ReadAssistantText(ordinary.Body));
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
    public async Task Thread_title_marker_uses_completed_item_when_terminal_output_is_empty()
    {
        var root = Path.Combine(Path.GetTempPath(), "llmgateway-title-stream-endpoint-" + Guid.NewGuid().ToString("N"));
        var directories = new LocalAppDataDirectoryProvider("LLMGateway", root);
        var repository = new SqliteGatewayConfigurationRepository(directories);
        await repository.InitializeAsync();
        await repository.UpsertLocalApiKeyAsync(new StoredLocalApiKey(
            "local", "Title stream tests", LocalApiKey.ComputeSecretHash("sk-portable-test"), true, DateTime.UtcNow, null));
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
            const string titleText = "{\"title\":\"fix stream\",\"description\":\"searchable\"}";
            var stream = "event: response.output_text.delta\n" +
                $"data: {{\"type\":\"response.output_text.delta\",\"item_id\":\"msg_title\",\"delta\":{JsonSerializer.Serialize(titleText)}}}\n\n" +
                "event: response.output_item.done\n" +
                $"data: {{\"type\":\"response.output_item.done\",\"item\":{{\"id\":\"msg_title\",\"type\":\"message\",\"role\":\"assistant\",\"content\":[{{\"type\":\"output_text\",\"text\":{JsonSerializer.Serialize(titleText)}}}]}}}}\n\n" +
                "event: response.completed\n" +
                "data: {\"type\":\"response.completed\",\"response\":{\"id\":\"resp\",\"status\":\"completed\",\"output\":[]}}\n\n";
            const string request = """{"stream":true,"input":"title prompt","client_metadata":{"x-codex-turn-metadata":"{\"request_kind\":\"turn\",\"thread_source\":\"thread_title\"}"}}""";

            var response = await SendAsync(request, modelId, services, runtime, catalog,
                new InMemoryUsageLedger(), new RecordingCodexExecutor(stream));

            Assert.Equal(StatusCodes.Status200OK, response.StatusCode);
            Assert.Contains("G:fix stream", response.Body, StringComparison.Ordinal);
            Assert.Contains("searchable", response.Body, StringComparison.Ordinal);
            Assert.Contains("event: response.output_text.delta", response.Body, StringComparison.Ordinal);
        }
        finally
        {
            await app.DisposeAsync();
            try { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); }
            catch (IOException) { }
        }
    }

    [Fact]
    public async Task Hidden_title_model_uses_one_exact_oauth_account_while_ordinary_and_explicit_routes_keep_their_contracts()
    {
        var root = Path.Combine(Path.GetTempPath(), "llmgateway-title-native-route-" + Guid.NewGuid().ToString("N"));
        var directories = new LocalAppDataDirectoryProvider("LLMGateway", root);
        var repository = new SqliteGatewayConfigurationRepository(directories);
        await repository.InitializeAsync();
        await repository.UpsertLocalApiKeyAsync(new StoredLocalApiKey(
            "local", "Title native route tests", LocalApiKey.ComputeSecretHash("sk-portable-test"),
            true, DateTime.UtcNow, null));
        await repository.UpsertProviderAsync(new StoredProvider(
            "codex-oauth", "OpenAI", "", "", true, 0, TimeoutSeconds: 10, Kind: ProviderKind.CodexOAuth));
        await repository.UpsertProviderModelAsync(new StoredProviderModel(
            "codex-model", "codex-oauth", "gpt-test", "GPT test", "{}", true, 0));
        await repository.SetAppSettingAsync(GatewayRuntimeConfiguration.PortableContextSettingKey, "true");
        await repository.SetAppSettingAsync(GatewayRuntimeConfiguration.SessionTitlePrefixSettingKey, "true");

        var app = GatewayHost.CreateHost("http://127.0.0.1:0", directories);
        try
        {
            var services = app.Services;
            var runtime = services.GetRequiredService<GatewayRuntimeConfiguration>();
            await runtime.ReloadAsync();
            var catalog = services.GetRequiredService<GatewayCatalog>();
            const string titleText = "{\"title\":\"native route\"}";
            var titleResponse = $$"""
                {"id":"resp-title","object":"response","status":"completed","output":[{"type":"message","role":"assistant","content":[{"type":"output_text","text":{{JsonSerializer.Serialize(titleText)}}}]}]}
                """;
            const string request = """{"stream":false,"input":"title prompt"}""";
            const string titleMetadata = """{"request_kind":"turn","thread_source":"thread_title"}""";

            var hiddenExecutor = new RecordingCodexExecutor(titleResponse);
            var hidden = await SendAsync(request, CodexInternalModels.ThreadTitle, services, runtime, catalog,
                new InMemoryUsageLedger(), hiddenExecutor, titleMetadata,
                new CodexInternalModelRouteResolver(new FakeAccounts()));

            Assert.Equal(StatusCodes.Status200OK, hidden.StatusCode);
            Assert.Equal("{\"title\":\"G:native route\"}", ReadAssistantText(hidden.Body));
            var hiddenRequest = Assert.Single(hiddenExecutor.Requests);
            Assert.Equal(CodexInternalModels.ThreadTitle,
                JsonDocument.Parse(hiddenRequest).RootElement.GetProperty("model").GetString());
            Assert.Equal("codex-oauth", Assert.Single(hiddenExecutor.Providers).Id);
            Assert.Equal("account", Assert.Single(hiddenExecutor.AccountIds));

            var ordinaryExecutor = new RecordingCodexExecutor(titleResponse);
            var ordinary = await SendAsync(request, CodexInternalModels.ThreadTitle, services, runtime, catalog,
                new InMemoryUsageLedger(), ordinaryExecutor, requestMetadata: null,
                internalRouteResolver: new CodexInternalModelRouteResolver(new MissingCredentialAccounts()));
            Assert.Equal(StatusCodes.Status404NotFound, ordinary.StatusCode);
            Assert.Empty(ordinaryExecutor.Requests);

            await repository.UpsertExposedModelAsync(new StoredExposedModel(
                "explicit-title", CodexInternalModels.ThreadTitle, "Explicit title", "Direct",
                "codex-model", null, true, 0));
            await runtime.ReloadAsync();
            var explicitExecutor = new RecordingCodexExecutor(titleResponse);
            var explicitRoute = await SendAsync(request, CodexInternalModels.ThreadTitle, services, runtime, catalog,
                new InMemoryUsageLedger(), explicitExecutor, titleMetadata,
                new CodexInternalModelRouteResolver(new MissingCredentialAccounts()));

            Assert.Equal(StatusCodes.Status200OK, explicitRoute.StatusCode);
            Assert.Equal("{\"title\":\"G:native route\"}", ReadAssistantText(explicitRoute.Body));
            Assert.Equal("gpt-test",
                JsonDocument.Parse(Assert.Single(explicitExecutor.Requests)).RootElement.GetProperty("model").GetString());
            Assert.Equal("codex-oauth", Assert.Single(explicitExecutor.Providers).Id);
            Assert.Equal("account", Assert.Single(explicitExecutor.AccountIds));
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

            const string fullInput = """[{"type":"message","role":"user","content":[{"type":"input_text","text":"Check the weather."}]},{"type":"reasoning","id":"r1","encrypted_content":"source-route-state"},{"type":"function_call","id":"fc1","call_id":"call-weather","name":"weather","arguments":"{}"},{"type":"function_call_output","call_id":"call-weather","output":"sunny"},{"type":"reasoning","id":"r2","encrypted_content":"ordinary-answer-state"},{"type":"message","role":"assistant","content":[{"type":"output_text","text":"The forecast is clear."}]},{"type":"message","role":"user","content":[{"type":"input_text","text":"Continue"}]}]""";
            var fullHistory = await SendAsync($$"""{"store":false,"prompt_cache_key":"thread-one","client_metadata":{"session_id":"cli-session-one"},"input":{{fullInput}}}""",
                modelId, services, runtime, catalog, ledger, executor);
            Assert.Equal(StatusCodes.Status200OK, fullHistory.StatusCode);
            using var fullUpstream = JsonDocument.Parse(executor.Requests[2]);
            Assert.Equal(fullInput, fullUpstream.RootElement.GetProperty("input").GetRawText());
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
    public async Task Third_party_summary_only_tool_history_reaches_first_party_without_losing_tool_rounds(bool streaming)
    {
        var root = Path.Combine(Path.GetTempPath(), "llmgateway-summary-replay-endpoint-" + Guid.NewGuid().ToString("N"));
        var directories = new LocalAppDataDirectoryProvider("LLMGateway", root);
        var repository = new SqliteGatewayConfigurationRepository(directories);
        await repository.InitializeAsync();
        await repository.UpsertLocalApiKeyAsync(new StoredLocalApiKey(
            "local", "Summary replay endpoint tests", LocalApiKey.ComputeSecretHash("sk-portable-test"), true, DateTime.UtcNow, null));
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
            var stores = services.GetRequiredService<ResponsesReplayStores>();

            var history = ResponsesSummaryOnlyReplayRegressionTests.CreateHistory(127);
            const string promptCacheKey = "stable-summary-history-prefix";
            var vendorRequest = new JsonObject
            {
                ["model"] = "vendor/flash",
                ["prompt_cache_key"] = promptCacheKey,
                ["input"] = history.DeepClone()
            };
            var preparedVendor = stores.Portable.PreparePortableRequest(
                vendorRequest.ToJsonString(), "vendor/flash", "Bearer sk-portable-test", false);
            const string vendorResponse = """{"id":"resp-vendor-summary-history","object":"response","status":"completed","output":[{"type":"message","role":"assistant","content":[{"type":"output_text","text":"vendor answer"}]}]}""";
            Assert.True(stores.Portable.TryStorePortableCompleted(
                preparedVendor, vendorResponse, false, "vendor/flash", "Bearer sk-portable-test"));

            var request = new JsonObject
            {
                ["stream"] = streaming,
                ["prompt_cache_key"] = promptCacheKey,
                ["input"] = history.DeepClone()
            };
            var nativeResponse = streaming
                ? "data: {\"type\":\"response.completed\",\"response\":{\"id\":\"resp-native-summary-history\",\"object\":\"response\",\"status\":\"completed\",\"output\":[{\"type\":\"message\",\"role\":\"assistant\",\"content\":[{\"type\":\"output_text\",\"text\":\"native answer\"}]}]}}\n\n"
                : """{"id":"resp-native-summary-history","object":"response","status":"completed","output":[{"type":"message","role":"assistant","content":[{"type":"output_text","text":"native answer"}]}]}""";
            var executor = new RecordingCodexExecutor(nativeResponse);
            var response = await SendAsync(request.ToJsonString(), modelId, services, runtime, catalog,
                new InMemoryUsageLedger(), executor);

            Assert.Equal(StatusCodes.Status200OK, response.StatusCode);
            Assert.Single(executor.Requests);
            Assert.Equal(streaming, executor.StreamingRequests[0]);
            using var upstream = JsonDocument.Parse(executor.Requests[0]);
            var upstreamRoot = upstream.RootElement;
            Assert.Equal(promptCacheKey, upstreamRoot.GetProperty("prompt_cache_key").GetString());
            var upstreamInput = upstreamRoot.GetProperty("input");
            Assert.Equal(127, upstreamInput.EnumerateArray().Count(item => item.GetProperty("type").GetString() == "function_call"));
            Assert.Equal(127, upstreamInput.EnumerateArray().Count(item => item.GetProperty("type").GetString() == "function_call_output"));
            Assert.DoesNotContain("summary_text", upstreamInput.GetRawText(), StringComparison.Ordinal);
            Assert.DoesNotContain("vendor summary", upstreamInput.GetRawText(), StringComparison.Ordinal);

            var portable = stores.Portable.PreparePortableRequest(
                """{"model":"vendor/flash","previous_response_id":"resp-native-summary-history","input":"continue"}""",
                "vendor/flash", "Bearer sk-portable-test", false);
            Assert.DoesNotContain("summary_text", portable.UpstreamRequestJson, StringComparison.Ordinal);
            Assert.DoesNotContain("vendor summary", portable.UpstreamRequestJson, StringComparison.Ordinal);
            using var portableDocument = JsonDocument.Parse(portable.UpstreamRequestJson);
            Assert.Equal(127, portableDocument.RootElement.GetProperty("input")
                .EnumerateArray().Count(item => item.GetProperty("type").GetString() == "function_call"));
            Assert.Equal(127, portableDocument.RootElement.GetProperty("input")
                .EnumerateArray().Count(item => item.GetProperty("type").GetString() == "function_call_output"));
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
    public async Task Foreign_encrypted_tool_history_reaches_first_party_without_source_reasoning(bool streaming)
    {
        var root = Path.Combine(Path.GetTempPath(), "llmgateway-summary-replay-endpoint-" + Guid.NewGuid().ToString("N"));
        var directories = new LocalAppDataDirectoryProvider("LLMGateway", root);
        var repository = new SqliteGatewayConfigurationRepository(directories);
        await repository.InitializeAsync();
        await repository.UpsertLocalApiKeyAsync(new StoredLocalApiKey(
            "local", "Summary replay endpoint tests", LocalApiKey.ComputeSecretHash("sk-portable-test"), true, DateTime.UtcNow, null));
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
            var stores = services.GetRequiredService<ResponsesReplayStores>();

            var history = JsonNode.Parse("""[{"type":"reasoning","id":"fixture-r","encrypted_content":"foreign-secret"},{"type":"function_call","call_id":"fixture-call","name":"lookup","arguments":"{}"},{"type":"function_call_output","call_id":"fixture-call","output":"done"}]""")!.AsArray();
            const string promptCacheKey = "stable-summary-history-prefix";
            var vendorRequest = new JsonObject
            {
                ["model"] = "vendor/flash",
                ["prompt_cache_key"] = promptCacheKey,
                ["input"] = history.DeepClone()
            };
            var preparedVendor = stores.Portable.PreparePortableRequest(
                vendorRequest.ToJsonString(), "vendor/flash", "Bearer sk-portable-test", false);
            Assert.True(stores.Portable.TryStorePortableCompleted(
                preparedVendor, new JsonObject { ["object"] = "response", ["id"] = "resp-vendor-summary-history", ["status"] = "completed", ["output"] = new JsonArray(history[0]!.DeepClone(), history[1]!.DeepClone()) }.ToJsonString(), false, "vendor/flash", "Bearer sk-portable-test", true));

            var request = new JsonObject
            {
                ["stream"] = streaming,
                ["prompt_cache_key"] = promptCacheKey,
                ["input"] = history.DeepClone()
            };
            var nativeResponse = streaming
                ? "data: {\"type\":\"response.completed\",\"response\":{\"id\":\"resp-native-summary-history\",\"object\":\"response\",\"status\":\"completed\",\"output\":[{\"type\":\"message\",\"role\":\"assistant\",\"content\":[{\"type\":\"output_text\",\"text\":\"native answer\"}]}]}}\n\n"
                : """{"id":"resp-native-summary-history","object":"response","status":"completed","output":[{"type":"message","role":"assistant","content":[{"type":"output_text","text":"native answer"}]}]}""";
            var executor = new RecordingCodexExecutor(nativeResponse);
            var response = await SendAsync(request.ToJsonString(), modelId, services, runtime, catalog,
                new InMemoryUsageLedger(), executor);

            Assert.Equal(StatusCodes.Status200OK, response.StatusCode);
            Assert.Single(executor.Requests);
            Assert.Equal(streaming, executor.StreamingRequests[0]);
            using var upstream = JsonDocument.Parse(executor.Requests[0]);
            var upstreamRoot = upstream.RootElement;
            Assert.Equal(promptCacheKey, upstreamRoot.GetProperty("prompt_cache_key").GetString());
            var upstreamInput = upstreamRoot.GetProperty("input");
            Assert.Equal(1, upstreamInput.EnumerateArray().Count(item => item.GetProperty("type").GetString() == "function_call"));
            Assert.Equal(1, upstreamInput.EnumerateArray().Count(item => item.GetProperty("type").GetString() == "function_call_output"));
            Assert.DoesNotContain("foreign-secret", upstreamInput.GetRawText(), StringComparison.Ordinal);
            Assert.DoesNotContain("vendor summary", upstreamInput.GetRawText(), StringComparison.Ordinal);

            var portable = stores.Portable.PreparePortableRequest(
                """{"model":"vendor/flash","previous_response_id":"resp-native-summary-history","input":"continue"}""",
                "vendor/flash", "Bearer sk-portable-test", false);
            Assert.DoesNotContain("foreign-secret", portable.UpstreamRequestJson, StringComparison.Ordinal);
            Assert.DoesNotContain("vendor summary", portable.UpstreamRequestJson, StringComparison.Ordinal);
            using var portableDocument = JsonDocument.Parse(portable.UpstreamRequestJson);
            Assert.Equal(1, portableDocument.RootElement.GetProperty("input")
                .EnumerateArray().Count(item => item.GetProperty("type").GetString() == "function_call"));
            Assert.Equal(1, portableDocument.RootElement.GetProperty("input")
                .EnumerateArray().Count(item => item.GetProperty("type").GetString() == "function_call_output"));
        }
        finally
        {
            await app.DisposeAsync();
            try { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); }
            catch (IOException) { }
        }
    }

    private static async Task<(int StatusCode, string Body, string? ContentType)> SendAsync(
        string requestBody,
        string modelId,
        IServiceProvider services,
        GatewayRuntimeConfiguration runtime,
        GatewayCatalog catalog,
        IUsageLedger ledger,
        ICodexResponsesExecutor executor,
        string? requestMetadata = null,
        CodexInternalModelRouteResolver? internalRouteResolver = null)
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
        if (requestMetadata is not null)
        {
            context.Request.Headers["x-codex-turn-metadata"] = requestMetadata;
        }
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
            services.GetRequiredService<AntigravityResponsesAdapter>(),
            internalRouteResolver: internalRouteResolver);

        return (context.Response.StatusCode, Encoding.UTF8.GetString(responseBody.ToArray()), context.Response.ContentType);
    }

    private static string ReadAssistantText(string responseBody)
    {
        using var document = JsonDocument.Parse(responseBody);
        return document.RootElement.GetProperty("output")[0].GetProperty("content")[0].GetProperty("text").GetString()!;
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
            Requests.Add(rawJson);
            StreamingRequests.Add(streaming);
            Providers.Add(provider);
            AccountIds.Add(accountId);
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

    private sealed class QuotaBlockingCodexExecutor : ICodexResponsesExecutor
    {
        public Task<UpstreamResponse> ExecuteAsync(Provider provider, string accountId, string rawJson, bool streaming,
            CancellationToken cancellationToken = default)
            => throw new InvalidOperationException("The quota test requires the execution capture.");

        public Task<UpstreamResponse> ExecuteAsync(Provider provider, string accountId, string rawJson, bool streaming,
            bool useFastMode, bool allowTransportRetry, CodexExecutionCapture? executionCapture, string? sessionId,
            CancellationToken cancellationToken = default)
        {
            Assert.NotNull(executionCapture);
            executionCapture!.FailureReason = "codex_quota_protection_blocked";
            var error = """{"error":{"type":"quota_protection_error","code":"codex_quota_protection_blocked","message":"blocked by quota protection"}}""";
            var response = new HttpResponseMessage(HttpStatusCode.Conflict)
            {
                Content = new StringContent(error, Encoding.UTF8, "application/json")
            };
            return Task.FromResult(new UpstreamResponse(response));
        }
    }
    private sealed class FakeAccounts : IOAuthCredentialRepository
    {
        public Task<OAuthAccount?> FindAccountAsync(string id, CancellationToken cancellationToken = default)
            => Task.FromResult<OAuthAccount?>(new OAuthAccount("account", "codex-oauth", OAuthProviderKind.Codex,
                "Test", null, null, true, OAuthAccountState.Ready, DateTimeOffset.UtcNow.AddHours(1), null, null, null, null, null, "{}"));
        public Task<OAuthCredential?> GetCredentialAsync(string id, CancellationToken cancellationToken = default)
            => Task.FromResult<OAuthCredential?>(new OAuthCredential(id, "protected", null, null, "Bearer",
                DateTimeOffset.UtcNow.AddHours(1), null, 1));
        public Task SaveAsync(OAuthAccount account, OAuthCredential credential, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task UpdateCredentialAsync(OAuthCredential credential, long expectedRevision, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task UpdateAccountStateAsync(string id, OAuthAccountState state, string? errorCode = null, DateTimeOffset? cooldownUntilUtc = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task DeleteAsync(string id, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private sealed class MissingCredentialAccounts : IOAuthCredentialRepository
    {
        public Task<OAuthAccount?> FindAccountAsync(string id, CancellationToken cancellationToken = default)
            => Task.FromResult<OAuthAccount?>(new OAuthAccount("account", "codex-oauth", OAuthProviderKind.Codex,
                "Test", null, null, true, OAuthAccountState.Ready, DateTimeOffset.UtcNow.AddHours(1),
                null, null, null, null, null, "{}"));

        public Task<OAuthCredential?> GetCredentialAsync(string id, CancellationToken cancellationToken = default)
            => Task.FromResult<OAuthCredential?>(null);

        public Task SaveAsync(OAuthAccount account, OAuthCredential credential, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
        public Task UpdateCredentialAsync(OAuthCredential credential, long expectedRevision, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
        public Task UpdateAccountStateAsync(string id, OAuthAccountState state, string? errorCode = null,
            DateTimeOffset? cooldownUntilUtc = null, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
        public Task DeleteAsync(string id, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
    }
}

