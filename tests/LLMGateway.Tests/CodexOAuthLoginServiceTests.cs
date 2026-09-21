using System.Net;
using System.Net.Http.Json;
using LLMGateway.Core;
using LLMGateway.Providers.Codex;
using LLMGateway.Providers.OAuth;
using LLMGateway.Server.OAuth;

namespace LLMGateway.Tests;

public sealed class CodexOAuthLoginServiceTests
{
    [Fact]
    public async Task Login_exchanges_tokens_and_persists_only_protected_material()
    {
        var repository = new FakeRepository();
        var protector = new FakeProtector();
        var browser = new CapturingBrowser();
        var listener = new FakeListener(browser);
        var handler = new Handler(request => request.RequestUri!.AbsolutePath.EndsWith("/userinfo", StringComparison.Ordinal)
            ? new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(new { sub = "subject", email = "user@example.test", name = "Codex User" }) }
            : new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(new { access_token = "access-secret", refresh_token = "refresh-secret", expires_in = 3600 }) });
        var options = CodexOAuthOptions.Create(new Uri("https://auth.example/authorize"), new Uri("https://auth.example/token"), "client", userInfoEndpoint: new Uri("https://auth.example/userinfo"));
        var provider = new CodexOAuthProvider(new CodexOAuthClient(new HttpClient(handler), options), listener.Store);
        var service = new CodexOAuthLoginService(provider, repository, protector, listener, browser);
        var configuredProvider = new Provider("codex", "Codex", "https://codex.example", ProviderKind.CodexOAuth);

        var account = await service.LoginAsync(configuredProvider, TimeSpan.FromSeconds(5));

        Assert.Equal("codex", account.Id);
        Assert.Equal("subject", account.SubjectId);
        Assert.Equal("protected:access-secret", repository.Credential!.ProtectedAccessToken);
        Assert.Equal("protected:refresh-secret", repository.Credential.ProtectedRefreshToken);
        Assert.DoesNotContain("secret", account.MetadataJson, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(1, browser.OpenCount);
    }

    [Fact]
    public async Task Login_rejects_api_key_provider_before_opening_browser()
    {
        var browser = new CapturingBrowser();
        var listener = new FakeListener(browser);
        var options = CodexOAuthOptions.Create(new Uri("https://auth.example/authorize"), new Uri("https://auth.example/token"), "client");
        var provider = new CodexOAuthProvider(new CodexOAuthClient(new HttpClient(new Handler(_ => new HttpResponseMessage(HttpStatusCode.OK))), options), listener.Store);
        var service = new CodexOAuthLoginService(provider, new FakeRepository(), new FakeProtector(), listener, browser);

        await Assert.ThrowsAsync<InvalidOperationException>(() => service.LoginAsync(new Provider("p", "P", "https://example.test"), TimeSpan.FromSeconds(5)));
        Assert.Equal(0, browser.OpenCount);
    }

    [Fact]
    public async Task Start_browser_login_returns_pkce_authorization_instructions_and_completes()
    {
        var repository = new FakeRepository();
        var protector = new FakeProtector();
        var browser = new CapturingBrowser();
        var listener = new FakeListener(browser);
        var handler = new Handler(request => request.RequestUri!.AbsolutePath.EndsWith("/userinfo", StringComparison.Ordinal)
            ? new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(new { sub = "subject", email = "user@example.test", name = "Codex User" }) }
            : new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(new { access_token = "access-secret", refresh_token = "refresh-secret", expires_in = 3600 }) });
        var options = CodexOAuthOptions.Create(new Uri("https://auth.example/authorize"), new Uri("https://auth.example/token"), "client", userInfoEndpoint: new Uri("https://auth.example/userinfo"));
        var provider = new CodexOAuthProvider(new CodexOAuthClient(new HttpClient(handler), options), listener.Store);
        var service = new CodexOAuthLoginService(provider, repository, protector, listener, browser);
        var configuredProvider = new Provider("codex", "Codex", "https://codex.example", ProviderKind.CodexOAuth);

        await using var session = await service.StartBrowserLoginAsync(configuredProvider, TimeSpan.FromSeconds(5));
        var account = await session.Completion;

        Assert.False(string.IsNullOrWhiteSpace(session.Instructions.TransactionId));
        Assert.Equal(new Uri("https://auth.example/authorize"), new Uri(session.Instructions.AuthorizationUri.GetLeftPart(UriPartial.Path)));
        Assert.Equal(listener.RedirectUri, session.Instructions.RedirectUri);
        Assert.Equal("subject", account.SubjectId);
        Assert.Equal("{\"authMethod\":\"browser_pkce\"}", account.MetadataJson);
    }

    [Fact]
    public async Task Device_code_login_opens_verification_uri_and_persists_account()
    {
        var repository = new FakeRepository();
        var protector = new FakeProtector();
        var browser = new CapturingBrowser();
        var listener = new FakeListener(browser);
        var handler = new Handler(request =>
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/device", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = JsonContent.Create(new
                    {
                        device_code = "device-secret",
                        user_code = "ABCD-1234",
                        verification_uri = "https://auth.example/device",
                        expires_in = 30,
                        interval = 0
                    })
                };
            }

            if (request.RequestUri.AbsolutePath.EndsWith("/userinfo", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = JsonContent.Create(new { sub = "subject", email = "user@example.test", name = "Codex User" })
                };
            }

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(new { access_token = "access-secret", refresh_token = "refresh-secret", expires_in = 3600 })
            };
        });
        var options = CodexOAuthOptions.Create(
            new Uri("https://auth.example/authorize"),
            new Uri("https://auth.example/token"),
            "client",
            userInfoEndpoint: new Uri("https://auth.example/userinfo"),
            deviceAuthorizationEndpoint: new Uri("https://auth.example/device"));
        var provider = new CodexOAuthProvider(new CodexOAuthClient(new HttpClient(handler), options), listener.Store);
        var service = new CodexOAuthLoginService(provider, repository, protector, listener, browser);
        OAuthDeviceCodeLoginInstructions? instructions = null;
        var configuredProvider = new Provider("codex", "Codex", "https://codex.example", ProviderKind.CodexOAuth);

        var account = await service.LoginWithDeviceCodeAsync(
            configuredProvider,
            TimeSpan.FromSeconds(5),
            value => instructions = value);

        Assert.Equal("ABCD-1234", instructions!.UserCode);
        Assert.Equal(new Uri("https://auth.example/device"), browser.Uri);
        Assert.Equal("subject", account.SubjectId);
        Assert.Equal("protected:access-secret", repository.Credential!.ProtectedAccessToken);
        Assert.Equal("{\"authMethod\":\"device_code\"}", account.MetadataJson);
    }

    private sealed class FakeRepository : IOAuthCredentialRepository
    {
        public OAuthAccount? Account { get; private set; }
        public OAuthCredential? Credential { get; private set; }
        public Task<OAuthAccount?> FindAccountAsync(string accountId, CancellationToken cancellationToken = default) => Task.FromResult(Account);
        public Task<OAuthCredential?> GetCredentialAsync(string accountId, CancellationToken cancellationToken = default) => Task.FromResult(Credential);
        public Task SaveAsync(OAuthAccount account, OAuthCredential credential, CancellationToken cancellationToken = default) { Account = account; Credential = credential; return Task.CompletedTask; }
        public Task UpdateCredentialAsync(OAuthCredential credential, long expectedRevision, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task UpdateAccountStateAsync(string accountId, OAuthAccountState state, string? errorCode = null, DateTimeOffset? cooldownUntilUtc = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task DeleteAsync(string accountId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private sealed class FakeProtector : IOAuthTokenProtector
    {
        public string Protect(string secret) => "protected:" + secret;
        public string Unprotect(string protectedSecret) => protectedSecret["protected:".Length..];
    }

    private sealed class CapturingBrowser : IOAuthBrowserLauncher
    {
        public int OpenCount { get; private set; }
        public Uri? Uri { get; private set; }
        public Task OpenAsync(Uri authorizationUri, CancellationToken cancellationToken = default) { OpenCount++; Uri = authorizationUri; return Task.CompletedTask; }
    }

    private sealed class FakeListener : IOAuthCallbackListenerFactory, IOAuthCallbackListener
    {
        public FakeListener(CapturingBrowser browser) { Browser = browser; }
        private CapturingBrowser Browser { get; }
        private string? TransactionId { get; set; }
        public InMemoryOAuthLoginTransactionStore Store { get; } = new();
        public Uri RedirectUri { get; } = CodexOAuthDefaults.CreateBrowserCallbackUri(CodexOAuthDefaults.BrowserCallbackPort);
        public IOAuthCallbackListener Start(string transactionId) { TransactionId = transactionId; return this; }
        public async Task<OAuthCallback> WaitAsync(TimeSpan timeout, CancellationToken cancellationToken = default)
        {
            while (Browser.Uri is null) await Task.Yield();
            var state = Browser.Uri.Query.Split('&', StringSplitOptions.RemoveEmptyEntries)
                .Select(part => part.Split('=', 2))
                .Where(parts => parts.Length == 2 && parts[0] == "state")
                .Select(parts => Uri.UnescapeDataString(parts[1]))
                .Single();
            return new OAuthCallback(TransactionId!, "code", state, null, null);
        }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> callback) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => Task.FromResult(callback(request));
    }
}
