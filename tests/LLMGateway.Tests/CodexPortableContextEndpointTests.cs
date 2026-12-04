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
    private static readonly string LocalReplayPartition = GatewayAuthenticationPartition.ForLocalApiKey("local").Key;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Filtering_foreign_reasoning_does_not_depend_on_the_portability_switch(bool portable)
    {
        var root = Path.Combine(Path.GetTempPath(), "codex-foreign-reasoning-" + Guid.NewGuid().ToString("N"));
        var directories = new LocalAppDataDirectoryProvider("LLMGateway", root);
        var repository = new SqliteGatewayConfigurationRepository(directories);
        await repository.InitializeAsync();
        await repository.UpsertLocalApiKeyAsync(new StoredLocalApiKey(
            "local", "Replay test", LocalApiKey.ComputeSecretHash("sk-portable-test"), true, DateTime.UtcNow, null));
        await repository.UpsertProviderAsync(new StoredProvider("vendor", "Vendor", "https://upstream.invalid/v1",
            new WindowsDpapiSecretProtector().Protect("fixture-provider-key"), true, 0, Protocol: UpstreamProtocol.Responses));
        await repository.UpsertProviderModelAsync(new StoredProviderModel("m", "vendor", "m", "Test", "{}", true, 0));
        await repository.SetAppSettingAsync(GatewayRuntimeConfiguration.PortableContextSettingKey, portable ? "true" : "false");
        var app = GatewayHost.CreateHost("http://127.0.0.1:0", directories);
        try
        {
            var services = app.Services;
            var runtime = services.GetRequiredService<GatewayRuntimeConfiguration>();
            await runtime.ReloadAsync();
            var catalog = services.GetRequiredService<GatewayCatalog>();
            var model = Assert.Single(catalog.GetEnabledModels()).PublicModelId;
            var handler = new CapturingResponsesHandler();
            using var client = new HttpClient(handler);
            var result = await SendAsync("""
                {"input":[{"type":"reasoning","id":"rs_old","encrypted_content":"fixture-opaque-state"},
                {"type":"message","role":"user","content":[{"type":"input_text","text":"keep this user message"}]}]}
                """, model, services, runtime, catalog, new InMemoryUsageLedger(), new RecordingCodexExecutor(),
                httpClientFactory: new FixedHttpClientFactory(client));

            Assert.Equal(StatusCodes.Status200OK, result.StatusCode);
            var forwarded = Assert.Single(handler.Bodies);
            Assert.Contains("keep this user message", forwarded, StringComparison.Ordinal);
            Assert.DoesNotContain("encrypted_content", forwarded, StringComparison.Ordinal);
        }
        finally
        {
            await app.DisposeAsync();
            try { Directory.Delete(root, recursive: true); }
            catch (IOException) { }
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Rebinding_an_oauth_provider_never_reuses_the_previous_accounts_native_response_id(bool portable)
    {
        var root = Path.Combine(Path.GetTempPath(), "codex-replay-account-" + Guid.NewGuid().ToString("N"));
        var directories = new LocalAppDataDirectoryProvider("LLMGateway", root);
        var repository = new SqliteGatewayConfigurationRepository(directories);
        await repository.InitializeAsync();
        await repository.UpsertLocalApiKeyAsync(new StoredLocalApiKey(
            "local", "Replay test", LocalApiKey.ComputeSecretHash("sk-portable-test"), true, DateTime.UtcNow, null));
        await repository.UpsertProviderAsync(new StoredProvider("codex-oauth", "OpenAI", "", "", true, 0, Kind: ProviderKind.CodexOAuth));
        await repository.UpsertProviderModelAsync(new StoredProviderModel("m", "codex-oauth", "m", "Test", "{}", true, 0));
        await repository.SetAppSettingAsync(GatewayRuntimeConfiguration.PortableContextSettingKey, portable ? "true" : "false");
        var app = GatewayHost.CreateHost("http://127.0.0.1:0", directories);
        try
        {
            var services = app.Services;
            var runtime = services.GetRequiredService<GatewayRuntimeConfiguration>();
            await runtime.ReloadAsync();
            var catalog = services.GetRequiredService<GatewayCatalog>();
            var model = Assert.Single(catalog.GetEnabledModels()).PublicModelId;
            var ledger = new InMemoryUsageLedger();
            var executor = new RecordingCodexExecutor(
                """{"id":"resp-old","object":"response","status":"completed","output":[{"type":"reasoning","encrypted_content":"old-native-state"},{"type":"message","role":"assistant","content":[{"type":"output_text","text":"portable answer"}]}]}""",
                """{"id":"resp-new","object":"response","status":"completed","output":[]}""",
                """{"id":"resp-full","object":"response","status":"completed","output":[]}""");

            var first = await SendAsync("""{"input":"old question"}""", model, services, runtime, catalog, ledger, executor,
                accountResolver: new CodexAccountResolver(new FakeAccounts("workspace-a", "subject-a")));
            var second = await SendAsync("""
                {"previous_response_id":"resp-old","input":[{"type":"reasoning","encrypted_content":"old-native-state"},
                {"type":"message","role":"user","content":[{"type":"input_text","text":"new question"}]}]}
                """, model, services, runtime, catalog, ledger, executor,
                accountResolver: new CodexAccountResolver(new FakeAccounts("workspace-b", "subject-b")),
                authorization: "bearer sk-portable-test");

            Assert.Equal(StatusCodes.Status200OK, first.StatusCode);
            Assert.Equal(StatusCodes.Status200OK, second.StatusCode);
            Assert.Equal(2, executor.Requests.Count);
            var forwarded = executor.Requests[^1];
            Assert.DoesNotContain("previous_response_id", forwarded, StringComparison.Ordinal);
            Assert.DoesNotContain("old-native-state", forwarded, StringComparison.Ordinal);
            Assert.Contains("portable answer", forwarded, StringComparison.Ordinal);
            Assert.Contains("new question", forwarded, StringComparison.Ordinal);

            var full = await SendAsync("""
                {"input":[{"type":"reasoning","encrypted_content":"old-native-state"},
                {"type":"message","role":"user","content":[{"type":"input_text","text":"full history"}]}]}
                """, model, services, runtime, catalog, ledger, executor,
                accountResolver: new CodexAccountResolver(new FakeAccounts("workspace-b", "subject-b")));
            Assert.Equal(StatusCodes.Status200OK, full.StatusCode);
            Assert.DoesNotContain("old-native-state", executor.Requests[^1], StringComparison.Ordinal);
            Assert.Contains("full history", executor.Requests[^1], StringComparison.Ordinal);
        }
        finally
        {
            await app.DisposeAsync();
            try { Directory.Delete(root, recursive: true); }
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
    public async Task Thread_title_request_passes_through_without_prefix_marker()
    {
        var root = Path.Combine(Path.GetTempPath(), "llmgateway-title-passthrough-endpoint-" + Guid.NewGuid().ToString("N"));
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
            const string titleText = """{"title":"修复登录超时"}""";
            var titleResponse = $$"""
                {"id":"resp-title","object":"response","status":"completed","output":[{"type":"message","role":"assistant","content":[{"type":"output_text","text":{{JsonSerializer.Serialize(titleText)}}}]}]}
                """;
            const string titleRequest = """
                {"stream":false,"input":"title prompt","client_metadata":{"x-codex-turn-metadata":"{\"request_kind\":\"turn\",\"thread_source\":\"thread_title\"}"}}
                """;

            var response = await SendAsync(titleRequest, modelId, services, runtime, catalog, ledger,
                new RecordingCodexExecutor(titleResponse));
            Assert.Equal(StatusCodes.Status200OK, response.StatusCode);
            Assert.Equal(titleText, ReadAssistantText(response.Body));
            Assert.DoesNotContain("G:", ReadAssistantText(response.Body));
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
            Assert.Equal("{\"title\":\"native route\"}", ReadAssistantText(hidden.Body));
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

            var reviewResponse = $$"""
                {"id":"resp-review","object":"response","status":"completed","output":[{"type":"message","role":"assistant","content":[{"type":"output_text","text":"{\"decision\":\"allow\"}"}]}]}
                """;
            var reviewExecutor = new RecordingCodexExecutor(reviewResponse);
            var autoReview = await SendAsync(request, CodexInternalModels.AutoReview, services, runtime, catalog,
                new InMemoryUsageLedger(), reviewExecutor, requestMetadata: null,
                internalRouteResolver: new CodexInternalModelRouteResolver(new FakeAccounts()));
            Assert.Equal(StatusCodes.Status200OK, autoReview.StatusCode);
            var reviewRequest = Assert.Single(reviewExecutor.Requests);
            Assert.Equal(CodexInternalModels.AutoReview,
                JsonDocument.Parse(reviewRequest).RootElement.GetProperty("model").GetString());
            Assert.Equal("codex-oauth", Assert.Single(reviewExecutor.Providers).Id);
            Assert.Equal("account", Assert.Single(reviewExecutor.AccountIds));
            Assert.True(Assert.Single(reviewExecutor.ExecutionCaptures)!.IsAutoReviewRequest);

            var missingReviewResolver = await SendAsync(request, CodexInternalModels.AutoReview, services, runtime, catalog,
                new InMemoryUsageLedger(), new RecordingCodexExecutor(reviewResponse), requestMetadata: null,
                internalRouteResolver: new CodexInternalModelRouteResolver(new MissingCredentialAccounts()));
            Assert.Equal(StatusCodes.Status503ServiceUnavailable, missingReviewResolver.StatusCode);

            await repository.UpsertExposedModelAsync(new StoredExposedModel(
                "explicit-review", CodexInternalModels.AutoReview, "Explicit review alias", "Direct",
                "codex-model", null, true, 0));
            await runtime.ReloadAsync();
            var explicitReviewExecutor = new RecordingCodexExecutor(reviewResponse);
            var explicitReviewRoute = await SendAsync(request, CodexInternalModels.AutoReview, services, runtime, catalog,
                new InMemoryUsageLedger(), explicitReviewExecutor, requestMetadata: null,
                internalRouteResolver: new CodexInternalModelRouteResolver(new FakeAccounts()));
            Assert.Equal(StatusCodes.Status200OK, explicitReviewRoute.StatusCode);
            Assert.False(Assert.Single(explicitReviewExecutor.ExecutionCaptures)!.IsAutoReviewRequest);

            await repository.UpsertExposedModelAsync(new StoredExposedModel(
                "explicit-title", CodexInternalModels.ThreadTitle, "Explicit title", "Direct",
                "codex-model", null, true, 0));
            await runtime.ReloadAsync();
            var explicitExecutor = new RecordingCodexExecutor(titleResponse);
            var explicitRoute = await SendAsync(request, CodexInternalModels.ThreadTitle, services, runtime, catalog,
                new InMemoryUsageLedger(), explicitExecutor, titleMetadata,
                new CodexInternalModelRouteResolver(new MissingCredentialAccounts()));

            Assert.Equal(StatusCodes.Status200OK, explicitRoute.StatusCode);
            Assert.Equal("{\"title\":\"native route\"}", ReadAssistantText(explicitRoute.Body));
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
                LocalReplayPartition,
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
                LocalReplayPartition,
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
                vendorRequest.ToJsonString(), "vendor/flash", LocalReplayPartition, false);
            const string vendorResponse = """{"id":"resp-vendor-summary-history","object":"response","status":"completed","output":[{"type":"message","role":"assistant","content":[{"type":"output_text","text":"vendor answer"}]}]}""";
            Assert.True(stores.Portable.TryStorePortableCompleted(
                preparedVendor, vendorResponse, false, "vendor/flash", LocalReplayPartition));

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
                "vendor/flash", LocalReplayPartition, false);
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
    public async Task First_party_multi_result_tool_history_reaches_upstream(bool streaming)
    {
        var root = Path.Combine(Path.GetTempPath(), "llmgateway-multi-result-endpoint-" + Guid.NewGuid().ToString("N"));
        var directories = new LocalAppDataDirectoryProvider("LLMGateway", root);
        var repository = new SqliteGatewayConfigurationRepository(directories);
        await repository.InitializeAsync();
        await repository.UpsertLocalApiKeyAsync(new StoredLocalApiKey(
            "local", "Multi-result replay endpoint tests", LocalApiKey.ComputeSecretHash("sk-portable-test"), true, DateTime.UtcNow, null));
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
            var history = new JsonArray
            {
                new JsonObject { ["type"] = "reasoning", ["id"] = "r-exec", ["encrypted_content"] = "exec-native-state" },
                new JsonObject { ["type"] = "custom_tool_call", ["id"] = "ctc-exec", ["call_id"] = "call-exec", ["name"] = "exec", ["input"] = "{}" },
                new JsonObject { ["type"] = "custom_tool_call_output", ["call_id"] = "call-exec", ["output"] = "first" },
                new JsonObject { ["type"] = "custom_tool_call_output", ["call_id"] = "call-exec", ["output"] = "second" },
                new JsonObject { ["type"] = "reasoning", ["id"] = "r-wait", ["encrypted_content"] = "wait-native-state" },
                new JsonObject { ["type"] = "function_call", ["id"] = "fc-wait", ["call_id"] = "call-wait", ["name"] = "wait", ["arguments"] = "{}" },
                new JsonObject { ["type"] = "function_call_output", ["call_id"] = "call-wait", ["output"] = "waited" },
                new JsonObject { ["type"] = "custom_tool_call_output", ["call_id"] = "call-exec", ["output"] = "third" }
            };
            var request = new JsonObject { ["stream"] = streaming, ["input"] = history.DeepClone() };
            var upstreamResponse = streaming
                ? "data: {\"type\":\"response.completed\",\"response\":{\"id\":\"resp-multi-result\",\"object\":\"response\",\"status\":\"completed\",\"output\":[{\"type\":\"message\",\"role\":\"assistant\",\"content\":[{\"type\":\"output_text\",\"text\":\"continued\"}]}]}}\n\n"
                : """{"id":"resp-multi-result","object":"response","status":"completed","output":[{"type":"message","role":"assistant","content":[{"type":"output_text","text":"continued"}]}]}""";
            var executor = new RecordingCodexExecutor(upstreamResponse);

            var response = await SendAsync(request.ToJsonString(), modelId, services, runtime, catalog,
                new InMemoryUsageLedger(), executor);

            Assert.Equal(StatusCodes.Status200OK, response.StatusCode);
            Assert.Single(executor.Requests);
            Assert.Equal(streaming, executor.StreamingRequests[0]);
            using var upstream = JsonDocument.Parse(executor.Requests[0]);
            var upstreamInput = upstream.RootElement.GetProperty("input");
            Assert.Equal(8, upstreamInput.GetArrayLength());
            Assert.Equal(new[] { "first", "second", "third" }, upstreamInput.EnumerateArray()
                .Where(item => item.GetProperty("type").GetString() == "custom_tool_call_output")
                .Select(item => item.GetProperty("output").GetString())
                .ToArray());
            Assert.Equal(2, upstreamInput.EnumerateArray().Count(item =>
                item.GetProperty("type").GetString() == "reasoning" &&
                item.TryGetProperty("encrypted_content", out _)));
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
                vendorRequest.ToJsonString(), "vendor/flash", LocalReplayPartition, false);
            Assert.True(stores.Portable.TryStorePortableCompleted(
                preparedVendor, new JsonObject { ["object"] = "response", ["id"] = "resp-vendor-summary-history", ["status"] = "completed", ["output"] = new JsonArray(history[0]!.DeepClone(), history[1]!.DeepClone()) }.ToJsonString(), false, "vendor/flash", LocalReplayPartition, true));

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
                "vendor/flash", LocalReplayPartition, false);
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

    [Fact]
    public async Task Vendor_sequential_tool_rounds_reusing_call_id_replay_to_codex_without_conflict_and_normalize_cleanly()
    {
        var root = Path.Combine(Path.GetTempPath(), "llmgateway-dup-callid-endpoint-" + Guid.NewGuid().ToString("N"));
        var directories = new LocalAppDataDirectoryProvider("LLMGateway", root);
        var repository = new SqliteGatewayConfigurationRepository(directories);
        await repository.InitializeAsync();
        await repository.UpsertLocalApiKeyAsync(new StoredLocalApiKey(
            "local", "Duplicate call_id replay endpoint tests", LocalApiKey.ComputeSecretHash("sk-portable-test"), true, DateTime.UtcNow, null));
        await repository.UpsertProviderAsync(new StoredProvider(
            "vendor-responses",
            "Vendor",
            "https://vendor.example/v1",
            new LLMGateway.Infrastructure.WindowsDpapiSecretProtector().Protect("sk-vendor-test"),
            true,
            0,
            TimeoutSeconds: 10,
            Kind: ProviderKind.OpenAiCompatibleApiKey,
            Protocol: UpstreamProtocol.Responses));
        await repository.UpsertProviderModelAsync(new StoredProviderModel(
            "vendor-flash", "vendor-responses", "deepseek-v4.1-flash", "DeepSeek V4.1 Flash", "{}", true, 0));
        await repository.UpsertProviderAsync(new StoredProvider(
            "codex-oauth",
            "OpenAI",
            "",
            "",
            true,
            1,
            TimeoutSeconds: 10,
            Kind: ProviderKind.CodexOAuth));
        await repository.UpsertProviderModelAsync(new StoredProviderModel(
            "codex-model", "codex-oauth", "gpt-6-luna", "GPT 6 Luna", "{}", true, 1));
        await repository.SetAppSettingAsync(GatewayRuntimeConfiguration.PortableContextSettingKey, "true");

        var app = GatewayHost.CreateHost("http://127.0.0.1:0", directories);
        try
        {
            var services = app.Services;
            var runtime = services.GetRequiredService<GatewayRuntimeConfiguration>();
            await runtime.ReloadAsync();
            var catalog = services.GetRequiredService<GatewayCatalog>();
            var enabledModels = catalog.GetEnabledModels();
            var vendorModelId = enabledModels.Single(m => m.DirectMapping?.ProviderModelId == "vendor-flash").PublicModelId;
            var codexModelId = enabledModels.Single(m => m.DirectMapping?.ProviderModelId == "codex-model").PublicModelId;

            var vendorResponses = Enumerable.Range(1, 3)
                .Select(turn => JsonSerializer.Serialize(new
                {
                    id = $"resp-vendor-turn-{turn}",
                    @object = "response",
                    status = "completed",
                    output = new object[]
                    {
                        new
                        {
                            type = "reasoning",
                            id = $"rs_vendor_{turn}",
                            summary = new[] { new { type = "summary_text", text = $"vendor step {turn}" } },
                            encrypted_content = $"enc_vendor_{turn}"
                        },
                        new
                        {
                            type = "function_call",
                            id = "item_0",
                            call_id = "call_0",
                            name = "read_file",
                            arguments = $$"""{"turn":{{turn}}}"""
                        }
                    }
                }))
                .ToArray();

            var httpClientFactory = new QueuedHttpClientFactory(vendorResponses);
            var vendorExecutor = new RecordingCodexExecutor("""{"id":"unused","object":"response","status":"completed","output":[]}""");
            var vendorLedger = new InMemoryUsageLedger();

            var history = new JsonArray
            {
                new JsonObject { ["type"] = "message", ["role"] = "user", ["content"] = "Inspect three steps" }
            };

            for (var turn = 1; turn <= 3; turn++)
            {
                var vendorReq = new JsonObject
                {
                    ["stream"] = false,
                    ["input"] = history.DeepClone()
                };
                var vendorReply = await SendAsync(
                    vendorReq.ToJsonString(),
                    vendorModelId,
                    services,
                    runtime,
                    catalog,
                    vendorLedger,
                    vendorExecutor,
                    httpClientFactory: httpClientFactory);
                Assert.Equal(StatusCodes.Status200OK, vendorReply.StatusCode);

                history.Add(new JsonObject
                {
                    ["type"] = "reasoning",
                    ["id"] = $"rs_vendor_{turn}",
                    ["summary"] = new JsonArray(new JsonObject { ["type"] = "summary_text", ["text"] = $"vendor step {turn}" }),
                    ["encrypted_content"] = $"enc_vendor_{turn}"
                });
                history.Add(new JsonObject
                {
                    ["type"] = "function_call",
                    ["id"] = "item_0",
                    ["call_id"] = "call_0",
                    ["name"] = "read_file",
                    ["arguments"] = $$"""{"turn":{{turn}}}"""
                });
                history.Add(new JsonObject
                {
                    ["type"] = "function_call_output",
                    ["id"] = "item_out_0",
                    ["call_id"] = "call_0",
                    ["output"] = $"result {turn}"
                });
            }

            var codexRequest = new JsonObject
            {
                ["stream"] = false,
                ["store"] = false,
                ["input"] = history.DeepClone()
            };
            var codexExecutor = new RecordingCodexExecutor(
                """{"id":"resp-codex-ok","object":"response","status":"completed","output":[{"type":"message","role":"assistant","content":[{"type":"output_text","text":"resumed cleanly"}]}]}""");
            var codexLedger = new InMemoryUsageLedger();

            var codexReply = await SendAsync(
                codexRequest.ToJsonString(),
                codexModelId,
                services,
                runtime,
                catalog,
                codexLedger,
                codexExecutor);

            Assert.Equal(StatusCodes.Status200OK, codexReply.StatusCode);
            Assert.Single(codexExecutor.Requests);
            var recentUsage = await codexLedger.GetRecentAsync();
            Assert.Single(recentUsage);

            using var upstreamDoc = JsonDocument.Parse(codexExecutor.Requests[0]);
            var upstreamInput = upstreamDoc.RootElement.GetProperty("input").EnumerateArray().ToArray();
            Assert.DoesNotContain(upstreamInput, item => item.GetProperty("type").GetString() == "reasoning");

            var calls = upstreamInput.Where(item => item.GetProperty("type").GetString() == "function_call").ToArray();
            var outputs = upstreamInput.Where(item => item.GetProperty("type").GetString() == "function_call_output").ToArray();
            Assert.Equal(3, calls.Length);
            Assert.Equal(3, outputs.Length);
            Assert.Equal("call_0", calls[0].GetProperty("call_id").GetString());
            for (var i = 0; i < 3; i++)
            {
                Assert.Equal(calls[i].GetProperty("call_id").GetString(), outputs[i].GetProperty("call_id").GetString());
            }
            Assert.Equal(3, calls.Select(c => c.GetProperty("call_id").GetString()).Distinct(StringComparer.Ordinal).Count());

            var normalized = CodexResponsesRequestNormalizer.Normalize(codexExecutor.Requests[0]);
            using var normalizedDoc = JsonDocument.Parse(normalized);
            var normalizedIds = normalizedDoc.RootElement.GetProperty("input").EnumerateArray()
                .Where(item => item.GetProperty("type").GetString() == "function_call")
                .Select(item => item.GetProperty("id").GetString())
                .ToArray();
            Assert.Equal(3, normalizedIds.Distinct(StringComparer.Ordinal).Count());
        }
        finally
        {
            await app.DisposeAsync();
            try { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); }
            catch (IOException) { }
        }
    }

    private sealed class QueuedHttpClientFactory(IReadOnlyList<string> responses) : IHttpClientFactory
    {
        private int _index;

        public HttpClient CreateClient(string name) => new(new QueuedJsonHandler(this));

        private HttpResponseMessage NextResponse()
        {
            var body = responses[Interlocked.Increment(ref _index) - 1];
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json")
            };
        }

        private sealed class QueuedJsonHandler(QueuedHttpClientFactory owner) : HttpMessageHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
                => Task.FromResult(owner.NextResponse());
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
        CodexInternalModelRouteResolver? internalRouteResolver = null,
        CodexAccountResolver? accountResolver = null,
        IHttpClientFactory? httpClientFactory = null,
        string authorization = "Bearer sk-portable-test")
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
        context.Request.Headers.Authorization = authorization;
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
            httpClientFactory ?? services.GetRequiredService<IHttpClientFactory>(),
            ledger,
            services.GetRequiredService<ILoggerFactory>(),
            services.GetRequiredService<ResponsesChatCompletionsAdapter>(),
            executor,
            accountResolver ?? new CodexAccountResolver(new FakeAccounts()),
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
        public List<CodexExecutionCapture?> ExecutionCaptures { get; } = [];

        public Task<UpstreamResponse> ExecuteAsync(Provider provider, string accountId, string rawJson, bool streaming,
            bool useFastMode, bool allowTransportRetry, CodexExecutionCapture? executionCapture, string? sessionId,
            CancellationToken cancellationToken = default)
        {
            Sessions.Add(sessionId);
            ExecutionCaptures.Add(executionCapture);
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
    private sealed class FixedHttpClientFactory(HttpClient client) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => client;
    }

    private sealed class CapturingResponsesHandler : HttpMessageHandler
    {
        public List<string> Bodies { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Bodies.Add(await request.Content!.ReadAsStringAsync(cancellationToken));
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"id":"resp-vendor","object":"response","status":"completed","output":[]}""",
                    Encoding.UTF8, "application/json")
            };
        }
    }

    private sealed class FakeAccounts(string? workspace = null, string? subject = null) : IOAuthCredentialRepository
    {
        public Task<OAuthAccount?> FindAccountAsync(string id, CancellationToken cancellationToken = default)
            => Task.FromResult<OAuthAccount?>(new OAuthAccount("account", "codex-oauth", OAuthProviderKind.Codex,
                "Test", null, subject, true, OAuthAccountState.Ready, DateTimeOffset.UtcNow.AddHours(1), null, null, null, null, null,
                workspace is null ? "{}" : JsonSerializer.Serialize(new { chatgptAccountId = workspace })));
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

