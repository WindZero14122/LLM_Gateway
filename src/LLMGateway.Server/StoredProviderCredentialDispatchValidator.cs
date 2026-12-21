using System.Security.Cryptography;
using System.Text;
using LLMGateway.Core;
using LLMGateway.Infrastructure;
using LLMGateway.Infrastructure.Persistence;
using LLMGateway.Providers;

namespace LLMGateway.Server;

public sealed class StoredProviderCredentialDispatchValidator(
    IStoredGatewayConfigurationRepository repository,
    IReversibleSecretProtector secretProtector, Basalt.BasaltProcessManager? basalt = null) : IProviderCredentialDispatchValidator, ISearchProviderCredentialDispatchValidator
{
    private readonly IStoredGatewayConfigurationRepository _repository = repository ?? throw new ArgumentNullException(nameof(repository));
    private readonly IReversibleSecretProtector _secretProtector = secretProtector ?? throw new ArgumentNullException(nameof(secretProtector));

    public ValueTask<string?> ValidateAsync(
        ProviderKind kind, string providerId, string? credentialId, string apiKey, string baseUrl,
        UpstreamProtocol protocol, int? expectedCredentialRevision, CancellationToken cancellationToken = default)
        => ValidateCoreAsync(kind, providerId, credentialId, apiKey, baseUrl, protocol,
            expectedCredentialRevision, allowDisabledProvider: false, cancellationToken);

    // Only an explicitly requested model probe for this already-disabled provider
    // may ignore its routing switch. Never use this scoped adapter for public dispatch.
    internal IProviderCredentialDispatchValidator ForDisabledProviderModelTest(string providerId)
        => new DisabledProviderModelTestValidator(this, providerId);

    private sealed class DisabledProviderModelTestValidator(
        StoredProviderCredentialDispatchValidator owner,
        string selectedProviderId) : IProviderCredentialDispatchValidator
    {
        public ValueTask<string?> ValidateAsync(
            ProviderKind kind, string providerId, string? credentialId, string apiKey, string baseUrl,
            UpstreamProtocol protocol, int? expectedCredentialRevision, CancellationToken cancellationToken = default)
            => owner.ValidateCoreAsync(kind, providerId, credentialId, apiKey, baseUrl, protocol,
                expectedCredentialRevision, string.Equals(selectedProviderId, providerId, StringComparison.Ordinal),
                cancellationToken);
    }

    private async ValueTask<string?> ValidateCoreAsync(
        ProviderKind kind,
        string providerId,
        string? credentialId,
        string apiKey,
        string baseUrl,
        UpstreamProtocol protocol,
        int? expectedCredentialRevision,
        bool allowDisabledProvider,
        CancellationToken cancellationToken)
    {
        if (kind is ProviderKind.CodexOAuth or ProviderKind.AntigravityOAuth or ProviderKind.WorkBuddyOAuth or ProviderKind.AcpAgent)
            return null;

        if (kind == ProviderKind.Basalt && basalt?.CanDispatch(providerId, baseUrl) != true)
            return "basalt_managed_instance_not_running";

        var state = await _repository.GetProviderCredentialForDispatchAsync(providerId, credentialId, cancellationToken)
            .ConfigureAwait(false);
        if (state is null || (!state.Provider.Enabled && !allowDisabledProvider) || state.Provider.Kind != kind)
            return "provider_credential_unavailable";

        var providerProtocol = state.Provider.Protocol ?? (kind == ProviderKind.SenseNovaResponsesApiKey
            ? UpstreamProtocol.Responses : UpstreamProtocol.ChatCompletions);
        if (!ProviderCredentialEndpoint.Matches(state.Provider.BaseUrl, baseUrl) || providerProtocol != protocol)
            return "provider_credential_binding_mismatch";
        if (expectedCredentialRevision is { } expectedRevision && state.Provider.CredentialRevision != expectedRevision)
            return "provider_credential_changed";
        if (state.Credential is not { Enabled: true } credential ||
            !ProviderCredentialEndpoint.Matches(credential.BaseUrlBinding, state.Provider.BaseUrl) ||
            credential.ProtocolBinding != providerProtocol)
            return "provider_credential_unavailable";

        try
        {
            var currentApiKey = _secretProtector.Unprotect(credential.ProtectedApiKey);
            var expectedBytes = Encoding.UTF8.GetBytes(apiKey);
            var currentBytes = Encoding.UTF8.GetBytes(currentApiKey);
            return expectedBytes.Length == currentBytes.Length && CryptographicOperations.FixedTimeEquals(expectedBytes, currentBytes)
                ? null
                : "provider_credential_changed";
        }
        catch (Exception exception) when (exception is ArgumentException or FormatException or CryptographicException)
        {
            return "provider_credential_unavailable";
        }
    }

    public async ValueTask<string?> ValidateSearchProviderAsync(
        string providerId,
        string kind,
        string? apiKey,
        string endpointUrl,
        CancellationToken cancellationToken = default)
    {
        var provider = await _repository.GetSearchProviderForDispatchAsync(providerId, cancellationToken).ConfigureAwait(false);
        if (provider is null || !provider.Enabled)
            return "search_provider_unavailable";
        if (!string.Equals(provider.Kind, kind, StringComparison.OrdinalIgnoreCase) ||
            !Uri.TryCreate(provider.EndpointUrl, UriKind.Absolute, out var currentEndpoint) ||
            !Uri.TryCreate(endpointUrl, UriKind.Absolute, out var selectedEndpoint) || currentEndpoint != selectedEndpoint)
            return "search_provider_changed";

        try
        {
            var currentApiKey = string.IsNullOrWhiteSpace(provider.ProtectedApiKey)
                ? null
                : _secretProtector.Unprotect(provider.ProtectedApiKey);
            var expectedBytes = Encoding.UTF8.GetBytes(apiKey ?? string.Empty);
            var currentBytes = Encoding.UTF8.GetBytes(currentApiKey ?? string.Empty);
            return expectedBytes.Length == currentBytes.Length && CryptographicOperations.FixedTimeEquals(expectedBytes, currentBytes)
                ? null
                : "search_provider_credential_changed";
        }
        catch (Exception exception) when (exception is ArgumentException or FormatException or CryptographicException)
        {
            return "search_provider_credential_unavailable";
        }
    }
}

public interface ISearchProviderCredentialDispatchValidator
{
    ValueTask<string?> ValidateSearchProviderAsync(
        string providerId,
        string kind,
        string? apiKey,
        string endpointUrl,
        CancellationToken cancellationToken = default);
}
