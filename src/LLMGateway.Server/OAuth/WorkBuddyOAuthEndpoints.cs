using System.Text.Json;
using LLMGateway.Core;
using LLMGateway.Infrastructure.Persistence;

namespace LLMGateway.Server.OAuth;

public static class WorkBuddyOAuthEndpoints
{
    public static IEndpointRouteBuilder MapWorkBuddyOAuthEndpoints(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet("/admin/oauth/workbuddy/status", GetStatusAsync);
        endpoints.MapPost("/admin/oauth/workbuddy/credential", SaveCredentialAsync);
        endpoints.MapGet("/admin/oauth/workbuddy/models", GetModelsAsync);
        endpoints.MapPost("/admin/oauth/workbuddy/test", TestModelAsync);
        return endpoints;
    }

    private static async Task<IResult> GetStatusAsync(
        HttpContext context,
        GatewayAuthenticator authenticator,
        IStoredGatewayConfigurationRepository configuration,
        IOAuthCredentialRepository credentials,
        CancellationToken cancellationToken)
    {
        if (await RejectNonLoopbackAsync(context).ConfigureAwait(false) ||
            await GatewayEndpointAuthentication.TryAuthenticateLocalApiKeyAsync(context, authenticator).ConfigureAwait(false))
        {
            return Results.Empty;
        }

        var requestedProviderId = context.Request.Query["providerId"].ToString();
        var snapshot = await configuration.LoadAsync(cancellationToken).ConfigureAwait(false);
        var storedProvider = FindProvider(snapshot.Providers, requestedProviderId);
        if (storedProvider is null)
        {
            return Results.NotFound(OpenAiApiErrorResponse.Create(
                "An enabled WorkBuddy provider is not configured.",
                "oauth_provider_missing",
                "invalid_request"));
        }

        var account = await credentials.FindAccountAsync(storedProvider.Id, cancellationToken).ConfigureAwait(false);
        return Results.Ok(new
        {
            providerId = storedProvider.Id,
            configured = account is not null,
            state = account?.State.ToString() ?? "NotConfigured",
            account = account is null ? null : new
            {
                id = account.Id,
                displayName = account.EffectiveDisplayName,
                state = account.State.ToString(),
                expiresAt = account.ExpiresAtUtc
            }
        });
    }

    private static async Task<IResult> SaveCredentialAsync(
        HttpContext context,
        GatewayAuthenticator authenticator,
        IStoredGatewayConfigurationRepository configuration,
        IOAuthCredentialRepository credentials,
        IOAuthTokenProtector protector,
        CancellationToken cancellationToken)
    {
        if (await RejectNonLoopbackAsync(context).ConfigureAwait(false) ||
            await GatewayEndpointAuthentication.TryAuthenticateLocalApiKeyAsync(context, authenticator).ConfigureAwait(false))
        {
            return Results.Empty;
        }

        using var doc = await JsonDocument.ParseAsync(context.Request.Body, cancellationToken: cancellationToken).ConfigureAwait(false);
        var root = doc.RootElement;

        var providerId = root.TryGetProperty("providerId", out var pProp) ? pProp.GetString() : null;
        var refreshToken = root.TryGetProperty("refreshToken", out var rtProp) ? rtProp.GetString() : null;
        var accessToken = root.TryGetProperty("accessToken", out var atProp) ? atProp.GetString() : null;
        var uid = root.TryGetProperty("uid", out var uProp) ? uProp.GetString() : null;
        var domain = root.TryGetProperty("domain", out var dProp) ? dProp.GetString() : null;

        if (string.IsNullOrWhiteSpace(providerId) || string.IsNullOrWhiteSpace(refreshToken))
        {
            return Results.BadRequest(OpenAiApiErrorResponse.Create(
                "providerId and refreshToken are required.",
                "invalid_request",
                "invalid_request"));
        }

        var snapshot = await configuration.LoadAsync(cancellationToken).ConfigureAwait(false);
        var storedProvider = FindProvider(snapshot.Providers, providerId);
        if (storedProvider is null)
        {
            return Results.NotFound(OpenAiApiErrorResponse.Create(
                "The specified WorkBuddy provider was not found.",
                "oauth_provider_missing",
                "invalid_request"));
        }

        var effectiveAccessToken = accessToken ?? refreshToken;
        var account = new OAuthAccount(
            providerId,
            providerId,
            OAuthProviderKind.WorkBuddy,
            DisplayName: string.IsNullOrWhiteSpace(uid) ? "WorkBuddy Account" : $"WorkBuddy ({uid})",
            Email: null,
            SubjectId: uid ?? "workbuddy_user",
            Enabled: true,
            State: OAuthAccountState.Ready,
            ExpiresAtUtc: DateTimeOffset.UtcNow.AddYears(1),
            LastRefreshAtUtc: null,
            LastSuccessAtUtc: DateTimeOffset.UtcNow,
            LastFailureAtUtc: null,
            LastErrorCode: null,
            CooldownUntilUtc: null,
            MetadataJson: JsonSerializer.Serialize(new Dictionary<string, string>
            {
                ["uid"] = uid ?? string.Empty,
                ["domain"] = domain ?? string.Empty
            }));

        var credential = new OAuthCredential(
            AccountId: providerId,
            ProtectedAccessToken: protector.Protect(effectiveAccessToken),
            ProtectedRefreshToken: protector.Protect(refreshToken),
            ProtectedIdToken: null,
            TokenType: "Bearer",
            ExpiresAtUtc: string.IsNullOrWhiteSpace(accessToken) ? DateTimeOffset.UtcNow.AddSeconds(-1) : DateTimeOffset.UtcNow.AddHours(1),
            Scope: "workbuddy",
            Revision: 1);

        await credentials.SaveAsync(account, credential, cancellationToken).ConfigureAwait(false);

        return Results.Ok(new
        {
            success = true,
            accountId = account.Id,
            state = account.State.ToString()
        });
    }

