using LLMGateway.Core;
using LLMGateway.Providers.Codex;
using Microsoft.Extensions.Caching.Memory;

namespace LLMGateway.Server.OAuth;

internal interface ICodexStatisticsModelDiscovery
{
    Task<IReadOnlyList<DiscoveredOAuthModel>> ReadAsync(
        OAuthAccount account, string? version, CancellationToken cancellationToken);
}

/// <summary>Only first-party models returned for the same account may create ephemeral statistics routes.</summary>
internal sealed class CodexStatisticsModelDiscovery(
    IOAuthTokenCoordinator tokens, CodexOAuthClient client) : ICodexStatisticsModelDiscovery, IDisposable
{
    private readonly MemoryCache _cache = new(new MemoryCacheOptions { SizeLimit = 64 });
    private readonly SemaphoreSlim _gate = new(1);

    public void Dispose() { _cache.Dispose(); _gate.Dispose(); }

    public async Task<IReadOnlyList<DiscoveredOAuthModel>> ReadAsync(
        OAuthAccount account, string? version, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(6));
        try
        {
            var binding = CodexReplayAccountBinding.FromAccount(account);
            var lease = await tokens.AcquireAsync(account.Id, timeout.Token).ConfigureAwait(false);
            if (!binding.Matches(lease)) return [];
            var key = (account.ProviderId, binding, lease.CredentialRevision, CodexClientVersion.Normalize(version));
            if (_cache.TryGetValue<IReadOnlyList<DiscoveredOAuthModel>>(key, out var cached)) return cached!;
            await _gate.WaitAsync(timeout.Token).ConfigureAwait(false);
            try
            {
                if (_cache.TryGetValue<IReadOnlyList<DiscoveredOAuthModel>>(key, out cached)) return cached!;
                var metadata = new Dictionary<string, string>(
                    lease.Metadata ?? new Dictionary<string, string>(), StringComparer.Ordinal);
                if (lease.ChatGptAccountId is { Length: > 0 } accountId)
                    metadata["chatgptAccountId"] = accountId;
                var discovered = await client.DiscoverCodexModelsAsync(
                    new OAuthAccountContext(lease.AccountId, null, lease.AccessToken, metadata),
                    timeout.Token, key.Item4).ConfigureAwait(false);
                return _cache.Set(key, discovered, new MemoryCacheEntryOptions
                {
                    Size = 1,
                    AbsoluteExpirationRelativeToNow = TimeSpan.FromMinutes(2)
                });
            }
            catch (Exception exception) when (exception is HttpRequestException or OAuthTokenException)
            {
                return _cache.Set<IReadOnlyList<DiscoveredOAuthModel>>(key, [], new MemoryCacheEntryOptions
                {
                    Size = 1,
                    AbsoluteExpirationRelativeToNow = TimeSpan.FromSeconds(15)
                });
            }
            finally { _gate.Release(); }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { return []; }
        catch (Exception exception) when (exception is HttpRequestException or OAuthTokenException) { return []; }
    }
}
