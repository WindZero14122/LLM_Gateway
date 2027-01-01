using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using LLMGateway.App;
using LLMGateway.Core.AgentProgress;
using LLMGateway.Core;
using LLMGateway.Core.OAuth;
using LLMGateway.Core.Usage;
using LLMGateway.Infrastructure;
using LLMGateway.Infrastructure.Persistence;
using LLMGateway.Providers.Codex;
using LLMGateway.Server;
using LLMGateway.Server.OAuth;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace LLMGateway.Tests;

/// <summary>Local OAuth management endpoint smoke tests; no real OAuth endpoint or browser is contacted.</summary>
public sealed class CodexOAuthEndpointTests : IAsyncLifetime
{
    private const string ApiKey = "sk-local-oauth-endpoint-test";
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), "llm-gateway-oauth-endpoint-tests-" + Guid.NewGuid().ToString("N"));
    private LocalAppDataDirectoryProvider _directories = null!;
    private SqliteGatewayConfigurationRepository _repository = null!;
    private WebApplication _app = null!;
    private HttpClient _client = null!;
    private readonly PaceTransport _paceTransport = new();
    private readonly PaceTokens _paceTokens = new();

    public async Task InitializeAsync()
    {
        _directories = new LocalAppDataDirectoryProvider("LLMGateway", _tempDir);
        _repository = new SqliteGatewayConfigurationRepository(_directories);
        await _repository.InitializeAsync();
        await _repository.UpsertLocalApiKeyAsync(new StoredLocalApiKey(
            "test-key",
            "Desktop",
            LocalApiKey.ComputeSecretHash(ApiKey),
            true,
            DateTime.UtcNow,
            null));

        _app = GatewayHost.CreateHost("http://127.0.0.1:0", _directories, null, services =>
        {
            services.AddSingleton<IOAuthTokenCoordinator>(_paceTokens);
            services.AddSingleton(_ => new CodexOAuthClient(new HttpClient(_paceTransport),
                CodexOAuthOptions.Create(new Uri("https://test.invalid/authorize"), new Uri("https://test.invalid/token"), "fixture")));
        });
        await _app.StartAsync();
        _client = new HttpClient { BaseAddress = new Uri(_app.Urls.First()) };
    }

    public async Task DisposeAsync()
    {
        _client.Dispose();
        await _app.StopAsync();
        await _app.DisposeAsync();
        try
        {
            Directory.Delete(_tempDir, recursive: true);
        }
        catch
        {
            // Temporary cleanup is best effort and does not change endpoint assertions.
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Live_quota_pace_uses_only_account_history_and_no_extra_upstream_requests(bool rejectFirst)
    {
        const string provider = "codex-live-pace";
        const string chatGptAccount = "fixture-chatgpt-account";
        const string subject = "fixture-subject";
        var now = DateTimeOffset.UtcNow;
        var reset = DateTimeOffset.FromUnixTimeSeconds(now.AddMinutes(40).ToUnixTimeSeconds());
        var weekReset = DateTimeOffset.FromUnixTimeSeconds(now.AddDays(3).ToUnixTimeSeconds());
        var scope = OAuthAccountScopeKey.FromCodexIdentity(chatGptAccount, subject)!;
        await _repository.UpsertProviderAsync(new StoredProvider(
            provider, "OpenAI fixture", string.Empty, string.Empty, true, 0, Kind: ProviderKind.CodexOAuth));
        await new SqliteOAuthCredentialRepository(_directories).SaveAsync(
            new OAuthAccount(provider, provider, OAuthProviderKind.Codex, "Fixture", null, subject, true,
                OAuthAccountState.Ready, now.AddHours(1), null, null, null, null, null, "{}"),
            new OAuthCredential(provider, "dpapi:v1:AA==", null, null, "Bearer", now.AddHours(1), null, 1));

        var history = new SqliteCodexOAuthQuotaHistoryStore(_directories);
        var sample = new CodexOAuthUsageSnapshot(now.AddMinutes(-20), "codex", "plus",
            new CodexOAuthUsageWindow(20m, 300, reset),
            new CodexOAuthUsageWindow(10m, 10_080, weekReset), null);
        await history.RecordAsync(provider, provider, scope, sample);
        await history.RecordAsync(provider, provider, scope, sample with
        {
            FetchedAtUtc = now.AddMinutes(-10),
            Primary = sample.Primary! with { UsedPercent = 40m }
        });
        await history.RecordAsync(provider, provider, OAuthAccountScopeKey.FromCodexIdentity("other-chatgpt", "other-subject")!, sample with
        {
            FetchedAtUtc = now.AddMinutes(-5),
            Primary = sample.Primary! with { UsedPercent = 90m }
        });

        _paceTokens.Lease = new OAuthAccessTokenLease(provider, "fixture-token", now.AddHours(1),
            AccountSubjectId: subject, ChatGptAccountId: chatGptAccount);
        var calls = 0;
        _paceTransport.Respond = upstream =>
        {
            Assert.Equal(HttpMethod.Get, upstream.Method);
            Assert.Equal(CodexOAuthDefaults.UsageEndpoint, upstream.RequestUri);
            Assert.Equal(chatGptAccount, Assert.Single(upstream.Headers.GetValues("ChatGPT-Account-Id")));
            if (Interlocked.Increment(ref calls) == 1 && rejectFirst)
                return new HttpResponseMessage(HttpStatusCode.Unauthorized);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = System.Net.Http.Json.JsonContent.Create(new
                {
                    limit_id = "codex",
                    plan_type = "plus",
                    rate_limit = new
                    {
                        primary_window = new { used_percent = 60, window_minutes = 300, reset_at = reset.ToUnixTimeSeconds() },
                        secondary_window = new { used_percent = 10, window_minutes = 10_080, reset_at = weekReset.ToUnixTimeSeconds() }
                    }
                })
            };
        };

        using var request = new HttpRequestMessage(HttpMethod.Get, $"/admin/oauth/codex/usage?providerId={provider}");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", ApiKey);
        using var response = await _client.SendAsync(request);
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, body);
        using var json = System.Text.Json.JsonDocument.Parse(body);
        var primary = json.RootElement.GetProperty("primary");
        Assert.Equal(40m, primary.GetProperty("remainingPercent").GetDecimal());
        Assert.Equal("LikelyExhaustedEarly", primary.GetProperty("paceStatus").GetString());
        Assert.True(primary.GetProperty("projectedEarlyBySeconds").GetDouble() > 0);
        Assert.True(primary.GetProperty("expectedUsedPercent").GetDecimal() > 0m);
        Assert.Equal(primary.GetProperty("usedPercent").GetDecimal() - primary.GetProperty("expectedUsedPercent").GetDecimal(),
            primary.GetProperty("paceDeltaPercent").GetDecimal());
        Assert.True(primary.GetProperty("estimatedTimeToExhaustionSeconds").GetDouble() > 0);
        var secondary = json.RootElement.GetProperty("secondary");
        Assert.Equal("OnTrack", secondary.GetProperty("paceStatus").GetString());
        Assert.True(secondary.GetProperty("paceDeltaPercent").GetDecimal() < 0m);
        Assert.Equal(rejectFirst ? 2 : 1, calls);
        Assert.Equal(rejectFirst ? 1 : 0, _paceTokens.Invalidations);
    }


    [Fact]
    public async Task Desktop_catalog_never_reuses_account_A_after_relogin_on_same_provider()
    {
        const string provider = "codex-switch-catalog";
        const string model = "gpt-6.2-astra";
        var now = DateTimeOffset.UtcNow;
        var providerConfig = new StoredProvider(provider, "OpenAI fixture", "", "", true, 0, Kind: ProviderKind.CodexOAuth);
        await _repository.UpsertProviderAsync(providerConfig);
        var accounts = new SqliteOAuthCredentialRepository(_directories);
        var catalog = new AgentProgressOAuthCatalog();
        var witnessRegistry = _app.Services.GetRequiredService<CodexCatalogScopeWitness>();
        var board = new AgentProgressBoard();
        board.SetEnabled(true);
        var marker = Guid.NewGuid();
        board.Apply(Guid.NewGuid(), new(AgentProgressAction.Start, marker, 1,
            Category: AgentProgressCategory.Gateway, Role: AgentProgressRole.Test,
            Stage: AgentProgressStage.Working, RequestedModelId: model));

        async Task Login(string name, DateTimeOffset timestamp)
        {
            var localAccount = "account-" + name;
            var localSubject = "subject-" + name;
            await accounts.SaveAsync(new(provider, provider, OAuthProviderKind.Codex, "Fixture", null, localSubject, true,
                OAuthAccountState.Ready, now.AddHours(1), null, timestamp, null, null, null,
                JsonSerializer.Serialize(new { chatgptAccountId = localAccount })),
                new OAuthCredential(provider, "dpapi:v1:AA==", null, null, "Bearer", now.AddHours(1), null, 1));
            _paceTokens.Lease = new(provider, "fixture-token", now.AddHours(1), localAccount, AccountSubjectId: localSubject);
        }

        async Task<AgentProgressOAuthGeneration?> Current(string id)
            => AgentProgressOAuthGeneration.FromAccount(await accounts.FindAccountAsync(id), id);

        async Task<string> View()
            => Assert.Single(SidebarAgentProgressPresentation.Project(board.Snapshot(), await catalog.VerifyAsync(Current)).Rows).Request;

        async Task<HttpStatusCode> Fetch(bool sendNonce = true, CodexCatalogScopeWitness? registrar = null)
        {
            var started = Assert.IsType<AgentProgressOAuthGeneration>(await Current(provider));
            using var lease = Assert.IsType<AgentProgressOAuthCatalog.Fetch>(catalog.BeginFetch(provider, started));
            using var witness = Assert.IsType<CodexCatalogScopeWitness.Observation>((registrar ?? witnessRegistry).Register(provider, started.Scope));
            using var request = new HttpRequestMessage(HttpMethod.Get, "/admin/oauth/codex/models?providerId=" + provider);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", ApiKey);
            if (sendNonce) request.Headers.Add(CodexCatalogScopeWitness.RequestHeader, witness.RequestId);
            using var response = await _client.SendAsync(request);
            var json = await response.Content.ReadAsStringAsync();
            // The correlation and scope are not included in the Gateway API response or sent upstream.
            Assert.DoesNotContain(started.Scope, json);
            Assert.DoesNotContain(witness.RequestId, json);
            Assert.False(response.Headers.Contains(CodexCatalogScopeWitness.RequestHeader));
            lease.ObserveFailure(witness);
            if (response.IsSuccessStatusCode)
            {
                using var document = JsonDocument.Parse(json);
                lease.CompleteSuccessfulResponse(document.RootElement.GetProperty("models"), witness, await Current(provider));
            }
            return response.StatusCode;
        }

        var upstreamCalls = 0;
        var mode = HttpStatusCode.OK;
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var unblock = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _paceTransport.RespondAsync = async (request, cancellationToken) =>
        {
            Assert.False(request.Headers.Contains(CodexCatalogScopeWitness.RequestHeader));
            var upstreamAccount = Assert.Single(request.Headers.GetValues("ChatGPT-Account-Id"));
            var number = Interlocked.Increment(ref upstreamCalls);
            if (number == 2)
            {
                Assert.Equal("account-A", upstreamAccount);
                entered.TrySetResult();
                await unblock.Task.WaitAsync(TimeSpan.FromSeconds(5), cancellationToken);
            }
            return new HttpResponseMessage(mode)
            {
                Content = System.Net.Http.Json.JsonContent.Create(new
                {
                    models = new[] { new { slug = model, display_name = "Name " + upstreamAccount[^1], visibility = "list" } }
                })
            };
        };

        await Login("A", now);
        Assert.Equal(HttpStatusCode.OK, await Fetch());
        Assert.StartsWith("Name A", await View());
        Assert.Equal(1, upstreamCalls); // Status rendering alone performs no provider fetch.
        var lateA = Fetch();
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await Login("B", now.AddSeconds(1));
            Assert.DoesNotContain("Name A", await View());
            Assert.Equal(2, upstreamCalls);
            Assert.Equal(HttpStatusCode.OK, await Fetch());
            Assert.StartsWith("Name B", await View());
        }
        finally { unblock.TrySetResult(); }
        Assert.Equal(HttpStatusCode.OK, await lateA);
        Assert.StartsWith("Name B", await View());

        mode = HttpStatusCode.BadGateway;
        Assert.Equal(HttpStatusCode.BadRequest, await Fetch());
        Assert.StartsWith("Name B", await View()); // Same generation transient failure preserves the last good.
        mode = HttpStatusCode.Unauthorized;
        Assert.Equal(HttpStatusCode.BadRequest, await Fetch());
        Assert.DoesNotContain("Name B", await View()); // Auth failure invalidates the still-enabled generation.
        mode = HttpStatusCode.OK;
        Assert.Equal(HttpStatusCode.OK, await Fetch());
        Assert.StartsWith("Name B", await View());
        await _repository.UpsertProviderAsync(providerConfig with { Enabled = false });
        Assert.Equal(HttpStatusCode.NotFound, await Fetch());
        Assert.DoesNotContain("Name B", await View());
        await _repository.UpsertProviderAsync(providerConfig);
        Assert.Equal(HttpStatusCode.OK, await Fetch());
        Assert.StartsWith("Name B", await View());
        // The authenticated transport actually used a different account from the row being observed.
        var leaseB = _paceTokens.Lease!;
        _paceTokens.Lease = leaseB with { ChatGptAccountId = "account-A", AccountSubjectId = "subject-A" };
        Assert.Equal(HttpStatusCode.OK, await Fetch()); // Import behavior remains unchanged.
        Assert.DoesNotContain("Name A", await View());
        Assert.DoesNotContain("Name B", await View());
        _paceTokens.Lease = leaseB;
        Assert.Equal(HttpStatusCode.OK, await Fetch());
        Assert.StartsWith("Name B", await View());

        // Without a correlated request, importing models can still succeed, but
        // a missing nonce or one from another host's registry cannot name tasks.
        Assert.Equal(HttpStatusCode.OK, await Fetch(sendNonce: false));
        Assert.DoesNotContain("Name B", await View());
        Assert.Equal(HttpStatusCode.OK, await Fetch());
        Assert.StartsWith("Name B", await View());
        Assert.Equal(HttpStatusCode.OK, await Fetch(registrar: new CodexCatalogScopeWitness()));
        Assert.DoesNotContain("Name B", await View());
        Assert.Equal(HttpStatusCode.OK, await Fetch());
        Assert.StartsWith("Name B", await View());

        await accounts.DeleteAsync(provider);
        Assert.Null(await Current(provider));
        Assert.DoesNotContain("Name B", await View());
        Assert.Equal(13, upstreamCalls);
    }

    private sealed class PaceTransport : HttpMessageHandler
    {
        public Func<HttpRequestMessage, HttpResponseMessage>? Respond { get; set; }
        public Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>>? RespondAsync { get; set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => RespondAsync?.Invoke(request, cancellationToken)
                ?? Task.FromResult((Respond ?? throw new InvalidOperationException("Unexpected live quota request."))(request));
    }

    private sealed class PaceTokens : IOAuthTokenCoordinator
    {
        public OAuthAccessTokenLease? Lease { get; set; }
        public int Invalidations { get; private set; }

        public Task<OAuthAccessTokenLease> AcquireAsync(string accountId, CancellationToken cancellationToken = default)
        {
            Assert.Equal(accountId, Lease?.AccountId);
            return Task.FromResult(Lease!);
        }

        public Task InvalidateAsync(string accountId, OAuthInvalidationReason reason, CancellationToken cancellationToken = default)
        {
            Assert.Equal(accountId, Lease?.AccountId);
            Assert.Equal(OAuthInvalidationReason.AccessTokenRejected, reason);
            Invalidations++;
            return Task.CompletedTask;
        }
    }

    [Fact]
    public async Task Model_usage_requires_key_and_reads_current_account_without_prices_or_upstream()
    {
        const string provider = "codex-model-usage-provider";
        const string account = "account-test";
        const string subject = "subject-test";
        var now = DateTimeOffset.UtcNow;
        var scope = OAuthAccountScopeKey.FromCodexIdentity(account, subject)!;
        await _repository.UpsertProviderAsync(new StoredProvider(
            provider, "OpenAI", string.Empty, string.Empty, true, 0, Kind: ProviderKind.CodexOAuth));
        await new SqliteOAuthCredentialRepository(_directories).SaveAsync(
            new OAuthAccount(provider, provider, OAuthProviderKind.Codex, "OpenAI", null, subject, true,
                OAuthAccountState.Ready, now.AddHours(1), null, null, null, null, null,
                System.Text.Json.JsonSerializer.Serialize(new { chatgptAccountId = account })),
            new OAuthCredential(provider, "dpapi:v1:AA==", null, null, "Bearer", now.AddHours(1), null, 1));
        await new SqliteUsageLedger(_directories).RecordAsync(new UsageRecord(
            "model-usage-current", now.AddMinutes(-1), "public-alias", false, 200, 120,
            [new UsageAttempt(provider, "alias", "observed-upstream", 200, true, false,
                new UsageTokens(100, 20, null, 9, null, null), 20, 120, OAuthAccountScopeKey: scope),
             new UsageAttempt(provider, "alias", "different-account-model", 200, true, false,
                new UsageTokens(900, 0, null, 20, null, null), 20, 120, OAuthAccountScopeKey: "other-account")]));

        var url = $"/admin/oauth/codex/model-usage?providerId={provider}&lookbackDays=100";
        using var unauthorized = await _client.GetAsync(url);
        Assert.Equal(HttpStatusCode.Unauthorized, unauthorized.StatusCode);

        using var missing = new HttpRequestMessage(HttpMethod.Get, url);
        missing.Headers.Authorization = new AuthenticationHeaderValue("Bearer", ApiKey);
        using var missingResponse = await _client.SendAsync(missing);
        Assert.Equal(HttpStatusCode.BadRequest, missingResponse.StatusCode);

        using var stale = new HttpRequestMessage(HttpMethod.Get, url);
        stale.Headers.Authorization = new AuthenticationHeaderValue("Bearer", ApiKey);
        stale.Headers.Add(LLMGateway.Server.OAuth.CodexOAuthEndpoints.ModelUsageAccountScopeHeader, "different-scope");
        using var staleResponse = await _client.SendAsync(stale);
        Assert.Equal(HttpStatusCode.Conflict, staleResponse.StatusCode);
        Assert.DoesNotContain("different-account-model", await staleResponse.Content.ReadAsStringAsync());

        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", ApiKey);
        request.Headers.Add(LLMGateway.Server.OAuth.CodexOAuthEndpoints.ModelUsageAccountScopeHeader, scope);
        using var response = await _client.SendAsync(request);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(response.Headers.CacheControl?.NoStore);
        var json = await response.Content.ReadAsStringAsync();
        using var doc = System.Text.Json.JsonDocument.Parse(json);
        Assert.Equal(7, doc.RootElement.GetProperty("lookbackDays").GetInt32());
        var row = Assert.Single(doc.RootElement.GetProperty("observations").GetProperty("models").EnumerateArray());
        Assert.Equal("observed-upstream", row.GetProperty("upstreamModelId").GetString());
        Assert.Equal(20L, row.GetProperty("cachedInputTokens").GetInt64());
        Assert.Equal(80L, row.GetProperty("uncachedInputTokens").GetInt64());
        Assert.Equal(1, row.GetProperty("uncachedInputMeasuredAttempts").GetInt32());
        Assert.DoesNotContain(scope, json, StringComparison.Ordinal);

        // Keep the same provider and replace only its logged-in identity.
        const string nextAccount = "account-replacement";
        const string nextSubject = "subject-replacement";
        var nextScope = OAuthAccountScopeKey.FromCodexIdentity(nextAccount, nextSubject)!;
        await new SqliteOAuthCredentialRepository(_directories).SaveAsync(
            new OAuthAccount(provider, provider, OAuthProviderKind.Codex, "Replacement", null, nextSubject, true,
                OAuthAccountState.Ready, now.AddHours(1), null, null, null, null, null,
                System.Text.Json.JsonSerializer.Serialize(new { chatgptAccountId = nextAccount })),
            new OAuthCredential(provider, "dpapi:v1:AA==", null, null, "Bearer", now.AddHours(1), null, 2));
        await new SqliteUsageLedger(_directories).RecordAsync(new UsageRecord(
            "model-usage-replacement", now.AddMinutes(-1), "public-alias", false, 200, 120,
            [new UsageAttempt(provider, "alias", "replacement-model", 200, true, false,
                new UsageTokens(7, 2, null, 1, null, null), 20, 120, OAuthAccountScopeKey: nextScope)]));

        using var former = new HttpRequestMessage(HttpMethod.Get, url);
        former.Headers.Authorization = new AuthenticationHeaderValue("Bearer", ApiKey);
        former.Headers.Add(CodexOAuthEndpoints.ModelUsageAccountScopeHeader, scope);
        using var formerResponse = await _client.SendAsync(former);
        Assert.Equal(HttpStatusCode.Conflict, formerResponse.StatusCode);
        var formerJson = await formerResponse.Content.ReadAsStringAsync();
        Assert.DoesNotContain("observed-upstream", formerJson, StringComparison.Ordinal);
        Assert.DoesNotContain("replacement-model", formerJson, StringComparison.Ordinal);

        using var replacement = new HttpRequestMessage(HttpMethod.Get, url);
        replacement.Headers.Authorization = new AuthenticationHeaderValue("Bearer", ApiKey);
        replacement.Headers.Add(CodexOAuthEndpoints.ModelUsageAccountScopeHeader, nextScope);
        using var replacementResponse = await _client.SendAsync(replacement);
        Assert.Equal(HttpStatusCode.OK, replacementResponse.StatusCode);
        var replacementJson = await replacementResponse.Content.ReadAsStringAsync();
        using var replacementDoc = System.Text.Json.JsonDocument.Parse(replacementJson);
        var replacementRow = Assert.Single(replacementDoc.RootElement.GetProperty("observations")
            .GetProperty("models").EnumerateArray());
        Assert.Equal("replacement-model", replacementRow.GetProperty("upstreamModelId").GetString());
        Assert.Equal(5L, replacementRow.GetProperty("uncachedInputTokens").GetInt64());
        Assert.DoesNotContain(scope, replacementJson, StringComparison.Ordinal);
        Assert.DoesNotContain(nextScope, replacementJson, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Device_start_without_local_key_returns_401()
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/admin/oauth/codex/device/start");

        using var response = await _client.SendAsync(request);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task Browser_start_without_local_key_returns_401()
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/admin/oauth/codex/browser/start");

        using var response = await _client.SendAsync(request);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task Models_without_local_key_returns_401()
    {
        using var response = await _client.GetAsync("/admin/oauth/codex/models?providerId=missing");

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task Usage_without_local_key_returns_401()
    {
        using var response = await _client.GetAsync("/admin/oauth/codex/usage?providerId=missing");

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task Quota_estimate_without_local_key_returns_401()
    {
        using var response = await _client.GetAsync("/admin/oauth/codex/quota-estimate?providerId=missing");

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task Quota_estimate_with_key_without_codex_provider_returns_safe_404()
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "/admin/oauth/codex/quota-estimate?providerId=missing");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", ApiKey);

        using var response = await _client.SendAsync(request);
        var body = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Contains("oauth_provider_missing", body, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("gpt-test", true)]
    [InlineData("gpt-6.3-astra", true)]
    [InlineData("gpt-6.3-astra", false)]
    public async Task Quota_estimate_prefers_saved_price_then_API_reference_and_uses_quota_delta(string modelId, bool customPrice)
    {
        const string providerId = "codex-provider";
        const string accountId = providerId;
        const string providerModelId = "codex-model";
        const string chatGptAccountId = "test-chatgpt-account";
        var now = DateTimeOffset.UtcNow;
        var accountScopeKey = OAuthAccountScopeKey.FromCodexIdentity(chatGptAccountId, "subject")!;
        var resetAt = now.AddHours(3);
        var weeklyResetAt = now.AddDays(6);

        await _repository.UpsertProviderAsync(new StoredProvider(
            providerId,
            "OpenAI account",
            string.Empty,
            string.Empty,
            true,
            0,
            Kind: ProviderKind.CodexOAuth));
        await _repository.UpsertProviderModelAsync(new StoredProviderModel(
            providerModelId,
            providerId,
            modelId,
            "GPT test",
            "{}",
            true,
            0,
            customPrice ? GatewayConfigurationJson.SerializePricing(new ProviderModelPricing(12m, null, null, null, "CNY")) : null));

        await new SqliteOAuthCredentialRepository(_directories).SaveAsync(
            new OAuthAccount(
                accountId,
                providerId,
                OAuthProviderKind.Codex,
                "OpenAI account",
                "account@example.test",
                "subject",
                true,
                OAuthAccountState.Ready,
                now.AddHours(1),
                null,
                null,
                null,
                null,
                null,
                System.Text.Json.JsonSerializer.Serialize(new { chatgptAccountId = chatGptAccountId })),
            new OAuthCredential(accountId, "dpapi:v1:AA==", null, null, "Bearer", now.AddHours(1), null, 1));

        var history = new SqliteCodexOAuthQuotaHistoryStore(_directories);
        await history.RecordAsync(providerId, accountId, accountScopeKey, new CodexOAuthUsageSnapshot(
            now.AddHours(-2), "limit", "plus",
            new CodexOAuthUsageWindow(10m, 300, resetAt),
            new CodexOAuthUsageWindow(5m, 10_080, weeklyResetAt), null));

        var ledger = new SqliteUsageLedger(_directories);
        await ledger.RecordAsync(new UsageRecord(
            "request-for-estimate",
            now.AddHours(-1),
            modelId,
            false,
            200,
            100,
            [new UsageAttempt(
                providerId,
                providerModelId,
                modelId,
                200,
                true,
                false,
                new UsageTokens(1_000_000, 0, 0, 0, null, 1_000_000),
                20,
                80,
                OAuthAccountScopeKey: accountScopeKey)]));
        await history.RecordAsync(providerId, accountId, accountScopeKey, new CodexOAuthUsageSnapshot(
            DateTimeOffset.UtcNow, "limit", "plus",
            new CodexOAuthUsageWindow(20m, 300, resetAt),
            new CodexOAuthUsageWindow(10m, 10_080, weeklyResetAt), null));

        using var request = new HttpRequestMessage(HttpMethod.Get, $"/admin/oauth/codex/quota-estimate?providerId={providerId}");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", ApiKey);
        using var response = await _client.SendAsync(request);
        var body = await response.Content.ReadAsStringAsync();

        Assert.True(response.StatusCode == HttpStatusCode.OK, body);
        using var document = System.Text.Json.JsonDocument.Parse(body);
        var expectedCostCny = customPrice ? 12m : 8m * CurrencyExchangeRates.UsdToCny;
        Assert.Equal(expectedCostCny * 10m, document.RootElement.GetProperty("primary").GetProperty("estimatedCycleLimitCny").GetDecimal());
        Assert.Equal(10m, document.RootElement.GetProperty("primary").GetProperty("observedPercentDelta").GetDecimal());
        Assert.Equal("api_equivalent_reference", document.RootElement.GetProperty("primary").GetProperty("referenceType").GetString());
        Assert.False(document.RootElement.GetProperty("primary").GetProperty("isLowerBound").GetBoolean());
        Assert.Equal("complete", document.RootElement.GetProperty("primary").GetProperty("quality").GetString());
        Assert.Equal("高", document.RootElement.GetProperty("primary").GetProperty("confidence").GetString());
        Assert.True(document.RootElement.GetProperty("primary").GetProperty("observedInterval").TryGetProperty("fromUtc", out _));
        Assert.Equal(expectedCostCny * 20m, document.RootElement.GetProperty("secondary").GetProperty("estimatedCycleLimitCny").GetDecimal());
        Assert.Equal(
            "available",
            document.RootElement.GetProperty("primaryStatus").GetProperty("reasonCode").GetString());
        Assert.Equal(
            "available",
            document.RootElement.GetProperty("secondaryStatus").GetProperty("reasonCode").GetString());
    }

    [Fact]
    public async Task Quota_estimate_returns_window_status_when_no_history_exists()
    {
        const string providerId = "codex-provider";
        const string accountId = providerId;
        var now = DateTimeOffset.UtcNow;

        await _repository.UpsertProviderAsync(new StoredProvider(
            providerId,
            "OpenAI account",
            string.Empty,
            string.Empty,
            true,
            0,
            Kind: ProviderKind.CodexOAuth));
        await _repository.UpsertProviderModelAsync(new StoredProviderModel(
            "codex-model",
            providerId,
            "gpt-test",
            "GPT test",
            "{}",
            true,
            0,
            GatewayConfigurationJson.SerializePricing(new ProviderModelPricing(12m, null, null, null, "CNY"))));
        await new SqliteOAuthCredentialRepository(_directories).SaveAsync(
            new OAuthAccount(
                accountId,
                providerId,
                OAuthProviderKind.Codex,
                "OpenAI account",
                "account@example.test",
                "subject",
                true,
                OAuthAccountState.Ready,
                now.AddHours(1),
                null,
                null,
                null,
                null,
                null,
                System.Text.Json.JsonSerializer.Serialize(new { chatgptAccountId = "test-chatgpt-account" })),
            new OAuthCredential(accountId, "dpapi:v1:AA==", null, null, "Bearer", now.AddHours(1), null, 1));

        using var request = new HttpRequestMessage(HttpMethod.Get, $"/admin/oauth/codex/quota-estimate?providerId={providerId}");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", ApiKey);
        using var response = await _client.SendAsync(request);
        var body = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var document = System.Text.Json.JsonDocument.Parse(body);
        Assert.Equal(0, document.RootElement.GetProperty("snapshotCount").GetInt32());
        Assert.Equal(
            "no_observations",
            document.RootElement.GetProperty("primaryStatus").GetProperty("reasonCode").GetString());
        Assert.Equal(
            "no_observations",
            document.RootElement.GetProperty("secondaryStatus").GetProperty("reasonCode").GetString());
    }

    [Fact]
    public async Task Quota_estimate_fails_closed_when_codex_identity_is_incomplete()
    {
        const string providerId = "codex-provider";
        var now = DateTimeOffset.UtcNow;
        await _repository.UpsertProviderAsync(new StoredProvider(
            providerId,
            "OpenAI account",
            string.Empty,
            string.Empty,
            true,
            0,
            Kind: ProviderKind.CodexOAuth));
        await new SqliteOAuthCredentialRepository(_directories).SaveAsync(
            new OAuthAccount(
                providerId,
                providerId,
                OAuthProviderKind.Codex,
                "OpenAI account",
                "account@example.test",
                null,
                true,
                OAuthAccountState.Ready,
                now.AddHours(1),
                null,
                null,
                null,
                null,
                null,
                "{}"),
            new OAuthCredential(providerId, "dpapi:v1:AA==", null, null, "Bearer", now.AddHours(1), null, 1));

        using var request = new HttpRequestMessage(HttpMethod.Get, $"/admin/oauth/codex/quota-estimate?providerId={providerId}");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", ApiKey);
        using var response = await _client.SendAsync(request);
        var body = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("oauth_account_identity_missing", body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Usage_with_key_without_codex_provider_returns_safe_404()
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "/admin/oauth/codex/usage?providerId=missing");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", ApiKey);

        using var response = await _client.SendAsync(request);
        var body = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Contains("oauth_provider_missing", body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Model_test_without_local_key_returns_401()
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/admin/oauth/codex/test")
        {
            Content = new StringContent("{\"providerId\":\"missing\",\"providerModelId\":\"model\",\"testKeys\":[\"Text\"]}", System.Text.Encoding.UTF8, "application/json")
        };

        using var response = await _client.SendAsync(request);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task Model_test_with_key_without_enabled_codex_provider_returns_safe_404()
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/admin/oauth/codex/test")
        {
            Content = new StringContent("{\"providerId\":\"missing\",\"providerModelId\":\"model\",\"testKeys\":[\"Text\"]}", System.Text.Encoding.UTF8, "application/json")
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", ApiKey);

        using var response = await _client.SendAsync(request);
        var body = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Contains("oauth_provider_missing", body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Models_with_key_without_enabled_codex_provider_returns_safe_404()
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "/admin/oauth/codex/models?providerId=missing");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", ApiKey);

        using var response = await _client.SendAsync(request);
        var body = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Contains("oauth_provider_missing", body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Device_start_with_key_without_enabled_codex_provider_returns_safe_404()
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/admin/oauth/codex/device/start?providerId=missing");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", ApiKey);

        using var response = await _client.SendAsync(request);
        var body = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Contains("oauth_provider_missing", body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Browser_start_with_key_without_enabled_codex_provider_returns_safe_404()
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/admin/oauth/codex/browser/start?providerId=missing");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", ApiKey);

        using var response = await _client.SendAsync(request);
        var body = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Contains("oauth_provider_missing", body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Configuration_status_requires_key_and_returns_redacted_effective_state()
    {
        using var unauthorized = await _client.GetAsync("/admin/oauth/codex/configuration");
        Assert.Equal(HttpStatusCode.Unauthorized, unauthorized.StatusCode);

        using var request = new HttpRequestMessage(HttpMethod.Get, "/admin/oauth/codex/configuration");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", ApiKey);
        using var response = await _client.SendAsync(request);
        var body = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("\"oauthClientConfigured\":true", body, StringComparison.Ordinal);
        Assert.Contains("\"identityConfigured\":true", body, StringComparison.Ordinal);
        Assert.Contains("\"responsesConfigured\":true", body, StringComparison.Ordinal);
        Assert.Contains("\"deviceCodeConfigured\":false", body, StringComparison.Ordinal);
        Assert.DoesNotContain("client_secret", body, StringComparison.OrdinalIgnoreCase);

        await _repository.SetAppSettingAsync(CodexOAuthSettingKeys.AuthorizationEndpoint, "https://auth.example/authorize");
        await _repository.SetAppSettingAsync(CodexOAuthSettingKeys.TokenEndpoint, "https://auth.example/token");
        await _repository.SetAppSettingAsync(CodexOAuthSettingKeys.ClientId, "client-id");
        await _repository.SetAppSettingAsync(CodexOAuthSettingKeys.UserInfoEndpoint, "https://auth.example/userinfo");
        await _repository.SetAppSettingAsync(CodexOAuthSettingKeys.DeviceAuthorizationEndpoint, "https://auth.example/device");
        await _repository.SetAppSettingAsync(CodexOAuthSettingKeys.ResponsesEndpoint, "https://codex.example/responses");
        await _repository.SetAppSettingAsync(CodexOAuthSettingKeys.Originator, "test-originator");
        await _repository.SetAppSettingAsync(CodexOAuthSettingKeys.UserAgent, "LLMGateway-Test/1.0");
        await _repository.SetAppSettingAsync(CodexOAuthSettingKeys.UseBuiltInDefaults, "false");
        await _app.Services.GetRequiredService<CodexOAuthRuntimeConfiguration>().ReloadAsync();

        using var configuredRequest = new HttpRequestMessage(HttpMethod.Get, "/admin/oauth/codex/configuration");
        configuredRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", ApiKey);
        using var configuredResponse = await _client.SendAsync(configuredRequest);
        var configuredBody = await configuredResponse.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.OK, configuredResponse.StatusCode);
        Assert.Contains("\"oauthClientConfigured\":true", configuredBody, StringComparison.Ordinal);
        Assert.Contains("\"deviceCodeConfigured\":true", configuredBody, StringComparison.Ordinal);
        Assert.Contains("\"identityConfigured\":true", configuredBody, StringComparison.Ordinal);
        Assert.Contains("\"responsesConfigured\":true", configuredBody, StringComparison.Ordinal);
        Assert.DoesNotContain("client-id", configuredBody, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Device_start_with_enabled_provider_but_without_device_override_returns_safe_400()
    {
        await _repository.UpsertProviderAsync(new StoredProvider(
            "codex-provider",
            "OpenAI account",
            string.Empty,
            "dpapi:v1:AA==",
            true,
            0,
            Kind: ProviderKind.CodexOAuth));

        using var request = new HttpRequestMessage(HttpMethod.Post, "/admin/oauth/codex/device/start?providerId=codex-provider");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", ApiKey);

        using var response = await _client.SendAsync(request);
        var body = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("codex_device_code_endpoint_missing", body, StringComparison.Ordinal);
        Assert.DoesNotContain("invalid.local", body, StringComparison.OrdinalIgnoreCase);
    }

}
