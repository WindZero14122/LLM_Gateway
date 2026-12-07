using System.Net;
using System.Security.Cryptography;
using LLMGateway.Core;
using LLMGateway.Infrastructure;
using LLMGateway.Infrastructure.Persistence;
using LLMGateway.Providers;

namespace LLMGateway.Server;

public static class ProviderBalanceEndpoints
{
    public static IEndpointRouteBuilder MapProviderBalanceEndpoints(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet("/admin/providers/{providerId}/balance", GetBalanceAsync);
        return endpoints;
    }

    private static async Task<IResult> GetBalanceAsync(
        string providerId,
        string? credentialId,
        HttpContext context,
        GatewayAuthenticator authenticator,
        IStoredGatewayConfigurationRepository configuration,
        IReversibleSecretProtector secretProtector,
        IProviderCredentialDispatchValidator credentialDispatchValidator,
        ProviderBalanceClient balanceClient,
        CancellationToken cancellationToken)
    {
        if (!IsLoopback(context))
        {
            return Results.Json(
                OpenAiApiErrorResponse.Create("Provider balance management is limited to loopback clients.", "provider_balance_loopback_only", "authentication_error"),
                statusCode: StatusCodes.Status403Forbidden);
        }

        if (await GatewayEndpointAuthentication.TryAuthenticateLocalApiKeyAsync(context, authenticator).ConfigureAwait(false))
        {
            return Results.Empty;
        }

        if (string.IsNullOrWhiteSpace(providerId))
        {
            return Error(StatusCodes.Status400BadRequest, "provider_balance_provider_required", "A provider ID is required.");
        }

        var snapshot = await configuration.LoadAsync(cancellationToken).ConfigureAwait(false);
        var provider = snapshot.Providers.FirstOrDefault(candidate =>
            string.Equals(candidate.Id, providerId, StringComparison.OrdinalIgnoreCase));
        if (provider is null)
        {
            return Error(StatusCodes.Status404NotFound, "provider_balance_provider_not_found", "The provider was not found.");
        }

        if (BailianMediaProvider.IsNativeMedia(provider.Kind))
        {
            return Error(StatusCodes.Status400BadRequest, "provider_balance_unsupported", "Check Bailian credits in the official console.");
        }
        if (provider.Kind is ProviderKind.CodexOAuth or ProviderKind.AntigravityOAuth or ProviderKind.WorkBuddyOAuth or ProviderKind.AcpAgent)
        {
            return Error(StatusCodes.Status400BadRequest, "provider_balance_unsupported", "This OAuth provider has no verified account-balance API.");
        }

        var balanceConfiguration = GatewayConfigurationJson.DeserializeQuotaReference(provider.QuotaReferenceJson);
        if (!balanceConfiguration.BalanceEnabled)
        {
            return Error(StatusCodes.Status400BadRequest, "provider_balance_disabled", "Enable the provider balance card before querying the balance.");
        }

        var customEndpoint = balanceConfiguration.CustomBalanceEndpointUrl?.Trim();
        if (string.IsNullOrWhiteSpace(customEndpoint) && !ProviderBalanceClient.TryResolve(provider.BaseUrl, out _))
        {
            return Error(StatusCodes.Status400BadRequest, "provider_balance_unsupported", "No documented balance endpoint is available for this provider.");
        }

        if (!string.IsNullOrWhiteSpace(customEndpoint) && !ProviderBalanceClient.TryValidateCustomEndpoint(customEndpoint, out _))
        {
            return Error(StatusCodes.Status400BadRequest, "provider_balance_custom_endpoint_invalid", "The custom balance endpoint must be a valid HTTPS URL.");
        }

        string apiKey;
        try
        {
            if (provider.CredentialStrategy == ProviderCredentialStrategy.LegacySingle)
            {
                apiKey = secretProtector.Unprotect(provider.ProtectedApiKey);
            }
            else
            {
                if (string.IsNullOrWhiteSpace(credentialId))
                    return Error(StatusCodes.Status400BadRequest, "provider_balance_credential_required", "Select the API Key to use for this balance query.");
                var credential = (snapshot.ProviderCredentials ?? Array.Empty<StoredProviderCredential>()).FirstOrDefault(candidate =>
                    string.Equals(candidate.ProviderId, provider.Id, StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(candidate.Id, credentialId, StringComparison.OrdinalIgnoreCase));
                if (credential is null)
                    return Error(StatusCodes.Status404NotFound, "provider_balance_credential_not_found", "The selected API Key no longer exists.");
                if (!ProviderCredentialEndpoint.Matches(credential.BaseUrlBinding, provider.BaseUrl) ||
                    credential.ProtocolBinding != (provider.Protocol ?? UpstreamProtocol.ChatCompletions))
                    return Error(StatusCodes.Status409Conflict, "provider_balance_credential_binding_mismatch", "The selected API Key is bound to a different endpoint or protocol.");
                apiKey = secretProtector.Unprotect(credential.ProtectedApiKey);
            }
        }
        catch (Exception exception) when (exception is CryptographicException or InvalidOperationException or ArgumentException or FormatException)
        {
            return Error(StatusCodes.Status400BadRequest, "provider_balance_key_unavailable", "The saved provider API key could not be read.");
        }

        if (string.IsNullOrWhiteSpace(apiKey) ||
            string.Equals(apiKey, ProviderApiKeyConstants.UnconfiguredMarker, StringComparison.Ordinal))
        {
            return Error(StatusCodes.Status400BadRequest, "provider_balance_api_key_required", "Save a valid provider API key before querying its balance.");
        }

        var selectedCredentialId = provider.CredentialStrategy == ProviderCredentialStrategy.LegacySingle
            ? provider.PrimaryCredentialId
            : credentialId;
        var providerProtocol = provider.Protocol ?? (provider.Kind == ProviderKind.SenseNovaResponsesApiKey
            ? UpstreamProtocol.Responses : UpstreamProtocol.ChatCompletions);
        var invalidCredential = await credentialDispatchValidator.ValidateAsync(
            provider.Kind, provider.Id, selectedCredentialId, apiKey, provider.BaseUrl,
            providerProtocol, provider.CredentialRevision, cancellationToken).ConfigureAwait(false);
        if (invalidCredential is not null)
            return Error(StatusCodes.Status503ServiceUnavailable, invalidCredential, "The selected provider API key is no longer available.");

        try
        {
            var result = await balanceClient.GetBalanceAsync(provider.BaseUrl, apiKey, cancellationToken, customEndpoint).ConfigureAwait(false);
            return Results.Ok(result);
        }
        catch (ProviderBalanceQueryException exception)
        {
            var statusCode = exception.Code is "provider_balance_auth_failed"
                or "provider_balance_management_key_required"
                or "provider_balance_minimax_secret_key_required"
                or "provider_balance_custom_endpoint_invalid"
                    ? StatusCodes.Status400BadRequest
                    : exception.Code == "provider_balance_unsupported"
                        ? StatusCodes.Status400BadRequest
                        : StatusCodes.Status502BadGateway;
            return Error(statusCode, exception.Code, exception.Message);
        }
        catch (HttpRequestException)
        {
            return Error(StatusCodes.Status503ServiceUnavailable, "provider_balance_unreachable", "The provider balance API could not be reached.");
        }
        catch (TaskCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return Error(StatusCodes.Status504GatewayTimeout, "provider_balance_timeout", "The provider balance request timed out.");
        }
    }

    private static IResult Error(int statusCode, string code, string message)
        => Results.Json(OpenAiApiErrorResponse.Create(message, code, statusCode >= 500 ? "server_error" : "invalid_request_error"), statusCode: statusCode);

    private static bool IsLoopback(HttpContext context)
    {
        var address = context.Connection.RemoteIpAddress;
        return address is not null && IPAddress.IsLoopback(address);
    }
}
