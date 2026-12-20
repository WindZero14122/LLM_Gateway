using System.Net;
using System.Text;
using LLMGateway.Core;
using LLMGateway.Core.OAuth;
using LLMGateway.Infrastructure;
using LLMGateway.Infrastructure.Persistence;
using LLMGateway.Providers.Codex;
using LLMGateway.Server.OAuth;

namespace LLMGateway.Tests;

public sealed class CodexAccountModelCatalogServiceTests : IDisposable
{
    private readonly string _temporaryRoot = Path.Combine(Path.GetTempPath(), "LLMGateway.Tests", Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task Missing_SIWC_grant_falls_back_only_to_legacy_backend_with_legacy_token()
    {
        using var fixture = await CreateFixtureAsync();
        var legacyHandler = new RecordingHandler((_, _) => Task.FromResult(JsonResponse(
            "{\"data\":[{\"id\":\"gpt-6.1-sol\",\"name\":\"GPT-6.1 Sol\",\"visibility\":\"list\"}]}")));
        var service = fixture.CreateService(legacyHandler);

        var (models, scope) = await service.GetModelsAndScopeAsync("codex-provider", CancellationToken.None, null);
        var model = Assert.Single(models);
        Assert.Equal(OAuthAccountScopeKey.FromCodexIdentity("chatgpt-account", "subject-1"), scope);

        Assert.Equal("gpt-6.1-sol", model.Id);
        Assert.Equal("GPT-6.1 Sol", model.DisplayName);
        Assert.Equal("codex-provider", fixture.Coordinator.AccountId);
        var request = Assert.Single(legacyHandler.Requests);
        Assert.Equal("https", request.Uri!.Scheme);
        Assert.Equal("chatgpt.com", request.Uri.Host);
        Assert.Equal("/backend-api/codex/models", request.Uri.AbsolutePath);
        Assert.Contains("client_version=" + CodexOAuthDefaults.ModelsClientVersion, request.Uri.Query, StringComparison.Ordinal);
        Assert.Equal("Bearer legacy-access", request.Authorization);
        Assert.Contains(CodexOAuthDefaults.ModelsClientVersion, request.Headers["Version"]);
        Assert.Contains("codex_cli_rs/" + CodexOAuthDefaults.ModelsClientVersion, request.Headers["User-Agent"]);
        Assert.Contains("chatgpt-account", request.Headers["ChatGPT-Account-Id"]);
        Assert.DoesNotContain(legacyHandler.Requests, item => item.Uri!.Host == "api.openai.com");
    }

    [Fact]
    public async Task SIWC_success_does_not_acquire_or_send_legacy_token()
    {
        using var fixture = await CreateFixtureAsync();
        var hostId = await fixture.Store.GetOrCreateHostIdAsync();
        await fixture.Store.SaveAsync(CatalogCredential(hostId, "subject-1"));
        fixture.SiwcHandler.Responder = (_, _) => Task.FromResult(JsonResponse(
            "{\"models\":[{\"slug\":\"siwc-model\",\"display_name\":\"SIWC Model\",\"visibility\":\"list\"}]}"));
        var legacyHandler = new RecordingHandler((_, _) => throw new InvalidOperationException("Legacy catalog must not be called."));
        var service = fixture.CreateService(legacyHandler);

        var (models, scope) = await service.GetModelsAndScopeAsync("codex-provider", CancellationToken.None, null);
        var model = Assert.Single(models);
        Assert.Equal(OAuthAccountScopeKey.FromCodexIdentity("chatgpt-account", "subject-1"), scope);

        Assert.Equal("siwc-model", model.Id);
        Assert.Equal(0, fixture.Coordinator.AcquireCalls);
        Assert.Empty(legacyHandler.Requests);
        Assert.Equal("https://api.openai.com/v1/models", Assert.Single(fixture.SiwcHandler.Requests).Uri!.AbsoluteUri);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Import_respects_account_visibility_and_retires_only_non_Luna_56_models(bool useSiwc)
    {
        const string catalog = """
            {"models":[
              {"slug":"gpt-5.6","visibility":"list"},
              {"slug":"GPT-5.6-SOL","visibility":"list"},
              {"slug":"gpt-5.6-astra","visibility":"list"},
              {"slug":"gpt-5.6-terra","visibility":"list"},
              {"slug":"gpt-5.6-luna","visibility":"list"},
              {"slug":"gpt-6.3-astra","display_name":"GPT-6.3-Astra","visibility":"list"},
              {"slug":"hidden","visibility":"hide","supported_in_api":true},
              {"slug":"unsupported","visibility":"list","supported_in_api":false},
              {"slug":"other","visibility":"list"}
            ]}
            """;
        using var fixture = await CreateFixtureAsync();
        if (useSiwc)
        {
            var hostId = await fixture.Store.GetOrCreateHostIdAsync();
            await fixture.Store.SaveAsync(CatalogCredential(hostId, "subject-1"));
            fixture.SiwcHandler.Responder = (_, _) => Task.FromResult(JsonResponse(catalog));
        }

        using var legacyHandler = new RecordingHandler((_, _) => Task.FromResult(JsonResponse(catalog)));
        var models = await fixture.CreateService(legacyHandler).GetModelsAsync("codex-provider");

        Assert.Equal(new[] { "gpt-5.6-luna", "gpt-6.3-astra", "other" }, models.Select(model => model.Id));
        Assert.Equal("GPT-6.3-Astra", models[1].DisplayName);
        Assert.Equal(useSiwc ? 0 : 1, legacyHandler.Requests.Count);
        Assert.Equal(useSiwc ? 1 : 0, fixture.SiwcHandler.Requests.Count);
    }

    [Fact]
    public async Task SIWC_account_mismatch_does_not_fall_back()
    {
        using var fixture = await CreateFixtureAsync();
        var hostId = await fixture.Store.GetOrCreateHostIdAsync();
        await fixture.Store.SaveAsync(CatalogCredential(hostId, "different-subject"));
        var legacyHandler = new RecordingHandler((_, _) => throw new InvalidOperationException("Mismatch must not fall back."));

        var exception = await Assert.ThrowsAsync<OAuthTokenException>(() => fixture.CreateService(legacyHandler).GetModelsAsync("codex-provider"));

        Assert.Equal("codex_siwc_account_mismatch", exception.Code);
        Assert.Equal(0, fixture.Coordinator.AcquireCalls);
        Assert.Empty(legacyHandler.Requests);
    }

    [Fact]
    public async Task SIWC_forbidden_does_not_fall_back_to_legacy_catalog()
    {
        using var fixture = await CreateFixtureAsync();
        var hostId = await fixture.Store.GetOrCreateHostIdAsync();
        await fixture.Store.SaveAsync(CatalogCredential(hostId, "subject-1"));
        fixture.SiwcHandler.Responder = (_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.Forbidden));
        var legacyHandler = new RecordingHandler((_, _) => throw new InvalidOperationException("SIWC permission failure must not fall back."));

        var exception = await Assert.ThrowsAsync<OAuthTokenException>(() => fixture.CreateService(legacyHandler).GetModelsAsync("codex-provider"));

        Assert.Equal("codex_siwc_permission_missing", exception.Code);
        Assert.Equal(0, fixture.Coordinator.AcquireCalls);
        Assert.Empty(legacyHandler.Requests);
    }

    [Fact]
    public async Task Invalid_SIWC_credential_does_not_fall_back()
    {
        using var fixture = await CreateFixtureAsync();
        await fixture.Settings.SetAppSettingAsync("Codex.SIWC.ModelCatalogCredential", "not-json");
        var legacyHandler = new RecordingHandler((_, _) => throw new InvalidOperationException("Invalid SIWC credential must not fall back."));

        var exception = await Assert.ThrowsAsync<OAuthTokenException>(() => fixture.CreateService(legacyHandler).GetModelsAsync("codex-provider"));

        Assert.Equal("codex_siwc_catalog_credential_invalid", exception.Code);
        Assert.Equal(0, fixture.Coordinator.AcquireCalls);
        Assert.Empty(legacyHandler.Requests);
    }

    [Fact]
    public async Task Cancellation_is_passed_to_legacy_catalog_request()
    {
        using var fixture = await CreateFixtureAsync();
        var requestReceived = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var legacyHandler = new RecordingHandler(async (_, cancellationToken) =>
        {
            requestReceived.TrySetResult(true);
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return JsonResponse("{}");
        });
        using var cancellation = new CancellationTokenSource();
        var requestTask = fixture.CreateService(legacyHandler).GetModelsAsync("codex-provider", cancellation.Token);

        await requestReceived.Task.WaitAsync(TimeSpan.FromSeconds(5));
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => requestTask.WaitAsync(TimeSpan.FromSeconds(5)));

        Assert.True(Assert.Single(legacyHandler.Requests).CancellationTokenCanCancel);
    }

