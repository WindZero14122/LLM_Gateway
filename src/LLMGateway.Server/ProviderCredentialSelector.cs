using System.Security.Cryptography;
using LLMGateway.Core;
using LLMGateway.Providers;

namespace LLMGateway.Server;

public sealed record ProviderCredentialSelection(
    string ProviderId,
    string? CredentialId,
    string ApiKey,
    string EndpointBinding,
    bool AllowsAuthenticationFailover,
    bool IsManagedKeySet,
    int CredentialRevision = 0);

public sealed class ProviderCredentialUnavailableException(string code, Exception? innerException = null)
    : ProviderCredentialDispatchException(code, innerException);

public sealed class ResolvedProviderCredential
{
    internal ResolvedProviderCredential(
        ProviderCredentialSelection selection,
        Func<IReadOnlySet<string>, UpstreamCredential?>? authenticationFailoverResolver,
        Func<string?> getCurrentCredentialId)
    {
        Selection = selection;
        AuthenticationFailoverResolver = authenticationFailoverResolver;
        _getCurrentCredentialId = getCurrentCredentialId;
    }

    private readonly Func<string?> _getCurrentCredentialId;

    public ProviderCredentialSelection Selection { get; }
    public string ApiKey => Selection.ApiKey;
    public string? CredentialId => _getCurrentCredentialId();
    public bool IsManagedKeySet => Selection.IsManagedKeySet;
    public bool AllowsAuthenticationFailover => Selection.AllowsAuthenticationFailover;
    public Func<IReadOnlySet<string>, UpstreamCredential?>? AuthenticationFailoverResolver { get; }
}

public sealed class ProviderCredentialSelector(GatewayRuntimeConfiguration runtime)
{
    private readonly GatewayRuntimeConfiguration _runtime = runtime ?? throw new ArgumentNullException(nameof(runtime));

    public ProviderCredentialSelection Select(Provider provider, string? requiredCredentialId = null)
        => _runtime.SelectProviderCredential(provider.Id, requiredCredentialId, provider);

    public UpstreamCredential? SelectAlternative(
        Provider provider,
        IReadOnlySet<string> excludedCredentialIds,
        string? currentCredentialId)
        => _runtime.SelectAlternativeProviderCredential(provider, excludedCredentialIds, currentCredentialId);

    public ResolvedProviderCredential ResolveForExecution(
        Provider provider,
        string? requiredCredentialId = null,
        Action<UpstreamCredential>? onFailover = null)
        => ResolveForExecution(_runtime, fallbackResolver: null, provider, requiredCredentialId, pinnedSelection: null, onFailover);

    internal static ResolvedProviderCredential ResolveForExecution(
        GatewayRuntimeConfiguration? runtime,
        IProviderCredentialResolver? fallbackResolver,
        Provider provider,
        string? requiredCredentialId = null,
        ProviderCredentialSelection? pinnedSelection = null,
        Action<UpstreamCredential>? onFailover = null)
    {
        ArgumentNullException.ThrowIfNull(provider);

        ProviderCredentialSelection selection;
        try
        {
            selection = pinnedSelection
                ?? (runtime is not null && (fallbackResolver is null || runtime.TryGetProviderCredentialStrategy(provider.Id, out _))
                    ? runtime.SelectProviderCredential(provider.Id, requiredCredentialId, provider)
                    : fallbackResolver is not null
                        ? new ProviderCredentialSelection(
                            provider.Id,
                            null,
                            fallbackResolver.GetProviderApiKey(provider.Id),
                            provider.BaseUrl,
                            AllowsAuthenticationFailover: false,
                            IsManagedKeySet: false)
                        : throw new ProviderCredentialUnavailableException("provider_credential_unavailable"));
        }
        catch (ProviderCredentialUnavailableException)
        {
            throw;
        }
        catch (Exception exception) when (exception is KeyNotFoundException or CryptographicException or FormatException)
        {
            throw new ProviderCredentialUnavailableException("provider_credential_missing", exception);
        }

        var activeCredentialId = selection.CredentialId;
        Func<IReadOnlySet<string>, UpstreamCredential?>? failoverResolver = null;
        if (selection.AllowsAuthenticationFailover && runtime is not null)
        {
            failoverResolver = excluded =>
            {
                var alternative = runtime.SelectAlternativeProviderCredential(provider, excluded, activeCredentialId);
                if (alternative is not null)
                {
                    activeCredentialId = alternative.CredentialId;
                    onFailover?.Invoke(alternative);
                }

                return alternative;
            };
        }

        return new ResolvedProviderCredential(selection, failoverResolver, () => activeCredentialId);
    }
}
