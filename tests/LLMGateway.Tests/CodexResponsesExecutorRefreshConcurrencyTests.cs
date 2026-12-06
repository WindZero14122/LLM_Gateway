using System.Collections.Concurrent;
using System.Net;
using System.Text;
using LLMGateway.Core;
using LLMGateway.Core.OAuth;
using LLMGateway.Providers;
using LLMGateway.Providers.Codex;
using LLMGateway.Providers.OAuth;
using LLMGateway.Server.OAuth;

namespace LLMGateway.Tests;

public sealed class CodexResponsesExecutorRefreshConcurrencyTests
{
    [Fact]
    public async Task Late_usage_401_reuses_credential_refreshed_by_first_request()
    {
        var repository = CreateRepository();
        var refreshProvider = new RefreshProvider();
        var coordinator = new OAuthTokenCoordinator(repository, new PassthroughProtector(), [refreshProvider]);
        var firstOldReadStarted = NewSignal();
        var secondOldReadStarted = NewSignal();
        var releaseFirstOldRead = NewSignal();
        var releaseSecondOldRead = NewSignal();
        var firstNewReadCompleted = NewSignal();
        var usageReads = new ConcurrentBag<string>();
        var oldReadCount = 0;
        var newReadCount = 0;
        var usageProvider = CreateQuotaProvider(new AsyncHandler(async (request, cancellationToken) =>
        {
            var accessToken = request.Headers.Authorization?.Parameter;
            if (accessToken == "access-old")
            {
                var index = Interlocked.Increment(ref oldReadCount);
                if (index == 1)
                {
                    firstOldReadStarted.TrySetResult();
                    await releaseFirstOldRead.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
                }
                else if (index == 2)
                {
                    secondOldReadStarted.TrySetResult();
                    await releaseSecondOldRead.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
                }
                else
                {
                    throw new InvalidOperationException("Unexpected old-token usage read.");
                }

                return new HttpResponseMessage(HttpStatusCode.Unauthorized)
                {
                    Content = new StringContent("private auth response")
                };
            }

            if (accessToken != "access-new")
            {
                throw new InvalidOperationException("Unexpected OAuth access token in the usage read.");
            }

            usageReads.Add(accessToken);
            if (Interlocked.Increment(ref newReadCount) == 1) firstNewReadCompleted.TrySetResult();
            return UsageResponse();
        }));

        var inferenceTokens = new ConcurrentBag<string?>();
        var firstInferenceSent = NewSignal();
        var client = CreateResponsesClient(new AsyncHandler((request, _) =>
        {
            inferenceTokens.Add(request.Headers.Authorization?.Parameter);
            firstInferenceSent.TrySetResult();
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}") });
        }));
        var provider = new Provider("p", "P", "https://example.test", ProviderKind.CodexOAuth);
        var firstExecutor = new CodexResponsesExecutor(coordinator, client, oauthProvider: usageProvider);
        var secondExecutor = new CodexResponsesExecutor(coordinator, client, oauthProvider: usageProvider);

