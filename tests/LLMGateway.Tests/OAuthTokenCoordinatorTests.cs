using LLMGateway.Core;
using LLMGateway.Server.OAuth;

namespace LLMGateway.Tests;

public sealed class OAuthTokenCoordinatorTests
{
    [Fact]
    public async Task Legacy_workbuddy_refresh_placeholder_is_refreshed_even_before_expiry()
    {
        var repository = new FakeRepository(Account() with { Kind = OAuthProviderKind.WorkBuddy }, Credential(DateTimeOffset.UtcNow.AddHours(1)) with { ProtectedAccessToken = "refresh" });
        var provider = new FakeProvider { ProviderKind = OAuthProviderKind.WorkBuddy };
        var coordinator = new OAuthTokenCoordinator(repository, new PassthroughProtector(), [provider]);
        var leases = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => coordinator.AcquireAsync("account")));
        Assert.All(leases, lease => Assert.Equal("access-2", lease.AccessToken));
        Assert.Equal(1, provider.RefreshCount);
    }
    [Fact]
    public async Task Valid_token_is_reused_without_refresh()
    {
        var repository = new FakeRepository(Account(), Credential(DateTimeOffset.UtcNow.AddHours(1)));
        var provider = new FakeProvider();
        var coordinator = new OAuthTokenCoordinator(repository, new PassthroughProtector(), [provider]);

        var lease = await coordinator.AcquireAsync("account");

        Assert.Equal("access", lease.AccessToken);
        Assert.Equal(0, provider.RefreshCount);
    }

    [Fact]
    public async Task Account_metadata_is_available_to_adapters_and_preserved_during_refresh()
    {
        var account = Account() with
        {
            MetadataJson = """{"projectId":"cloud-project","accessToken":"must-not-leak"}"""
        };
        var repository = new FakeRepository(account, Credential(DateTimeOffset.UtcNow.AddMinutes(1)));
        var provider = new FakeProvider();
        var coordinator = new OAuthTokenCoordinator(repository, new PassthroughProtector(), [provider]);

        var lease = await coordinator.AcquireAsync("account");

        Assert.Equal("cloud-project", lease.Metadata!["projectId"]);
        Assert.DoesNotContain("accessToken", lease.Metadata.Keys);
        Assert.Equal("cloud-project", provider.LastRefreshContext!.Metadata!["projectId"]);
    }

    [Fact]
    public async Task Expiring_token_refreshes_and_preserves_old_refresh_token_when_omitted()
    {
        var repository = new FakeRepository(Account(), Credential(DateTimeOffset.UtcNow.AddMinutes(1)));
        var provider = new FakeProvider { Result = new OAuthTokenSet("access-2", null, null, "Bearer", DateTimeOffset.UtcNow.AddHours(1), null) };
        var coordinator = new OAuthTokenCoordinator(repository, new PassthroughProtector(), [provider]);

        var lease = await coordinator.AcquireAsync("account");

        Assert.Equal("access-2", lease.AccessToken);
        Assert.Equal(1, provider.RefreshCount);
        Assert.Equal("refresh", repository.Credential!.ProtectedRefreshToken);
        Assert.Equal(2, repository.Credential.Revision);
    }

    [Fact]
    public async Task Concurrent_expiry_requests_share_one_refresh()
    {
        var repository = new FakeRepository(Account(), Credential(DateTimeOffset.UtcNow.AddMinutes(1)));
        var provider = new FakeProvider { Delay = TimeSpan.FromMilliseconds(50) };
        var coordinator = new OAuthTokenCoordinator(repository, new PassthroughProtector(), [provider]);

        var leases = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => coordinator.AcquireAsync("account")));

        Assert.Equal(1, provider.RefreshCount);
        Assert.All(leases, lease => Assert.Equal("access-2", lease.AccessToken));
    }

    [Fact]
    public async Task Invalid_grant_requires_login_again()
    {
        var repository = new FakeRepository(Account(), Credential(DateTimeOffset.UtcNow.AddMinutes(1)));
        var provider = new FakeProvider { Exception = new OAuthTokenException("invalid_grant", "rejected") };
        var coordinator = new OAuthTokenCoordinator(repository, new PassthroughProtector(), [provider]);

        var exception = await Assert.ThrowsAsync<OAuthTokenException>(() => coordinator.AcquireAsync("account"));

        Assert.Equal("invalid_grant", exception.Code);
        Assert.Equal(OAuthAccountState.LoginRequired, repository.Account!.State);
    }

    [Fact]
    public async Task Transient_refresh_failure_enters_a_bounded_cooldown()
    {
        var repository = new FakeRepository(Account(), Credential(DateTimeOffset.UtcNow.AddMinutes(1)));
        var provider = new FakeProvider { Exception = new OAuthTokenException("upstream_unavailable", "temporarily unavailable") };
        var coordinator = new OAuthTokenCoordinator(repository, new PassthroughProtector(), [provider]);

        await Assert.ThrowsAsync<OAuthTokenException>(() => coordinator.AcquireAsync("account"));

        Assert.Equal(OAuthAccountState.TemporarilyUnavailable, repository.Account!.State);
        Assert.NotNull(repository.Account.CooldownUntilUtc);
        Assert.InRange(repository.Account.CooldownUntilUtc.Value, DateTimeOffset.UtcNow.AddSeconds(1), DateTimeOffset.UtcNow.AddMinutes(1));
    }

    private static OAuthAccount Account()
        => new("account", "provider", OAuthProviderKind.Codex, "Codex", "user@example.test", "subject", true, OAuthAccountState.Ready, DateTimeOffset.UtcNow.AddHours(1), null, null, null, null, null, "{}");

    private static OAuthCredential Credential(DateTimeOffset expiry)
        => new("account", "access", "refresh", null, "Bearer", expiry, null, 1);

    private sealed class PassthroughProtector : IOAuthTokenProtector
    {
        public string Protect(string secret) => secret;
        public string Unprotect(string protectedSecret) => protectedSecret;
    }

    private sealed class FakeProvider : IOAuthProvider
    {
        public OAuthProviderKind ProviderKind { get; init; } = OAuthProviderKind.Codex;
        public OAuthProviderKind Kind => ProviderKind;
        public int RefreshCount { get; private set; }
        public TimeSpan Delay { get; init; }
        public OAuthTokenSet? Result { get; init; }
        public OAuthTokenException? Exception { get; init; }
        public OAuthRefreshContext? LastRefreshContext { get; private set; }

        public Task<OAuthLoginStartResult> StartLoginAsync(OAuthLoginOptions options, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<OAuthLoginResult> CompleteLoginAsync(OAuthCallback callback, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public async Task<OAuthTokenSet> RefreshAsync(OAuthRefreshContext context, CancellationToken cancellationToken = default)
        {
            RefreshCount++;
            LastRefreshContext = context;
            if (Delay > TimeSpan.Zero) await Task.Delay(Delay, cancellationToken);
            if (Exception is not null) throw Exception;
            return Result ?? new OAuthTokenSet("access-2", "refresh-2", null, "Bearer", DateTimeOffset.UtcNow.AddHours(1), null);
        }
        public Task<OAuthIdentity> GetIdentityAsync(string accessToken, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<DiscoveredOAuthModel>> DiscoverModelsAsync(OAuthAccountContext account, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private sealed class FakeRepository(OAuthAccount account, OAuthCredential credential) : IOAuthCredentialRepository
    {
        public OAuthAccount? Account { get; private set; } = account;
        public OAuthCredential? Credential { get; private set; } = credential;
        public Task<OAuthAccount?> FindAccountAsync(string accountId, CancellationToken cancellationToken = default) => Task.FromResult(Account);
        public Task<OAuthCredential?> GetCredentialAsync(string accountId, CancellationToken cancellationToken = default) => Task.FromResult(Credential);
        public Task SaveAsync(OAuthAccount account, OAuthCredential credential, CancellationToken cancellationToken = default) { Account = account; Credential = credential; return Task.CompletedTask; }
        public Task UpdateCredentialAsync(OAuthCredential credential, long expectedRevision, CancellationToken cancellationToken = default) { Credential = credential; return Task.CompletedTask; }
        public Task UpdateAccountStateAsync(string accountId, OAuthAccountState state, string? errorCode = null, DateTimeOffset? cooldownUntilUtc = null, CancellationToken cancellationToken = default) { Account = Account! with { State = state, Enabled = state != OAuthAccountState.Disabled, LastErrorCode = errorCode, CooldownUntilUtc = cooldownUntilUtc }; return Task.CompletedTask; }
        public Task<bool> TryCommitRefreshOutcomeAsync(OAuthAccount expectedAccount, OAuthCredential expectedCredential,
            OAuthCredential? refreshedCredential, OAuthAccountState state, string? errorCode = null,
            DateTimeOffset? cooldownUntilUtc = null, CancellationToken cancellationToken = default)
        {
            if (Account != expectedAccount || Credential != expectedCredential)
                return Task.FromResult(false);
            if (refreshedCredential is not null) Credential = refreshedCredential;
            Account = Account! with { State = state, LastErrorCode = errorCode, CooldownUntilUtc = cooldownUntilUtc };
            return Task.FromResult(true);
        }
        public Task DeleteAsync(string accountId, CancellationToken cancellationToken = default) { Account = null; Credential = null; return Task.CompletedTask; }
    }
}
