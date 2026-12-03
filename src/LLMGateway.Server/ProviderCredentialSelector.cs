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

public sealed class ProviderCredentialUnavailableException(string code)
    : ProviderCredentialDispatchException(code);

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
}