    [Fact]
    public async Task Legacy_upstream_failure_is_reported_without_retrying_public_catalog()
    {
        using var fixture = await CreateFixtureAsync();
        var legacyHandler = new RecordingHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadGateway)));

        var exception = await Assert.ThrowsAsync<OAuthTokenException>(() => fixture.CreateService(legacyHandler).GetModelsAsync("codex-provider"));

        Assert.Equal("codex_models_http_502", exception.Code);
        Assert.Single(legacyHandler.Requests);
        Assert.All(legacyHandler.Requests, request => Assert.Equal("chatgpt.com", request.Uri!.Host));
    }

    private async Task<Fixture> CreateFixtureAsync()
    {
        var settings = new SqliteGatewayConfigurationRepository(new LocalAppDataDirectoryProvider("GatewayData", _temporaryRoot));
        await settings.InitializeAsync();
        var store = new CodexSiwcCatalogCredentialStore(settings, new TestTokenProtector());
        var siwcHandler = new RecordingHandler((_, _) => throw new InvalidOperationException("No SIWC grant means no SIWC network request."));
        var account = new OAuthAccount(
            "codex-provider", "codex-provider", OAuthProviderKind.Codex, "OpenAI", "user@example.com", "subject-1", true,
            OAuthAccountState.Ready, DateTimeOffset.UtcNow.AddHours(1), null, null, null, null, null,
            """{"chatgptAccountId":"chatgpt-account"}""");
        var catalog = new CodexSiwcCatalogService(
            new CodexSiwcCatalogClient(new HttpClient(siwcHandler)),
            store,
            new FakeAccountRepository(account),
            new NoopBrowser());
        return new Fixture(settings, store, siwcHandler, catalog, new FakeTokenCoordinator());
    }

    private static CodexSiwcCatalogCredential CatalogCredential(string hostId, string subject)
        => new("issued-client-id", hostId, subject, "user@example.com", "OpenAI", "siwc-access", "siwc-refresh", "id-token",
            DateTimeOffset.UtcNow.AddHours(1), CodexSiwcCatalogClient.RequestedScope, 1);

    private static HttpResponseMessage JsonResponse(string body)
        => new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    public void Dispose()
    {
        try { Directory.Delete(_temporaryRoot, recursive: true); }
        catch { /* Cleanup must not mask test results. */ }
    }

    private sealed class Fixture(
        SqliteGatewayConfigurationRepository settings,
        CodexSiwcCatalogCredentialStore store,
        RecordingHandler siwcHandler,
        CodexSiwcCatalogService siwcCatalog,
        FakeTokenCoordinator coordinator) : IDisposable
    {
        public SqliteGatewayConfigurationRepository Settings { get; } = settings;
        public CodexSiwcCatalogCredentialStore Store { get; } = store;
        public RecordingHandler SiwcHandler { get; } = siwcHandler;
        public FakeTokenCoordinator Coordinator { get; } = coordinator;

        public CodexAccountModelCatalogService CreateService(RecordingHandler legacyHandler)
        {
            var options = CodexOAuthOptions.Create(CodexOAuthDefaults.AuthorizationEndpoint, CodexOAuthDefaults.TokenEndpoint, CodexOAuthDefaults.ClientId);
            var client = new CodexOAuthClient(new HttpClient(legacyHandler), new FixedCodexConfigurationAccessor(options));
            return new CodexAccountModelCatalogService(siwcCatalog, Coordinator, client);
        }

        public void Dispose()
        {
            SiwcHandler.Dispose();
        }
    }

    private sealed class FakeTokenCoordinator : IOAuthTokenCoordinator
    {
        public int AcquireCalls { get; private set; }
        public string? AccountId { get; private set; }

        public Task<OAuthAccessTokenLease> AcquireAsync(string accountId, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            AcquireCalls++;
            AccountId = accountId;
            return Task.FromResult(new OAuthAccessTokenLease(
                accountId,
                "legacy-access",
                DateTimeOffset.UtcNow.AddHours(1),
                "chatgpt-account",
                new Dictionary<string, string> { ["chatgptAccountId"] = "chatgpt-account" }, AccountSubjectId: "subject-1"));
        }

        public Task InvalidateAsync(string accountId, OAuthInvalidationReason reason, CancellationToken cancellationToken = default)
            => Task.CompletedTask;
    }

    private sealed class FakeAccountRepository(OAuthAccount account) : IOAuthCredentialRepository
    {
        public Task<OAuthAccount?> FindAccountAsync(string accountId, CancellationToken cancellationToken = default)
            => Task.FromResult<OAuthAccount?>(accountId == account.Id ? account : null);
        public Task<OAuthCredential?> GetCredentialAsync(string accountId, CancellationToken cancellationToken = default) => Task.FromResult<OAuthCredential?>(null);
        public Task SaveAsync(OAuthAccount value, OAuthCredential credential, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task UpdateCredentialAsync(OAuthCredential credential, long expectedRevision, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task UpdateAccountStateAsync(string accountId, OAuthAccountState state, string? errorCode = null, DateTimeOffset? cooldownUntilUtc = null, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task DeleteAsync(string accountId, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed class TestTokenProtector : IOAuthTokenProtector
    {
        public string Protect(string secret) => secret;
        public string Unprotect(string protectedSecret) => protectedSecret;
    }

    private sealed class NoopBrowser : IOAuthBrowserLauncher
    {
        public Task OpenAsync(Uri authorizationUri, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed class RecordingHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> responder) : HttpMessageHandler
    {
        public Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> Responder { get; set; } = responder;
        public List<RequestSnapshot> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(new RequestSnapshot(
                request.RequestUri,
                request.Headers.Authorization?.ToString(),
                request.Headers.ToDictionary(header => header.Key, header => string.Join(",", header.Value), StringComparer.OrdinalIgnoreCase),
                cancellationToken.CanBeCanceled));
            return await Responder(request, cancellationToken);
        }
    }

    private sealed record RequestSnapshot(Uri? Uri, string? Authorization, IReadOnlyDictionary<string, string> Headers, bool CancellationTokenCanCancel);
}
