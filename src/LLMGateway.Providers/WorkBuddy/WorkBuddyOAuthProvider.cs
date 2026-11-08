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
        string? uid = null;
        string? domain = null;
        if (context.Metadata is not null)
        {
            context.Metadata.TryGetValue("uid", out uid);
            context.Metadata.TryGetValue("domain", out domain);
        }

        return _client.RefreshAsync(context.RefreshToken, uid, domain, cancellationToken);
    }

    public Task<OAuthIdentity> GetIdentityAsync(string accessToken, CancellationToken cancellationToken = default)
    {
        return Task.FromResult(new OAuthIdentity("workbuddy-user", "WorkBuddy User", "user@workbuddy.internal"));
    }

    public Task<IReadOnlyList<DiscoveredOAuthModel>> DiscoverModelsAsync(OAuthAccountContext account, CancellationToken cancellationToken = default)
    {
        return _client.DiscoverModelsAsync(account, cancellationToken);
    }
}
