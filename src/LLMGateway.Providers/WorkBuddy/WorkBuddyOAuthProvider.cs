using LLMGateway.Core;

namespace LLMGateway.Providers.WorkBuddy;

public sealed class WorkBuddyOAuthProvider : IOAuthProvider
{
    private readonly WorkBuddyOAuthClient _client;

    public WorkBuddyOAuthProvider(WorkBuddyOAuthClient client)
    {
        _client = client ?? throw new ArgumentNullException(nameof(client));
    }

    public OAuthProviderKind Kind => OAuthProviderKind.WorkBuddy;

    public Task<OAuthLoginStartResult> StartLoginAsync(OAuthLoginOptions options, CancellationToken cancellationToken = default)
    {
        throw new NotSupportedException("WorkBuddy uses direct WebView2 interception or refreshToken entry, not standard OAuth redirect.");
    }

    public Task<OAuthLoginResult> CompleteLoginAsync(OAuthCallback callback, CancellationToken cancellationToken = default)
    {
        throw new NotSupportedException("WorkBuddy uses direct WebView2 interception or refreshToken entry, not standard OAuth redirect.");
    }

    public Task<OAuthTokenSet> RefreshAsync(OAuthRefreshContext context, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        return _client.RefreshAsync(context.RefreshToken, cancellationToken: cancellationToken);
    }

    public Task<OAuthIdentity> GetIdentityAsync(string accessToken, CancellationToken cancellationToken = default)
    {
        // WorkBuddy does not provide a standard oauth /userinfo endpoint; return default identity
        return Task.FromResult(new OAuthIdentity("workbuddy-user", "WorkBuddy User", "user@workbuddy.internal"));
    }

    public Task<IReadOnlyList<DiscoveredOAuthModel>> DiscoverModelsAsync(OAuthAccountContext account, CancellationToken cancellationToken = default)
    {
        return _client.DiscoverModelsAsync(account, cancellationToken);
    }
}
