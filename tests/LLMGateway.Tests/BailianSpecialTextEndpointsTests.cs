using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using LLMGateway.Core;
using LLMGateway.Core.Usage;
using LLMGateway.Infrastructure;
using LLMGateway.Infrastructure.Persistence;
using LLMGateway.Providers;
using LLMGateway.Server;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;

namespace LLMGateway.Tests;

public sealed class BailianSpecialTextEndpointsTests
{
    private const string EmbedReply = """
        { "object":"list","model":"text-embedding-v4","data":[{"index":0,"object":"embedding","embedding":[0.5,-0.25]}],"usage":{"total_tokens":4},"id":"native-fixture" }
        """;
    private const string RerankReply = """
        { "object":"list","results":[{"index":1,"document":{"text":"b"},"relevance_score":0.88}],"model":"qwen3-rerank","id":"native-fixture","usage":{"total_tokens":8} }
        """;
    private const string LegacyGrantSetting = "SpecialApi.AllowedModelGrants";
    private const string EmbeddingBody = """{"model":"embed","input":"text fixture","encoding_format":"float"}""";
    private const string RerankBody = """{"model":"rerank","query":"question","documents":["a","b"],"top_n":1,"return_documents":true,"instruct":"Prefer direct answers."}""";

    [Fact]
    public async Task Bailian_compatible_SDK_base_urls_preserve_wire_and_never_cross_into_generic()
    {
        await using var fixture = await OpenAsync();
        var embargo = await fixture.PostAsync("/v1/embeddings", EmbeddingBody);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, embargo.StatusCode);
        using var SDK = new HttpClient
        {
            BaseAddress = new Uri(fixture.Client.BaseAddress!, "/compatible-mode/v1/")
        };
        SDK.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "granted-synthetic-key");
        using var embedding = await SDK.PostAsync("embeddings", Json(EmbeddingBody));
        Assert.Equal(HttpStatusCode.OK, embedding.StatusCode);
        Assert.Equal(EmbedReply, await embedding.Content.ReadAsStringAsync());
        using var ranking = await fixture.PostAsync("/compatible-api/v1/reranks", RerankBody);
        Assert.Equal(HttpStatusCode.OK, ranking.StatusCode);
        Assert.Equal(RerankReply, await ranking.Content.ReadAsStringAsync());
        using var portableNotSupported = await fixture.PostAsync("/v1/rerank", RerankBody);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, portableNotSupported.StatusCode);
        Assert.False(embedding.Headers.Contains("X-LLMGateway-Trace-Id"));

        var usage = (await fixture.Ledger.GetRecentAsync()).ToArray();
        Assert.Collection(usage.OrderBy(record => record.PublicModelId, StringComparer.Ordinal),
            record => VerifyUsage(record, "embed-p", "embed-m", 4),
            record => VerifyUsage(record, "rerank-p", "rerank-m", 8));
        var storedTelemetry = JsonSerializer.Serialize(usage);
        foreach (var secret in new[] { "granted-synthetic-key", "sk-workspace-fixture", "sk-ranking-fixture",
                     "text fixture", "Prefer direct answers.", "native-fixture", "\"embedding\"" })
            Assert.DoesNotContain(secret, storedTelemetry, StringComparison.Ordinal);

        Assert.Equal(new[] { ProviderHttpPurpose.SpecialTextInference, ProviderHttpPurpose.SpecialTextInference },
            fixture.Upstream.Purposes.ToArray());
        Assert.Collection(fixture.Upstream.Requests,
            request => VerifyOutgoing(request, "https://work.cn-beijing.maas.aliyuncs.com/compatible-mode/v1/embeddings",
                "sk-workspace-fixture", EmbeddingBody, "text-embedding-v4"),
            request => VerifyOutgoing(request, "https://work.cn-beijing.maas.aliyuncs.com/compatible-api/v1/reranks",
                "sk-ranking-fixture", RerankBody, "qwen3-rerank"));
    }

    [Fact]
    public async Task Generic_embeddings_require_separate_configured_path_and_keep_base64_unmodified()
    {
        await using var fixture = await OpenAsync();
        using var wrongWire = await fixture.PostAsync("/compatible-mode/v1/embeddings",
            """{"model":"generic","input":"hello"}""");
        Assert.Equal(HttpStatusCode.UnprocessableEntity, wrongWire.StatusCode);
        fixture.Upstream.Reply = """
            {"object":"list","model":"fixture-embedding","data":[{"object":"embedding","index":0,"embedding":"AACAPwAAAEA="}],"usage":{"prompt_tokens":3,"total_tokens":3}}
            """;
        const string body = """{"model":"generic","input":["hello"],"dimensions":2,"encoding_format":"base64"}""";
        using var result = await fixture.PostAsync("/v1/embeddings", body);
        Assert.Equal(HttpStatusCode.OK, result.StatusCode);
        Assert.Equal(fixture.Upstream.Reply, await result.Content.ReadAsStringAsync());
        VerifyOutgoing(Assert.Single(fixture.Upstream.Requests), "https://generic.example/v1/embeddings",
            "fixture-generic-key", body, "fixture-embedding");
    }

    [Fact]
    public async Task Generic_rerank_requires_explicit_protocol_and_preserves_minimal_compatible_response()
    {
        await using var fixture = await OpenAsync();
        await fixture.Store.UpsertProviderModelAsync(new("generic-rank-m", "generic-p", "fixture-rank", "Rerank model", "{}", true, 0,
            Protocol: UpstreamProtocol.CompatibleRerank, PrimaryModelType: ModelType.Rerank,
            ModelTypesJson: GatewayConfigurationJson.SerializeModelTypes([ModelType.Rerank])));
        await fixture.Runtime.ReloadAsync();
        fixture.Upstream.Reply = """{"id":"ranking","results":[{"index":1,"relevance_score":0.88}]}""";
        const string body = """{"model":"generic-p/Rerank model","query":"question","documents":["a","b"],"top_n":1}""";
        using var unbound = await fixture.PostAsync("/v1/rerank", body.Replace("generic-p/Rerank model", "fixture-rank"));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, unbound.StatusCode);
        using var wrongWire = await fixture.PostAsync("/compatible-api/v1/reranks", body);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, wrongWire.StatusCode);
        using var chat = await fixture.PostAsync("/v1/chat/completions",
            """{"model":"generic-p/Rerank model","messages":[{"role":"user","content":"test"}]}""");
        Assert.Equal(HttpStatusCode.UnprocessableEntity, chat.StatusCode);
        Assert.Contains("model_protocol_wrong_endpoint", await chat.Content.ReadAsStringAsync());

        using var result = await fixture.PostAsync("/v1/rerank", body);

        Assert.Equal(HttpStatusCode.OK, result.StatusCode);
        Assert.Equal(fixture.Upstream.Reply, await result.Content.ReadAsStringAsync());
        VerifyOutgoing(Assert.Single(fixture.Upstream.Requests), "https://generic.example/v1/rerank",
            "fixture-generic-key", body, "fixture-rank");
    }

    [Fact]
    public async Task Explicit_compatible_embedding_uses_canonical_card_id_without_legacy_mapping()
    {
        await using var fixture = await OpenAsync();
        await fixture.Store.UpsertProviderModelAsync(new("explicit-embed-m", "generic-p", "fixture-embedding", "Embeddings", "{}", true, 0,
            Protocol: UpstreamProtocol.OpenAiEmbeddings, PrimaryModelType: ModelType.Embedding,
            ModelTypesJson: GatewayConfigurationJson.SerializeModelTypes([ModelType.Embedding])));
        await fixture.Runtime.ReloadAsync();
        fixture.Upstream.Reply = EmbedReply;
        const string body = """{"model":"generic-p/Embeddings","input":"fixture"}""";

        using var result = await fixture.PostAsync("/v1/embeddings", body);

        Assert.Equal(HttpStatusCode.OK, result.StatusCode);
        VerifyOutgoing(Assert.Single(fixture.Upstream.Requests), "https://generic.example/v1/embeddings",
            "fixture-generic-key", body, "fixture-embedding");
    }

    [Fact]
    public async Task Both_enabled_local_keys_use_eligible_models_without_grants_and_legacy_json_is_untouched()
    {
        await using var fixture = await OpenAsync();
        const string route = "/compatible-mode/v1/embeddings";
        Assert.Null(await fixture.Store.GetAppSettingAsync(LegacyGrantSetting));
        using var first = await fixture.PostAsync(route, EmbeddingBody);
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);

        await fixture.Store.SetAppSettingAsync(LegacyGrantSetting, "{invalid");
        using var second = await fixture.PostAsync(route, EmbeddingBody.Replace("embed", "EMBED"), "ordinary-synthetic-key");
        Assert.Equal(HttpStatusCode.OK, second.StatusCode);
        Assert.Equal("{invalid", await fixture.Store.GetAppSettingAsync(LegacyGrantSetting));
        Assert.Equal(2, fixture.Upstream.Requests.Count);
        Assert.All(fixture.Upstream.Requests, x => Assert.Equal("sk-workspace-fixture", x.Key));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("fixture-disabled-key")]
    [InlineData("sk-workspace-fixture")]
    [InlineData("not-an-issued-local-key")]
    public async Task Only_an_enabled_issued_bearer_key_can_use_an_eligible_text_model(string? token)
    {
        await using var fixture = await OpenAsync();
        using var request = await fixture.PostAsync("/compatible-mode/v1/embeddings", EmbeddingBody, token);
        Assert.Equal(HttpStatusCode.Unauthorized, request.StatusCode);
        Assert.Empty(fixture.Upstream.Requests);
    }

    [Fact]
    public async Task Unknown_implicit_and_wrong_operation_models_are_not_routed_with_a_valid_key()
    {
        await using var fixture = await OpenAsync();
        using var unknown = await fixture.PostAsync("/compatible-mode/v1/embeddings", EmbeddingBody.Replace("embed", "unknown"));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, unknown.StatusCode);
        using var implicitId = await fixture.PostAsync("/compatible-mode/v1/embeddings", EmbeddingBody.Replace("embed", "text-embedding-v4"));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, implicitId.StatusCode);
        using var wrongOperation = await fixture.PostAsync("/compatible-api/v1/reranks", RerankBody.Replace("rerank", "embed"));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, wrongOperation.StatusCode);
        Assert.Empty(fixture.Upstream.Requests);
    }

    [Fact]
    public async Task Rejected_body_redirect_and_bad_index_are_never_retried_or_leaked()
    {
        await using var fixture = await OpenAsync();
        const string route = "/compatible-mode/v1/embeddings";
        using var unsupported = await fixture.PostAsync(route, """{"model":"embed","input":[7,8]}""");
        Assert.Equal(HttpStatusCode.BadRequest, unsupported.StatusCode);
        using var unsupportedDimension = await fixture.PostAsync(route, """{"model":"embed","input":"hello","dimensions":99}""");
        Assert.Equal(HttpStatusCode.BadRequest, unsupportedDimension.StatusCode);
        using var duplicate = await fixture.PostAsync(route, """{"model":"embed","model":"generic","input":"hello"}""");
        Assert.Equal(HttpStatusCode.BadRequest, duplicate.StatusCode);
        Assert.Empty(fixture.Upstream.Requests);

        fixture.Upstream.Status = HttpStatusCode.TemporaryRedirect;
        using var redirect = await fixture.PostAsync(route, EmbeddingBody);
        Assert.Equal(HttpStatusCode.BadGateway, redirect.StatusCode);
        Assert.Contains("special_api_redirect_rejected", await redirect.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        Assert.Single(fixture.Upstream.Requests);

        fixture.Upstream.Status = HttpStatusCode.OK;
        fixture.Upstream.Reply = """{"data":[{"index":1,"embedding":[0.5]}],"secret":"do-not-return"}""";
        using var wrong = await fixture.PostAsync(route, EmbeddingBody);
        Assert.Equal(HttpStatusCode.BadGateway, wrong.StatusCode);
        Assert.DoesNotContain("do-not-return", await wrong.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        Assert.Equal(2, fixture.Upstream.Requests.Count);
    }

    [Theory]
    [InlineData("""{"object":"list","model":"text-embedding-v4","\u006dodel":"text-embedding-v4","data":[{"index":0,"object":"embedding","embedding":[0.5]}]}""")]
    [InlineData("""{"object":"list","model":"text-embedding-v4","data":[{"index":0,"object":"embedding","embedding":[0.5]}],"\u0073k-workspace-fixture":"echoed-property-name"}""")]
    [InlineData("""{"object":"list","model":"text-embedding-v4","data":[{"index":0,"index":0,"object":"embedding","embedding":[0.5]}]}""")]
    [InlineData("""{"object":"list","model":"text-embedding-v4","data":[{"index":0,"object":"embedding","embedding":[0.5]}],"usage":{"total_tokens":1,"total_tokens":2}}""")]
    [InlineData("""{"object":"list","model":"text-embedding-v4","data":[{"index":0,"object":"embedding","embedding":[0.5]}],"extension":{"fixture":"not-a-contract-field"}}""")]
    [InlineData("""{"object":"list","model":"text-embedding-v4","data":[{"index":0,"object":"embedding","embedding":[0.5]}],"id":"\u0073k-workspace-fixture"}""")]
    [InlineData("""{"object":"list","model":"text-embedding-v4","data":[{"index":0,"embedding":[0.5]}]}""")]
    [InlineData("""{"object":"list","model":"text-embedding-v4","data":[{"index":0,"object":"embedding","embedding":[0.5]}],"usage":{"total_tokens":"1"}}""")]
    public async Task Ambiguous_undocumented_or_credential_echo_responses_are_not_forwarded(string invalid)
    {
        await using var fixture = await OpenAsync();
        fixture.Upstream.Reply = invalid;
        using var result = await fixture.PostAsync("/compatible-mode/v1/embeddings", EmbeddingBody);
        Assert.Equal(HttpStatusCode.BadGateway, result.StatusCode);
        var response = await result.Content.ReadAsStringAsync();
        Assert.Contains("special_api_invalid_response", response, StringComparison.Ordinal);
        Assert.DoesNotContain("sk-workspace-fixture", response, StringComparison.Ordinal);
        Assert.DoesNotContain("not-a-contract-field", response, StringComparison.Ordinal);
        var attempt = Assert.Single(Assert.Single(await fixture.Ledger.GetRecentAsync()).Attempts);
        Assert.Equal(502, attempt.StatusCode);
        Assert.False(attempt.Tokens.HasAnyValue);
        Assert.Single(fixture.Upstream.Requests);
    }

    [Fact]
    public async Task Binary_vector_cannot_echo_provider_bearer()
    {
        await using var fixture = await OpenAsync();
        var response = new
        {
            @object = "list",
            model = "text-embedding-v4",
            data = new[] { new
            {
                @object = "embedding", index = 0,
                embedding = Convert.ToBase64String(Encoding.UTF8.GetBytes("sk-workspace-fixture"))
            } }
        };
        fixture.Upstream.Reply = JsonSerializer.Serialize(response);
        using var failed = await fixture.PostAsync("/compatible-mode/v1/embeddings",
            """{"model":"embed","input":"text fixture","encoding_format":"base64"}""");
        Assert.Equal(HttpStatusCode.BadGateway, failed.StatusCode);
        Assert.DoesNotContain(response.data[0].embedding, await failed.Content.ReadAsStringAsync(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("""{"text":"different document"}""")]
    [InlineData("""{"text":"b","text":"b"}""")]
    [InlineData("""{"text":"b","fixture":"unknown"}""")]
    public async Task Rerank_documents_must_be_the_original_requested_text_and_strict_shape(string document)
    {
        await using var fixture = await OpenAsync();
        fixture.Upstream.Reply = """
            {"object":"list","model":"qwen3-rerank","results":[{"index":1,"relevance_score":0.88,"document":
            """ + document + "}]}";
        using var result = await fixture.PostAsync("/compatible-api/v1/reranks", RerankBody);
        Assert.Equal(HttpStatusCode.BadGateway, result.StatusCode);
        Assert.DoesNotContain(document, await result.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        Assert.Single(fixture.Upstream.Requests);
    }

    [Theory]
    [InlineData("deleted")]
    [InlineData("disabled")]
    [InlineData("rotated")]
    public async Task Key_changed_during_provider_credential_validation_aborts_before_send(string change)
    {
        Fixture? opened = null;
        var validator = new CallbackValidator(async () =>
        {
            var store = opened!.Store;
            var key = Assert.Single((await store.LoadAsync()).LocalApiKeys, row => row.Id == "granted");
            if (change == "deleted") await store.DeleteLocalApiKeyAsync(key.Id);
            if (change == "disabled") await store.UpsertLocalApiKeyAsync(key with { Enabled = false });
            if (change == "rotated") await store.UpsertLocalApiKeyAsync(key with { KeyHash = LocalApiKey.ComputeSecretHash("rotated-synthetic-key") });
        });
        await using var fixture = await OpenAsync(services =>
            services.AddSingleton<IProviderCredentialDispatchValidator>(validator));
        opened = fixture;
        using var result = await fixture.PostAsync("/compatible-mode/v1/embeddings", EmbeddingBody);
        Assert.Equal(HttpStatusCode.Forbidden, result.StatusCode);
        Assert.Empty(fixture.Upstream.Requests);
        Assert.Empty(await fixture.Ledger.GetRecentAsync());
    }

    [Theory]
    [InlineData("provider")]
    [InlineData("model")]
    [InlineData("provider-credential")]
    [InlineData("alias")]
    [InlineData("duplicate")]
    [InlineData("different-binding")]
    public async Task Disabled_unexposed_ambiguous_or_rebound_route_is_denied_even_before_runtime_reload(string change)
    {
        Fixture? opened = null;
        var validator = new CallbackValidator(async () =>
        {
            var store = opened!.Store;
            var snapshot = await store.LoadAsync();
            var exposed = Assert.Single(snapshot.ExposedModels, row => row.PublicModelId == "embed");
            var provider = Assert.Single(snapshot.Providers, row => row.Id == "embed-p");
            var model = Assert.Single(snapshot.ProviderModels, row => row.Id == "embed-m");
            if (change == "alias") await store.DeleteExposedModelAsync(exposed.Id);
            if (change == "provider") await store.UpsertProviderAsync(provider with { Enabled = false });
            if (change == "model") await store.UpsertProviderModelAsync(model with { Enabled = false });
            if (change == "provider-credential")
                await store.UpsertProviderAsync(provider with { ProtectedApiKey = opened.Protector.Protect("sk-rotated-fixture-key") });
            if (change == "duplicate") await store.UpsertExposedModelAsync(exposed with { Id = "exposed-ambiguous", PublicModelId = "EMBED" });
            if (change == "different-binding")
            {
                // Same vendor, URL, protocol and upstream model; different configured provider/model identity.
                await store.UpsertProviderAsync(provider with { Id = "alternate-p", Name = "Alternate" });
                await store.UpsertProviderModelAsync(model with { Id = "alternate-m", ProviderId = "alternate-p" });
                await store.UpsertExposedModelAsync(exposed with { DirectProviderModelId = "alternate-m" });
            }
        });
        await using var fixture = await OpenAsync(services =>
            services.AddSingleton<IProviderCredentialDispatchValidator>(validator));
        opened = fixture;
        using var result = await fixture.PostAsync("/compatible-mode/v1/embeddings", EmbeddingBody);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, result.StatusCode);
        Assert.Empty(fixture.Upstream.Requests);
    }

    [Fact]
    public void Grants_are_strict_unique_and_allow_no_ambiguous_identity()
    {
        var grant = new SpecialApiModelGrant("key", "alias", "provider", "model", SpecialApiModelGrants.Embeddings);
        Assert.True(SpecialApiModelGrants.TryRead(SpecialApiModelGrants.Serialize([grant]), out var parsed));
        Assert.Equal(grant, Assert.Single(parsed));
        Assert.Throws<ArgumentException>(() => SpecialApiModelGrants.Serialize(
            [grant, grant with { PublicModelId = "Alias", ProviderModelId = "another" }]));
        Assert.Throws<ArgumentException>(() => SpecialApiModelGrants.Serialize([grant with { LocalKeyId = " key" }]));
        Assert.False(SpecialApiModelGrants.TryRead("""[{"localKeyId":"key","localKeyId":"key"}]""", out parsed));
        Assert.Empty(parsed);
        Assert.False(SpecialApiModelGrants.TryRead("""[{"localKeyId":"\ud800","publicModelId":"alias","providerId":"p","providerModelId":"m","operation":"embeddings"}]""", out parsed));
        Assert.Empty(parsed);
    }

    [Theory]
    [InlineData("https://work.cn-beijing.maas.aliyuncs.com/compatible-api/v1", "qwen3-rerank", ModelType.Rerank, true)]
    [InlineData("https://work.cn-beijing.maas.aliyuncs.com/compatible-mode/v1", "qwen3-rerank", ModelType.Rerank, false)]
    [InlineData("https://work.cn-beijing.maas.aliyuncs.com/compatible-api/v1", "gte-rerank-v2", ModelType.Rerank, false)]
    [InlineData("https://work.ap-southeast-1.maas.aliyuncs.com/compatible-mode/v1", "text-embedding-v4", ModelType.Embedding, false)]
    [InlineData("https://work.cn-beijing.maas.aliyuncs.com.fixture.example/compatible-mode/v1", "text-embedding-v4", ModelType.Embedding, false)]
    [InlineData("https://work.cn-beijing.maas.aliyuncs.com/compatible-mode/v1?x=1", "text-embedding-v4", ModelType.Embedding, false)]
    [InlineData("https://token-plan.cn-beijing.maas.aliyuncs.com/compatible-mode/v1", "text-embedding-v4", ModelType.Embedding, false)]
    public void Paid_Bailian_catalog_never_infers_alternate_paths_models_or_regions(string url, string upstreamModel, ModelType type, bool accepted)
        => Assert.Equal(accepted, BailianSpecialTextCatalog.TryResolve(url, upstreamModel, type, out _, out _));

    private static void VerifyUsage(UsageRecord record, string providerId, string providerModelId, long tokens)
    {
        Assert.True(Guid.TryParseExact(record.RequestId, "N", out _));
        Assert.Equal(200, record.FinalStatusCode);
        Assert.True(record.DurationMilliseconds >= 0);
        Assert.NotNull(record.FinishedAt);
        var attempt = Assert.Single(record.Attempts);
        Assert.Equal(providerId, attempt.ProviderId);
        Assert.Equal(providerModelId, attempt.ProviderModelId);
        Assert.NotNull(attempt.ProviderCredentialId);
        Assert.Equal(tokens, attempt.Tokens.TotalTokens);
        Assert.Null(attempt.Tokens.InputTokens);
        Assert.Null(attempt.EstimatedCost);
        Assert.Null(attempt.PriceSnapshot?.InputPerMillionTokens);
        Assert.Null(attempt.PriceSnapshot?.CachedReadPerMillionTokens);
        Assert.Null(attempt.PriceSnapshot?.CacheWritePerMillionTokens);
        Assert.Null(attempt.PriceSnapshot?.OutputPerMillionTokens);
        Assert.Null(attempt.PriceSnapshot?.Currency);
    }

    private static void VerifyOutgoing(SeenRequest request, string endpoint, string key, string original, string model)
    {
        Assert.Equal(endpoint, request.Endpoint);
        Assert.Equal(key, request.Key);
        using var sent = JsonDocument.Parse(request.Body);
        using var input = JsonDocument.Parse(original);
        Assert.Equal(model, sent.RootElement.GetProperty("model").GetString());
        Assert.Equal(input.RootElement.EnumerateObject().Select(field => field.Name),
            sent.RootElement.EnumerateObject().Select(field => field.Name));
        foreach (var field in input.RootElement.EnumerateObject().Where(field => !field.NameEquals("model")))
            Assert.True(JsonElement.DeepEquals(field.Value, sent.RootElement.GetProperty(field.Name)));
    }

    private static StringContent Json(string json) => new(json, Encoding.UTF8, "application/json");

    private static async Task<Fixture> OpenAsync(Action<IServiceCollection>? customize = null)
    {
        var upstream = new FakeUpstream();
        var app = GatewayHost.CreateHost("http://127.0.0.1:0",
            new LocalAppDataDirectoryProvider("LLMGateway", Path.Combine(Path.GetTempPath(), "gateway-special-fixtures", Guid.NewGuid().ToString("N"))),
            null, services =>
            {
                services.AddSingleton<IProviderHttpClientResolver>(upstream);
                customize?.Invoke(services);
            });
        var store = app.Services.GetRequiredService<IStoredGatewayConfigurationRepository>();
        var protector = app.Services.GetRequiredService<IReversibleSecretProtector>();
        await store.InitializeAsync();
        await store.SetAppSettingAsync(GatewayRuntimeConfiguration.DiagnosticsSettingKey, "true");
        await store.UpsertLocalApiKeyAsync(new("granted", "Granted", LocalApiKey.ComputeSecretHash("granted-synthetic-key"),
            true, DateTime.UtcNow, null));
        await store.UpsertLocalApiKeyAsync(new("ordinary", "Ordinary", LocalApiKey.ComputeSecretHash("ordinary-synthetic-key"),
            true, DateTime.UtcNow, null));
        await store.UpsertLocalApiKeyAsync(new("disabled", "Disabled", LocalApiKey.ComputeSecretHash("fixture-disabled-key"),
            false, DateTime.UtcNow, null));
        async Task AddAsync(string provider, string model, string alias, string url, string key, string upstreamId, ModelType type)
        {
            await store.UpsertProviderAsync(new(provider, provider, url, protector.Protect(key), true, 0));
            await store.UpsertProviderModelAsync(new(model, provider, upstreamId, model, "{}", true, 0,
                PrimaryModelType: type, ModelTypesJson: GatewayConfigurationJson.SerializeModelTypes([type])));
            await store.UpsertExposedModelAsync(new("exposed-" + alias, alias, alias, "Direct", model, null, true, 0));
        }
        await AddAsync("embed-p", "embed-m", "embed", "https://work.cn-beijing.maas.aliyuncs.com/compatible-mode/v1",
            "sk-workspace-fixture", "text-embedding-v4", ModelType.Embedding);
        await AddAsync("rerank-p", "rerank-m", "rerank", "https://work.cn-beijing.maas.aliyuncs.com/compatible-api/v1",
            "sk-ranking-fixture", "qwen3-rerank", ModelType.Rerank);
        await AddAsync("generic-p", "generic-m", "generic", "https://generic.example/v1",
            "fixture-generic-key", "fixture-embedding", ModelType.Embedding);
        await app.StartAsync();
        return new(app, store, upstream, new HttpClient { BaseAddress = new Uri(app.Urls.Single()) });
    }

    [Fact]
    public async Task Grant_candidate_list_only_offers_exact_configured_models_and_does_not_call_upstream()
    {
        await using var fixture = await OpenAsync();
        var rows = SpecialApiGrantCatalog.List(fixture.Runtime, "granted");
        Assert.Contains(rows, row => row.Grant == fixture.EmbedGrant);
        Assert.Contains(rows, row => row.Grant == fixture.RerankGrant);
        Assert.Contains(rows, row => row.Grant == fixture.GenericGrant);
        Assert.All(rows, row => Assert.Equal("granted", row.Grant.LocalKeyId));
        Assert.Empty(SpecialApiGrantCatalog.List(fixture.Runtime, "not-a-key"));
        Assert.Empty(fixture.Upstream.Requests);
    }

    private sealed class Fixture(WebApplication app, IStoredGatewayConfigurationRepository store, FakeUpstream upstream, HttpClient client) : IAsyncDisposable
    {
        internal IStoredGatewayConfigurationRepository Store { get; } = store;
        internal GatewayRuntimeConfiguration Runtime { get; } = app.Services.GetRequiredService<GatewayRuntimeConfiguration>();
        internal IReversibleSecretProtector Protector { get; } = app.Services.GetRequiredService<IReversibleSecretProtector>();
        internal IUsageLedger Ledger { get; } = app.Services.GetRequiredService<IUsageLedger>();
        internal FakeUpstream Upstream { get; } = upstream;
        internal HttpClient Client { get; } = client;
        internal SpecialApiModelGrant EmbedGrant { get; } = new("granted", "embed", "embed-p", "embed-m", SpecialApiModelGrants.Embeddings);
        internal SpecialApiModelGrant RerankGrant { get; } = new("granted", "rerank", "rerank-p", "rerank-m", SpecialApiModelGrants.Rerank);
        internal SpecialApiModelGrant GenericGrant { get; } = new("granted", "generic", "generic-p", "generic-m", SpecialApiModelGrants.Embeddings);

        internal async Task<HttpResponseMessage> PostAsync(string route, string body, string? token = "granted-synthetic-key")
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, route) { Content = Json(body) };
            if (token is not null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            return await Client.SendAsync(request);
        }

        public async ValueTask DisposeAsync()
        {
            Client.Dispose();
            await app.DisposeAsync();
        }
    }

    private sealed class CallbackValidator(Func<Task> callback) : IProviderCredentialDispatchValidator
    {
        public async ValueTask<string?> ValidateAsync(ProviderKind kind, string providerId, string? credentialId,
            string apiKey, string baseUrl, UpstreamProtocol protocol, int? expectedCredentialRevision,
            CancellationToken cancellationToken = default)
        {
            await callback();
            return null;
        }
    }

    private sealed record SeenRequest(string Endpoint, string? Key, string Body);

    private sealed class FakeUpstream : HttpMessageHandler, IProviderHttpClientResolver
    {
        internal ConcurrentQueue<SeenRequest> Requests { get; } = new();
        internal ConcurrentQueue<ProviderHttpPurpose> Purposes { get; } = new();
        internal HttpStatusCode Status { get; set; } = HttpStatusCode.OK;
        internal string? Reply { get; set; }

        public ProviderHttpClientLease AcquireClient(ProviderNetworkOptions options, ProviderHttpPurpose purpose)
        {
            Purposes.Enqueue(purpose);
            return new(new HttpClient(this, disposeHandler: false));
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Enqueue(new(request.RequestUri!.AbsoluteUri, request.Headers.Authorization?.Parameter,
                await request.Content!.ReadAsStringAsync(cancellationToken)));
            var body = Reply ?? (request.RequestUri.AbsolutePath.EndsWith("/reranks", StringComparison.Ordinal) ? RerankReply : EmbedReply);
            var response = new HttpResponseMessage(Status) { Content = Json(body) };
            if ((int)Status is >= 300 and < 400) response.Headers.Location = new Uri("https://do-not-follow.example/");
            return response;
        }
    }
}