    private static async Task<IResult> GetModelsAsync(
        HttpContext context,
        GatewayAuthenticator authenticator,
        IStoredGatewayConfigurationRepository configuration,
        LLMGateway.Providers.WorkBuddy.WorkBuddyOAuthClient client,
        IOAuthCredentialRepository credentials,
        IOAuthTokenCoordinator tokenCoordinator,
        CancellationToken cancellationToken)
    {
        if (await RejectNonLoopbackAsync(context).ConfigureAwait(false) ||
            await GatewayEndpointAuthentication.TryAuthenticateLocalApiKeyAsync(context, authenticator).ConfigureAwait(false))
        {
            return Results.Empty;
        }

        var snapshot = await configuration.LoadAsync(cancellationToken).ConfigureAwait(false);
        var provider = FindProvider(snapshot.Providers, context.Request.Query["providerId"].ToString());
        if (provider is null) return Results.NotFound(OpenAiApiErrorResponse.Create("WorkBuddy provider unavailable.", "oauth_provider_missing", "invalid_request"));
        var account = await credentials.FindAccountAsync(provider.Id, cancellationToken).ConfigureAwait(false);
        if (account is null || account.Kind != OAuthProviderKind.WorkBuddy) return Results.NotFound(OpenAiApiErrorResponse.Create("WorkBuddy login required.", "oauth_account_missing", "invalid_request"));
        try
        {
            var lease = await tokenCoordinator.AcquireAsync(account.Id, cancellationToken).ConfigureAwait(false);
            var models = await client.DiscoverModelsAsync(new OAuthAccountContext(account.Id, null, lease.AccessToken, lease.Metadata), cancellationToken).ConfigureAwait(false);
            return Results.Ok(new
            {
                models = models.Select(m => new { id = m.UpstreamModelId, name = m.DisplayName, displayName = m.DisplayName })
            });
        }
        catch (OAuthTokenException exception)
        {
            return Results.BadRequest(OpenAiApiErrorResponse.Create(exception.Message, exception.Code, "invalid_request"));
        }
        catch (HttpRequestException)
        {
            return Results.Json(OpenAiApiErrorResponse.Create("WorkBuddy model catalog could not be reached.", "oauth_models_unreachable", "server_error"), statusCode: 503);
        }
    }

    private static StoredProvider? FindProvider(IReadOnlyList<StoredProvider> providers, string? providerId)
    {
        if (!string.IsNullOrWhiteSpace(providerId))
        {
            return providers.FirstOrDefault(p => p.Enabled && p.Kind == ProviderKind.WorkBuddyOAuth && string.Equals(p.Id, providerId, StringComparison.OrdinalIgnoreCase));
        }

        return providers.FirstOrDefault(p => p.Enabled && p.Kind == ProviderKind.WorkBuddyOAuth);
    }


    private static async Task<IResult> TestModelAsync(
        HttpContext context,
        GatewayAuthenticator authenticator,
        GatewayCatalog catalog,
        WorkBuddyOAuthModelTestService testService,
        AntigravityOAuthModelTestRequest? request,
        CancellationToken cancellationToken)
    {
        if (await RejectNonLoopbackAsync(context).ConfigureAwait(false) ||
            await GatewayEndpointAuthentication.TryAuthenticateLocalApiKeyAsync(context, authenticator).ConfigureAwait(false))
        {
            return Results.Empty;
        }

        if (request is null || string.IsNullOrWhiteSpace(request.ProviderId) ||
            string.IsNullOrWhiteSpace(request.ProviderModelId) || request.TestKeys is null || request.TestKeys.Length == 0)
        {
            return Results.BadRequest(OpenAiApiErrorResponse.Create(
                "The WorkBuddy model test request is invalid.",
                "oauth_test_request_invalid",
                "invalid_request"));
        }

        var provider = catalog.FindProviderById(request.ProviderId);
        if (provider is null || provider.Kind != ProviderKind.WorkBuddyOAuth || !provider.IsEnabled)
        {
            return Results.NotFound(OpenAiApiErrorResponse.Create(
                "An enabled WorkBuddy OAuth provider is not configured.",
                "oauth_provider_missing",
                "invalid_request"));
        }

        var model = catalog.FindById(request.ProviderModelId);
        if (model is null || !model.IsEnabled || !string.Equals(model.ProviderId, provider.Id, StringComparison.OrdinalIgnoreCase))
        {
            return Results.NotFound(OpenAiApiErrorResponse.Create(
                "The WorkBuddy OAuth model was not found.",
                "oauth_model_missing",
                "invalid_request"));
        }

        try
        {
            var results = await testService.RunAsync(provider, model, request.TestKeys, cancellationToken).ConfigureAwait(false);
            return Results.Ok(new { results });
        }
        catch (OAuthTokenException exception)
        {
            return Results.BadRequest(OpenAiApiErrorResponse.Create(exception.Message, exception.Code, "invalid_request"));
        }
        catch (ArgumentException)
        {
            return Results.BadRequest(OpenAiApiErrorResponse.Create(
                "The WorkBuddy model test request is invalid.",
                "oauth_test_keys_invalid",
                "invalid_request"));
        }
    }
    private static async Task<bool> RejectNonLoopbackAsync(HttpContext context)
    {
        if (context.Connection.RemoteIpAddress is null || !System.Net.IPAddress.IsLoopback(context.Connection.RemoteIpAddress))
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            await context.Response.WriteAsync("Forbidden").ConfigureAwait(false);
            return true;
        }

        return false;
    }
}
