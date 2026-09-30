using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using LLMGateway.Core;
using LLMGateway.Infrastructure;
using LLMGateway.Infrastructure.Persistence;
using LLMGateway.Providers.Codex;
using LLMGateway.Server.OAuth;

namespace LLMGateway.Tests;

public sealed class CodexSiwcCatalogServiceTests : IDisposable
{
    private readonly string _temporaryRoot = Path.Combine(Path.GetTempPath(), "LLMGateway.Tests", Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task Model_catalog_uses_only_separate_SIWC_token_and_openai_models_endpoint()
    {
        var settings = await CreateSettingsAsync();
        var store = new CodexSiwcCatalogCredentialStore(settings, new TestTokenProtector());
        var hostId = await store.GetOrCreateHostIdAsync();
        await store.SaveAsync(CreateCatalogCredential(hostId, DateTimeOffset.UtcNow.AddHours(1)));
        var handler = new RecordingHandler((_, _) => Task.FromResult(JsonResponse(
            "{\"models\":[{\"slug\":\"gpt-6.1-sol\",\"display_name\":\"GPT-6.1 Sol\",\"visibility\":\"list\"}]}")));
        var service = CreateService(store, settings, new HttpClient(handler), CreateAccount("subject-1"));

        var models = await service.GetModelsAsync("codex-provider");

        Assert.Equal("gpt-6.1-sol", Assert.Single(models).Id);
        Assert.Equal("https://api.openai.com/v1/models", handler.Requests.Single().Uri!.AbsoluteUri);
        Assert.Equal("Bearer catalog-access", handler.Requests.Single().Authorization);
        Assert.DoesNotContain("legacy-inference-token", handler.Requests.Single().Authorization);
    }

    [Fact]
    public async Task Model_catalog_refuses_a_different_OpenAI_account_before_network_call()
    {
        var settings = await CreateSettingsAsync();
        var store = new CodexSiwcCatalogCredentialStore(settings, new TestTokenProtector());
        var hostId = await store.GetOrCreateHostIdAsync();
        await store.SaveAsync(CreateCatalogCredential(hostId, DateTimeOffset.UtcNow.AddHours(1)));
        var handler = new RecordingHandler((_, _) => throw new InvalidOperationException("No network call is expected."));
        var service = CreateService(store, settings, new HttpClient(handler), CreateAccount("other-subject"));

        var exception = await Assert.ThrowsAsync<OAuthTokenException>(() => service.GetModelsAsync("codex-provider"));

        Assert.Equal("codex_siwc_account_mismatch", exception.Code);
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task Expired_catalog_token_refreshes_without_scope_and_persists_rotated_credentials()
    {
        var settings = await CreateSettingsAsync();
        var store = new CodexSiwcCatalogCredentialStore(settings, new TestTokenProtector());
        var hostId = await store.GetOrCreateHostIdAsync();
        await store.SaveAsync(CreateCatalogCredential(hostId, DateTimeOffset.UtcNow.AddMinutes(-1)));
        var handler = new RecordingHandler((request, _) =>
        {
            if (request.Method == HttpMethod.Post)
            {
                return Task.FromResult(JsonResponse(
                    "{\"access_token\":\"rotated-access\",\"refresh_token\":\"rotated-refresh\",\"token_type\":\"Bearer\",\"expires_in\":3600}"));
            }
            return Task.FromResult(JsonResponse("{\"models\":[]}"));
        });
        var service = CreateService(store, settings, new HttpClient(handler), CreateAccount("subject-1"));

        var models = await service.GetModelsAsync("codex-provider");

        Assert.Empty(models);
        var refreshRequest = Assert.Single(handler.Requests, static request => request.Method == HttpMethod.Post);
        Assert.Equal("https://auth.openai.com/api/accounts/oauth/token", refreshRequest.Uri!.AbsoluteUri);
        Assert.Contains("refresh_token=catalog-refresh", refreshRequest.Body, StringComparison.Ordinal);
        Assert.DoesNotContain("scope=", refreshRequest.Body, StringComparison.OrdinalIgnoreCase);
        var catalogRequest = Assert.Single(handler.Requests, static request => request.Method == HttpMethod.Get);
        Assert.Equal("Bearer rotated-access", catalogRequest.Authorization);
        var saved = await store.ReadAsync();
        Assert.Equal("rotated-refresh", saved!.RefreshToken);
        Assert.Equal(CodexSiwcCatalogClient.RequestedScope, saved.Scope);
    }

    [Fact]
    public async Task Catalog_credentials_are_protected_in_settings_and_redacted_in_string_representation()
    {
        var settings = await CreateSettingsAsync();
        var store = new CodexSiwcCatalogCredentialStore(settings, new TestTokenProtector());
        var hostId = await store.GetOrCreateHostIdAsync();
        var credential = CreateCatalogCredential(hostId, DateTimeOffset.UtcNow.AddHours(1));

        await store.SaveAsync(credential);

        var persisted = await settings.GetAppSettingAsync("Codex.SIWC.ModelCatalogCredential");
        Assert.DoesNotContain(credential.AccessToken, persisted, StringComparison.Ordinal);
        Assert.DoesNotContain(credential.RefreshToken!, persisted, StringComparison.Ordinal);
        Assert.Equal("[REDACTED OPENAI MODEL-CATALOG CREDENTIAL]", credential.ToString());
        Assert.Equal(credential.AccessToken, (await store.ReadAsync())!.AccessToken);
    }

    [Fact]
    public async Task Browser_authorization_validates_callback_and_signed_identity_then_saves_only_catalog_grant()
    {
        var fixture = await CreateLoginFixtureAsync("subject-1");
        using var signingKey = fixture.SigningKey;
        await using var session = await fixture.Service.StartBrowserLoginAsync(
            new Provider("codex-provider", "GPT OAuth", string.Empty, ProviderKind.CodexOAuth, true),
            TimeSpan.FromMinutes(5));

        var account = await session.Completion;
        var credential = await fixture.Store.ReadAsync();

        Assert.Equal("codex-provider", account.Id);
        Assert.Equal("issued-client-id", credential!.ClientId);
        Assert.Equal("subject-1", credential.SubjectId);
        Assert.Equal("catalog-access", credential.AccessToken);
        Assert.Equal(CodexSiwcCatalogClient.RequestedScope, credential.Scope);
        Assert.Equal(0, fixture.AccountRepository.SaveCalls);
        Assert.Equal("dynamic_agent_client", ReadQuery(fixture.Browser.AuthorizationUri!, "client_id"));
        Assert.Equal("http://127.0.0.1:1455/auth/callback", ReadQuery(fixture.Browser.AuthorizationUri!, "redirect_uri"));
        Assert.Equal("S256", ReadQuery(fixture.Browser.AuthorizationUri!, "code_challenge_method"));
        Assert.Equal("LLM Gateway", ReadQuery(fixture.Browser.AuthorizationUri!, "agent_name_hint"));
    }

    [Fact]
    public async Task Browser_authorization_does_not_save_grant_for_a_different_identity()
    {
        var fixture = await CreateLoginFixtureAsync("some-other-subject");
        using var signingKey = fixture.SigningKey;
        await using var session = await fixture.Service.StartBrowserLoginAsync(
            new Provider("codex-provider", "GPT OAuth", string.Empty, ProviderKind.CodexOAuth, true),
            TimeSpan.FromMinutes(5));

        var exception = await Assert.ThrowsAsync<OAuthTokenException>(() => session.Completion);

        Assert.Equal("codex_siwc_account_mismatch", exception.Code);
        Assert.Null(await fixture.Store.ReadAsync());
        Assert.Equal(0, fixture.AccountRepository.SaveCalls);
    }

    [Fact]
    public async Task Browser_authorization_validates_state_before_processing_oauth_error()
    {
        var fixture = await CreateLoginFixtureAsync(
            "subject-1",
            callbackStateOverride: "attacker-state",
            callbackError: "access_denied");
        using var signingKey = fixture.SigningKey;
        await using var session = await fixture.Service.StartBrowserLoginAsync(
            new Provider("codex-provider", "GPT OAuth", string.Empty, ProviderKind.CodexOAuth, true),
            TimeSpan.FromMinutes(5));

        var exception = await Assert.ThrowsAsync<OAuthTokenException>(() => session.Completion);

        Assert.Equal("codex_siwc_state_invalid", exception.Code);
        Assert.Null(await fixture.Store.ReadAsync());
        Assert.Empty(fixture.HttpRequests);
        Assert.Equal(0, fixture.AccountRepository.SaveCalls);
    }

    private async Task<SqliteGatewayConfigurationRepository> CreateSettingsAsync()
    {
        var repository = new SqliteGatewayConfigurationRepository(new LocalAppDataDirectoryProvider("GatewayData", _temporaryRoot));
        await repository.InitializeAsync();
        return repository;
    }

    private static CodexSiwcCatalogService CreateService(
        CodexSiwcCatalogCredentialStore store,
        IStoredGatewayConfigurationRepository settings,
        HttpClient httpClient,
        OAuthAccount account)
        => new(
            new CodexSiwcCatalogClient(httpClient),
            store,
            new FakeAccountRepository(account),
            new NoopBrowser());

    private async Task<LoginFixture> CreateLoginFixtureAsync(
        string tokenSubject,
        string? callbackStateOverride = null,
        string? callbackError = null)
    {
        var settings = await CreateSettingsAsync();
        var store = new CodexSiwcCatalogCredentialStore(settings, new TestTokenProtector());
        var accountRepository = new FakeAccountRepository(CreateAccount("subject-1"));
        var browser = new FakeBrowser();
        var rsa = RSA.Create(2048);
        var publicKey = rsa.ExportParameters(false);
        var handler = new RecordingHandler((request, _) =>
        {
            if (request.Method == HttpMethod.Post && request.RequestUri?.AbsoluteUri == CodexSiwcCatalogClient.TokenEndpoint)
            {
                var nonce = ReadQuery(browser.AuthorizationUri!, "nonce");
                var idToken = CreateIdToken(rsa, tokenSubject, nonce, "issued-client-id");
                return Task.FromResult(JsonResponse(JsonSerializer.Serialize(new
                {
                    access_token = "catalog-access",
                    refresh_token = "catalog-refresh",
                    id_token = idToken,
                    token_type = "Bearer",
                    expires_in = 3600,
                    scope = CodexSiwcCatalogClient.RequestedScope
                })));
            }
            if (request.Method == HttpMethod.Get && request.RequestUri?.AbsoluteUri == CodexSiwcCatalogClient.DefaultJwksEndpoint)
            {
                var jwks = JsonSerializer.Serialize(new
                {
                    keys = new[]
                    {
                        new
                        {
                            kid = "test-key",
                            kty = "RSA",
                            alg = "RS256",
                            use = "sig",
                            n = Base64Url(publicKey.Modulus!),
                            e = Base64Url(publicKey.Exponent!)
                        }
                    }
                });
                return Task.FromResult(JsonResponse(jwks));
            }
            throw new InvalidOperationException("Unexpected SIWC HTTP request.");
        });
        var service = new CodexSiwcCatalogService(
            new CodexSiwcCatalogClient(new HttpClient(handler)),
            store,
            accountRepository,
            browser,
            callbackListenerFactory: transactionId => new FakeCallbackListener(
                new Uri("http://127.0.0.1:1455/auth/callback"),
                () => new OAuthCallback(
                    transactionId,
                    callbackError is null ? "single-use-code" : null,
                    callbackStateOverride ?? ReadQuery(browser.AuthorizationUri!, "state"),
                    callbackError,
                    null,
                    "issued-client-id")));
        return new LoginFixture(service, store, accountRepository, browser, rsa, handler.Requests);
    }

    private static string CreateIdToken(RSA rsa, string subject, string nonce, string audience)
    {
        var header = Base64Url(Encoding.UTF8.GetBytes("{\"alg\":\"RS256\",\"kid\":\"test-key\"}"));
        var payloadJson = JsonSerializer.Serialize(new Dictionary<string, object>
        {
            ["iss"] = "https://auth.openai.com",
            ["aud"] = audience,
            ["sub"] = subject,
            ["nonce"] = nonce,
            ["email"] = "user@example.com",
            ["name"] = "OpenAI Test",
            ["iat"] = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
            ["exp"] = DateTimeOffset.UtcNow.AddMinutes(10).ToUnixTimeSeconds()
        });
        var payload = Base64Url(Encoding.UTF8.GetBytes(payloadJson));
        var signedData = Encoding.ASCII.GetBytes(header + "." + payload);
        var signature = rsa.SignData(signedData, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        return header + "." + payload + "." + Base64Url(signature);
    }

    private static string ReadQuery(Uri uri, string key)
    {
        foreach (var pair in uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var parts = pair.Split('=', 2);
            if (Uri.UnescapeDataString(parts[0]) == key)
            {
                return parts.Length > 1 ? Uri.UnescapeDataString(parts[1]) : string.Empty;
            }
        }
        return string.Empty;
    }

    private static string Base64Url(byte[] value)
        => Convert.ToBase64String(value).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static OAuthAccount CreateAccount(string subject)
        => new(
            "codex-provider",
            "codex-provider",
            OAuthProviderKind.Codex,
            "OpenAI",
            "user@example.com",
            subject,
            true,
            OAuthAccountState.Ready,
            DateTimeOffset.UtcNow.AddHours(1),
            null,
            DateTimeOffset.UtcNow,
            null,
            null,
            null,
            "{}");

    private static CodexSiwcCatalogCredential CreateCatalogCredential(string hostId, DateTimeOffset expiresAt)
        => new(
            "issued-client-id",
            hostId,
            "subject-1",
            "user@example.com",
            "OpenAI",
            "catalog-access",
            "catalog-refresh",
            "catalog-id-token",
            expiresAt,
            CodexSiwcCatalogClient.RequestedScope,
            1);

    private static HttpResponseMessage JsonResponse(string body)
        => new(HttpStatusCode.OK) { Content = new StringContent(body) };

    public void Dispose()
    {
        try { Directory.Delete(_temporaryRoot, recursive: true); }
        catch { /* Cleanup must not mask test results. */ }
    }

    private sealed class TestTokenProtector : IOAuthTokenProtector
    {
        public string Protect(string secret) => "protected:" + Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(secret));
        public string Unprotect(string protectedSecret)
            => protectedSecret.StartsWith("protected:", StringComparison.Ordinal)
                ? System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(protectedSecret[10..]))
                : throw new FormatException("Unexpected test token format.");
    }

    private sealed class FakeAccountRepository(OAuthAccount account) : IOAuthCredentialRepository
    {
        public int SaveCalls { get; private set; }
        public Task<OAuthAccount?> FindAccountAsync(string accountId, CancellationToken cancellationToken = default)
            => Task.FromResult<OAuthAccount?>(string.Equals(accountId, account.Id, StringComparison.OrdinalIgnoreCase) ? account : null);
        public Task<OAuthCredential?> GetCredentialAsync(string accountId, CancellationToken cancellationToken = default)
            => Task.FromResult<OAuthCredential?>(null);
        public Task SaveAsync(OAuthAccount value, OAuthCredential credential, CancellationToken cancellationToken = default)
        {
            SaveCalls++;
            return Task.CompletedTask;
        }
        public Task UpdateCredentialAsync(OAuthCredential credential, long expectedRevision, CancellationToken cancellationToken = default)
            => Task.CompletedTask;
        public Task UpdateAccountStateAsync(string accountId, OAuthAccountState state, string? errorCode = null, DateTimeOffset? cooldownUntilUtc = null, CancellationToken cancellationToken = default)
            => Task.CompletedTask;
        public Task DeleteAsync(string accountId, CancellationToken cancellationToken = default)
            => Task.CompletedTask;
    }

    private sealed class NoopBrowser : IOAuthBrowserLauncher
    {
        public Task OpenAsync(Uri authorizationUri, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed class FakeBrowser : IOAuthBrowserLauncher
    {
        public Uri? AuthorizationUri { get; private set; }
        public Task OpenAsync(Uri authorizationUri, CancellationToken cancellationToken = default)
        {
            AuthorizationUri = authorizationUri;
            return Task.CompletedTask;
        }
    }

    private sealed class FakeCallbackListener(
        Uri redirectUri,
        Func<OAuthCallback> callbackFactory) : IOAuthCallbackListener
    {
        public Uri RedirectUri { get; } = redirectUri;
        public bool WasDisposed { get; private set; }
        public Task<OAuthCallback> WaitAsync(TimeSpan timeout, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(callbackFactory());
        }
        public ValueTask DisposeAsync()
        {
            WasDisposed = true;
            return ValueTask.CompletedTask;
        }
    }

    private sealed record LoginFixture(
        CodexSiwcCatalogService Service,
        CodexSiwcCatalogCredentialStore Store,
        FakeAccountRepository AccountRepository,
        FakeBrowser Browser,
        RSA SigningKey,
        List<RequestSnapshot> HttpRequests);

    private sealed class RecordingHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> responder) : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> _responder = responder;
        public List<RequestSnapshot> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content is null ? string.Empty : await request.Content.ReadAsStringAsync(cancellationToken);
            Requests.Add(new RequestSnapshot(
                request.Method,
                request.RequestUri,
                request.Headers.Authorization?.ToString(),
                body));
            return await _responder(request, cancellationToken);
        }
    }

    private sealed record RequestSnapshot(HttpMethod Method, Uri? Uri, string? Authorization, string Body);
}
