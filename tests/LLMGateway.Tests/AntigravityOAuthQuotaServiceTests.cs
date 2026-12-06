using System.Net;
using System.Text;
using System.Text.Json;
using LLMGateway.Core;
using LLMGateway.Core.Antigravity;
using LLMGateway.Core.OAuth;
using LLMGateway.Infrastructure;
using LLMGateway.Infrastructure.Persistence;
using LLMGateway.Providers.Antigravity;
using LLMGateway.Server.OAuth;
using Microsoft.Extensions.Logging.Abstractions;

namespace LLMGateway.Tests;

public sealed class AntigravityOAuthQuotaServiceTests : IDisposable
{
    private const string ProviderId = "agy-provider";
    private const string AccountId = ProviderId;
    private readonly string _temporaryRoot = Path.Combine(Path.GetTempPath(), "LLMGateway.Tests", Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task Read_retries_401_for_the_same_subject_and_persists_the_verified_snapshot()
    {
        var fixture = await CreateFixtureAsync();
        var coordinator = new TestTokenCoordinator("subject-a");
        var tokens = new List<string?>();
        string? requestBody = null;
        var requests = 0;
        using var http = new HttpClient(new StubHandler(request =>
        {
            requests++;
            tokens.Add(request.Headers.Authorization?.Parameter);
            requestBody = request.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
            return requests == 1
                ? new HttpResponseMessage(HttpStatusCode.Unauthorized)
                : SuccessResponse();
        }));
        var service = fixture.CreateService(http, coordinator);

        var snapshot = await service.ReadAsync(ProviderId);
        var scopeKey = OAuthAccountScopeKey.FromAntigravitySubject("subject-a")!;
        var saved = await fixture.History.GetLatestAsync(ProviderId, AccountId, scopeKey);

        Assert.Equal(2, requests);
        Assert.Equal("access-1", coordinator.RejectedLease?.AccessToken);
        Assert.Equal(new[] { "access-1", "access-2" }, tokens);
        using var body = JsonDocument.Parse(requestBody!);
        Assert.Equal("saved-project", body.RootElement.GetProperty("project").GetString());
        Assert.Equal(AntigravityQuotaSource.OAuth, snapshot.Source);
        Assert.Equal(AntigravityQuotaIdentityStatus.Verified, snapshot.IdentityStatus);
        Assert.Equal(snapshot.FetchedAtUtc, saved!.FetchedAtUtc);
    }

    [Fact]
    public async Task Read_stops_after_401_when_the_refreshed_lease_has_a_different_subject()
    {
        var fixture = await CreateFixtureAsync();
        var coordinator = new TestTokenCoordinator("subject-a") { ChangeSubjectOnRetry = true };
        var requests = 0;
        using var http = new HttpClient(new StubHandler(_ =>
        {
            requests++;
            return new HttpResponseMessage(HttpStatusCode.Unauthorized);
        }));
        var service = fixture.CreateService(http, coordinator);

        var exception = await Assert.ThrowsAsync<OAuthTokenException>(() => service.ReadAsync(ProviderId));
        var scopeKey = OAuthAccountScopeKey.FromAntigravitySubject("subject-a")!;

        Assert.Equal("antigravity_account_changed", exception.Code);
        Assert.Equal(1, requests);
        Assert.Null(await fixture.History.GetLatestAsync(ProviderId, AccountId, scopeKey));
    }

    private async Task<ServiceFixture> CreateFixtureAsync()
    {
        var directories = new LocalAppDataDirectoryProvider("GatewayData", _temporaryRoot);
        var configuration = new SqliteGatewayConfigurationRepository(directories);
        await configuration.InitializeAsync();
        await configuration.UpsertProviderAsync(new StoredProvider(
            ProviderId, "Antigravity", string.Empty, string.Empty, true, 0,
            Kind: ProviderKind.AntigravityOAuth));
        var credentials = new SqliteOAuthCredentialRepository(directories);
        await credentials.SaveAsync(
            new OAuthAccount(AccountId, ProviderId, OAuthProviderKind.Antigravity, "Antigravity",
                "user@example.test", "subject-a", true, OAuthAccountState.Ready, DateTimeOffset.UtcNow.AddHours(1),
                null, null, null, null, null, "{}"),
            new OAuthCredential(AccountId, "dpapi:v1:AA==", null, null, "Bearer",
                DateTimeOffset.UtcNow.AddHours(1), null, 1));
        return new ServiceFixture(directories, configuration, credentials,
            new SqliteAntigravityOAuthQuotaHistoryStore(directories));
    }

    private static HttpResponseMessage SuccessResponse()
        => new(HttpStatusCode.OK)
        {
            Content = new StringContent("""
                {"response":{"planType":"pro","groups":[{"displayName":"Gemini Models","buckets":[{"id":"five-hour","remainingFraction":0.75,"window":"5h"}]}]}}
                """, Encoding.UTF8, "application/json")
        };

    private sealed class ServiceFixture
    {
        private readonly LocalAppDataDirectoryProvider _directories;
        private readonly SqliteGatewayConfigurationRepository _configuration;
        private readonly SqliteOAuthCredentialRepository _credentials;
        public SqliteAntigravityOAuthQuotaHistoryStore History { get; }

        public ServiceFixture(
            LocalAppDataDirectoryProvider directories,
            SqliteGatewayConfigurationRepository configuration,
            SqliteOAuthCredentialRepository credentials,
            SqliteAntigravityOAuthQuotaHistoryStore history)
        {
            _directories = directories;
            _configuration = configuration;
            _credentials = credentials;
            History = history;
        }

        public AntigravityOAuthQuotaService CreateService(HttpClient http, IOAuthTokenCoordinator tokenCoordinator)
        {
            var options = AntigravityOAuthOptions.CreateDefault() with
            {
                QuotaSummaryEndpoint = new Uri("https://quota.test/v1internal:retrieveUserQuotaSummary")
            };
            return new AntigravityOAuthQuotaService(
                _configuration,
                _credentials,
                tokenCoordinator,
                new AntigravityOAuthClient(http, options),
                History,
                new AntigravityOAuthQuotaEstimateService(History, new SqliteProviderQuotaUsageReader(_directories)),
                NullLogger<AntigravityOAuthQuotaService>.Instance);
        }
    }

    private sealed class TestTokenCoordinator(string subjectId) : IOAuthTokenCoordinator
    {
        private int _acquireCount;
        private string _subjectId = subjectId;
        public OAuthAccessTokenLease? RejectedLease { get; private set; }
        public bool ChangeSubjectOnRetry { get; init; }

        public Task<OAuthAccessTokenLease> AcquireAsync(string accountId, CancellationToken cancellationToken = default)
        {
            _acquireCount++;
            return Task.FromResult(new OAuthAccessTokenLease(
                accountId,
                "access-" + _acquireCount,
                DateTimeOffset.UtcNow.AddHours(1),
                Metadata: new Dictionary<string, string> { ["projectId"] = "saved-project" },
                AccountSubjectId: _subjectId));
        }

        public Task<OAuthAccessTokenLease> AcquireAfterRejectedAsync(
            string accountId, OAuthAccessTokenLease rejectedLease, CancellationToken cancellationToken = default)
        {
            RejectedLease = rejectedLease;
            if (ChangeSubjectOnRetry) _subjectId = "subject-b";
            return AcquireAsync(accountId, cancellationToken);
        }

        public Task InvalidateAsync(string accountId, OAuthInvalidationReason reason, CancellationToken cancellationToken = default)
            => throw new InvalidOperationException("A stale 401 must never invalidate the account.");
    }

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(respond(request));
    }

    public void Dispose()
    {
        try { Directory.Delete(_temporaryRoot, recursive: true); }
        catch { }
    }
}