        var firstRequest = firstExecutor.ExecuteAsync(provider, "account", "{\"model\":\"m\"}", false);
        var secondRequest = secondExecutor.ExecuteAsync(provider, "account", "{\"model\":\"m\"}", false);
        try
        {
            await Task.WhenAll(firstOldReadStarted.Task, secondOldReadStarted.Task).WaitAsync(TimeSpan.FromSeconds(5));

            releaseFirstOldRead.TrySetResult();
            await repository.CredentialUpdated.WaitAsync(TimeSpan.FromSeconds(5));
            await Task.WhenAll(firstNewReadCompleted.Task, firstInferenceSent.Task).WaitAsync(TimeSpan.FromSeconds(5));

            Assert.Equal(1, refreshProvider.RefreshCount);
            Assert.Single(usageReads);
            Assert.Equal("access-new", Assert.Single(usageReads));
            Assert.Equal("access-new", Assert.Single(inferenceTokens));

            releaseSecondOldRead.TrySetResult();
            using var firstResponse = await firstRequest.WaitAsync(TimeSpan.FromSeconds(5));
            using var secondResponse = await secondRequest.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.Equal(HttpStatusCode.OK, (HttpStatusCode)firstResponse.StatusCode);
            Assert.Equal(HttpStatusCode.OK, (HttpStatusCode)secondResponse.StatusCode);
            Assert.Equal(2, oldReadCount);
            Assert.Equal(2, newReadCount);
            Assert.Equal(1, refreshProvider.RefreshCount);
            Assert.Equal(2, usageReads.Count);
            Assert.All(usageReads, accessToken => Assert.Equal("access-new", accessToken));
            Assert.Equal(2, inferenceTokens.Count);
            Assert.All(inferenceTokens, accessToken => Assert.Equal("access-new", accessToken));
        }
        finally
        {
            releaseFirstOldRead.TrySetResult();
            releaseSecondOldRead.TrySetResult();
        }
    }

    [Fact]
    public async Task Usage_401_after_account_rebind_does_not_send_old_turn_state()
    {
        var repository = CreateRepository();
        var refreshProvider = new RefreshProvider();
        var coordinator = new OAuthTokenCoordinator(repository, new PassthroughProtector(), [refreshProvider]);
        var usageReads = 0;
        var usageProvider = CreateQuotaProvider(new Handler(request =>
        {
            Interlocked.Increment(ref usageReads);
            Assert.Equal("access-old", request.Headers.Authorization?.Parameter);
            repository.Rebind("chatgpt-new", "subject-new");
            return new HttpResponseMessage(HttpStatusCode.Unauthorized)
            {
                Content = new StringContent("private auth response")
            };
        }));

        var inferenceSends = 0;
        var client = CreateResponsesClient(new Handler(_ =>
        {
            Interlocked.Increment(ref inferenceSends);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}") };
        }));
        var executor = new CodexResponsesExecutor(coordinator, client, oauthProvider: usageProvider);

        var exception = await Assert.ThrowsAsync<OAuthTokenException>(() => executor.ExecuteAsync(
            new Provider("p", "P", "https://example.test", ProviderKind.CodexOAuth),
            "account",
            "{\"model\":\"m\"}",
            streaming: false,
            useFastMode: false,
            allowTransportRetry: true,
            executionCapture: null,
            sessionId: "session",
            forwardedHeaders: new Dictionary<string, string> { ["x-codex-turn-state"] = "private-turn-state" },
            cancellationToken: CancellationToken.None));

        Assert.Equal("oauth_account_changed", exception.Code);
        Assert.Equal(0, refreshProvider.RefreshCount);
        Assert.Equal(1, usageReads);
        Assert.Equal(0, inferenceSends);
    }

    private static CodexOAuthProvider CreateQuotaProvider(HttpMessageHandler handler)
    {
        var options = CodexOAuthOptions.Create(
            CodexOAuthDefaults.AuthorizationEndpoint,
            CodexOAuthDefaults.TokenEndpoint,
            CodexOAuthDefaults.ClientId);
        return new CodexOAuthProvider(
            new CodexOAuthClient(new HttpClient(handler), options),
            new InMemoryOAuthLoginTransactionStore());
    }

    private static CodexResponsesClient CreateResponsesClient(HttpMessageHandler handler)
        => new(
            new HttpClient(handler),
            CodexCompatibilityProfile.Create(new Uri("https://example.test/responses"), "test", "test"));

    private static OAuthTestRepository CreateRepository()
        => new(
            new OAuthAccount(
                "account",
                "provider",
                OAuthProviderKind.Codex,
                "Codex",
                "test@example.test",
                "subject-old",
                true,
                OAuthAccountState.Ready,
                DateTimeOffset.UtcNow.AddHours(1),
                null,
                null,
                null,
                null,
                null,
                "{\"chatgptAccountId\":\"chatgpt-old\"}"),
            new OAuthCredential(
                "account",
                "access-old",
                "refresh-old",
                null,
                "Bearer",
                DateTimeOffset.UtcNow.AddHours(1),
                null,
                1));

    private static HttpResponseMessage UsageResponse()
        => new(HttpStatusCode.OK)
        {
            Content = new StringContent(
                "{\"rate_limits\":{\"primary\":{\"used_percent\":10,\"window_minutes\":300,\"reset_at\":\"" +
                DateTimeOffset.UtcNow.AddHours(2).ToString("O") + "\"}}}",
                Encoding.UTF8,
                "application/json")
        };

    private static TaskCompletionSource NewSignal()
        => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> callback) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(callback(request));
    }

    private sealed class AsyncHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> callback) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => callback(request, cancellationToken);
    }

    private sealed class PassthroughProtector : IOAuthTokenProtector
    {
        public string Protect(string secret) => secret;
        public string Unprotect(string protectedSecret) => protectedSecret;
    }

    private sealed class RefreshProvider : IOAuthProvider
    {
        private int _refreshCount;
        public OAuthProviderKind Kind => OAuthProviderKind.Codex;
        public int RefreshCount => Volatile.Read(ref _refreshCount);

        public Task<OAuthLoginStartResult> StartLoginAsync(OAuthLoginOptions options, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
        public Task<OAuthLoginResult> CompleteLoginAsync(OAuthCallback callback, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
        public Task<OAuthTokenSet> RefreshAsync(OAuthRefreshContext context, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _refreshCount);
            return Task.FromResult(new OAuthTokenSet(
                "access-new",
                "refresh-new",
                null,
                "Bearer",
                DateTimeOffset.UtcNow.AddHours(1),
                null));
        }
        public Task<OAuthIdentity> GetIdentityAsync(string accessToken, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
        public Task<IReadOnlyList<DiscoveredOAuthModel>> DiscoverModelsAsync(OAuthAccountContext account, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
    }

    private sealed class OAuthTestRepository(OAuthAccount account, OAuthCredential credential) : IOAuthCredentialRepository
    {
        private readonly object _sync = new();
        private OAuthAccount _account = account;
        private OAuthCredential _credential = credential;
        private readonly TaskCompletionSource _credentialUpdated = NewSignal();
        public Task CredentialUpdated => _credentialUpdated.Task;

        public Task<OAuthAccount?> FindAccountAsync(string accountId, CancellationToken cancellationToken = default)
        {
            lock (_sync) return Task.FromResult<OAuthAccount?>(_account);
        }

        public Task<OAuthCredential?> GetCredentialAsync(string accountId, CancellationToken cancellationToken = default)
        {
            lock (_sync) return Task.FromResult<OAuthCredential?>(_credential);
        }

        public Task SaveAsync(OAuthAccount nextAccount, OAuthCredential nextCredential, CancellationToken cancellationToken = default)
        {
            lock (_sync)
            {
                _account = nextAccount;
                _credential = nextCredential;
            }
            return Task.CompletedTask;
        }

        public Task UpdateCredentialAsync(OAuthCredential nextCredential, long expectedRevision, CancellationToken cancellationToken = default)
        {
            lock (_sync)
            {
                if (_credential.Revision != expectedRevision) throw new InvalidOperationException("OAuth credential revision changed.");
                _credential = nextCredential;
            }
            _credentialUpdated.TrySetResult();
            return Task.CompletedTask;
        }

        public Task UpdateAccountStateAsync(
            string accountId,
            OAuthAccountState state,
            string? errorCode = null,
            DateTimeOffset? cooldownUntilUtc = null,
            CancellationToken cancellationToken = default)
        {
            lock (_sync)
            {
                _account = _account with
                {
                    State = state,
                    Enabled = state != OAuthAccountState.Disabled,
                    LastErrorCode = errorCode,
                    CooldownUntilUtc = cooldownUntilUtc
                };
            }
            return Task.CompletedTask;
        }

        public Task<bool> TryCommitRefreshOutcomeAsync(
            OAuthAccount expectedAccount, OAuthCredential expectedCredential, OAuthCredential? refreshedCredential,
            OAuthAccountState state, string? errorCode = null, DateTimeOffset? cooldownUntilUtc = null,
            CancellationToken cancellationToken = default)
        {
            lock (_sync)
            {
                if (_account != expectedAccount || _credential != expectedCredential)
                    return Task.FromResult(false);

                if (refreshedCredential is not null)
                    _credential = refreshedCredential;
                _account = _account with { State = state, LastErrorCode = errorCode, CooldownUntilUtc = cooldownUntilUtc };
            }
            if (refreshedCredential is not null)
                _credentialUpdated.TrySetResult();
            return Task.FromResult(true);
        }

        public Task DeleteAsync(string accountId, CancellationToken cancellationToken = default)
        {
            throw new NotSupportedException();
        }

        public void Rebind(string chatGptAccountId, string subjectId)
        {
            lock (_sync)
            {
                _account = _account with
                {
                    SubjectId = subjectId,
                    MetadataJson = "{\"chatgptAccountId\":\"" + chatGptAccountId + "\"}"
                };
            }
        }
    }
}
