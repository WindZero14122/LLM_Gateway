using LLMGateway.Core;
using LLMGateway.Infrastructure.Persistence;
using LLMGateway.Server.Testing;

namespace LLMGateway.Server.OAuth;

/// <summary>Loopback-only management endpoints for Antigravity OAuth login and model discovery.</summary>
public static class AntigravityOAuthEndpoints
{
    public static IEndpointRouteBuilder MapAntigravityOAuthEndpoints(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet("/admin/oauth/antigravity/status", GetStatusAsync);
        endpoints.MapGet("/admin/oauth/antigravity/models", GetModelsAsync);
        endpoints.MapPost("/admin/oauth/antigravity/test", TestModelAsync);
        endpoints.MapPost("/admin/oauth/antigravity/browser/start", StartBrowserLoginAsync);
        endpoints.MapGet("/admin/oauth/antigravity/browser/{transactionId}", GetBrowserLoginStatusAsync);
        endpoints.MapDelete("/admin/oauth/antigravity/browser/{transactionId}", CancelBrowserLoginAsync);
        return endpoints;
    }

    private static async Task<IResult> GetStatusAsync(
        HttpContext context,
        GatewayAuthenticator authenticator,
        IStoredGatewayConfigurationRepository configuration,
        IOAuthCredentialRepository credentials,
        IOAuthTokenCoordinator tokenCoordinator,
        CancellationToken cancellationToken)
    {
        if (await RejectNonLoopbackAsync(context).ConfigureAwait(false) ||
            await GatewayEndpointAuthentication.TryAuthenticateLocalApiKeyAsync(context, authenticator).ConfigureAwait(false))
        {
            return Results.Empty;
        }

        var providerId = context.Request.Query["providerId"].ToString();
        var snapshot = await configuration.LoadAsync(cancellationToken).ConfigureAwait(false);
        var provider = FindProvider(snapshot.Providers, providerId);
        if (provider is null)
        {
            return Results.NotFound(OpenAiApiErrorResponse.Create(
                "An enabled Antigravity OAuth provider is not configured.",
                "oauth_provider_missing",
                "invalid_request"));
        }

        var account = await credentials.FindAccountAsync(provider.Id, cancellationToken).ConfigureAwait(false);
        if (account is null || account.Kind != OAuthProviderKind.Antigravity ||
            !string.Equals(account.ProviderId, provider.Id, StringComparison.OrdinalIgnoreCase))
        {
            return Results.Ok(new { connected = false, status = "login_required" });
        }

        try
        {
            _ = await tokenCoordinator.AcquireAsync(account.Id, cancellationToken).ConfigureAwait(false);
            return Results.Ok(new
            {
                connected = true,
                status = account.State.ToString().ToLowerInvariant(),
                accountId = account.Id,
                displayName = account.EffectiveDisplayName,
                email = account.Email,
                expiresAtUtc = account.ExpiresAtUtc
            });
        }
        catch (OAuthTokenException exception)
        {
            return Results.Ok(new
            {
                connected = false,
                status = account.State.ToString().ToLowerInvariant(),
                errorCode = exception.Code,
                displayName = account.EffectiveDisplayName,
                email = account.Email
            });
        }
        catch (HttpRequestException)
        {
            return Results.Json(OpenAiApiErrorResponse.Create(
                "The Antigravity OAuth account could not be reached.",
                "oauth_provider_unreachable",
                "server_error"), statusCode: StatusCodes.Status503ServiceUnavailable);
        }
    }

    private static async Task<IResult> GetModelsAsync(
        HttpContext context,
        GatewayAuthenticator authenticator,
        IStoredGatewayConfigurationRepository configuration,
        IOAuthCredentialRepository credentials,
        IOAuthTokenCoordinator tokenCoordinator,
        IEnumerable<IOAuthProvider> oauthProviders,
        CancellationToken cancellationToken)
    {
        if (await RejectNonLoopbackAsync(context).ConfigureAwait(false) ||
            await GatewayEndpointAuthentication.TryAuthenticateLocalApiKeyAsync(context, authenticator).ConfigureAwait(false))
        {
            return Results.Empty;
        }

        var requestedProviderId = context.Request.Query["providerId"].ToString();
        var snapshot = await configuration.LoadAsync(cancellationToken).ConfigureAwait(false);
        var provider = FindProvider(snapshot.Providers, requestedProviderId);
        if (provider is null)
        {
            return Results.NotFound(OpenAiApiErrorResponse.Create(
                "An enabled Antigravity OAuth provider is not configured.",
                "oauth_provider_missing",
                "invalid_request"));
        }

        var account = await credentials.FindAccountAsync(provider.Id, cancellationToken).ConfigureAwait(false);
        if (account is null || account.Kind != OAuthProviderKind.Antigravity ||
            !string.Equals(account.ProviderId, provider.Id, StringComparison.OrdinalIgnoreCase))
        {
            return Results.NotFound(OpenAiApiErrorResponse.Create(
                "The Antigravity OAuth account has not completed login.",
                "oauth_account_missing",
                "invalid_request"));
        }

        var oauthProvider = oauthProviders.FirstOrDefault(candidate => candidate.Kind == OAuthProviderKind.Antigravity);
        if (oauthProvider is null)
        {
            return Results.BadRequest(OpenAiApiErrorResponse.Create(
                "The Antigravity OAuth provider is not registered.",
                "oauth_provider_unsupported",
                "invalid_request"));
        }

        try
        {
            var lease = await tokenCoordinator.AcquireAsync(account.Id, cancellationToken).ConfigureAwait(false);
            var identity = new OAuthIdentity(account.SubjectId ?? account.Id, account.Email, account.DisplayName, account.Id);
            var discovered = await oauthProvider.DiscoverModelsAsync(
                new OAuthAccountContext(account.Id, identity, lease.AccessToken, lease.Metadata),
                cancellationToken).ConfigureAwait(false);
            return Results.Ok(new
            {
                models = discovered.Select(model => new
                {
                    id = model.UpstreamModelId,
                    displayName = model.DisplayName,
                    reasoningEfforts = model.ReasoningEfforts?.Select(static effort => effort.ToString()).ToArray()
                }).ToArray()
            });
        }
        catch (OAuthTokenException exception)
        {
            return Results.BadRequest(OpenAiApiErrorResponse.Create(exception.Message, exception.Code, "invalid_request"));
        }
        catch (HttpRequestException)
        {
            return Results.Json(OpenAiApiErrorResponse.Create(
                "The Antigravity model catalog could not be reached.",
                "oauth_models_unreachable",
                "server_error"), statusCode: StatusCodes.Status503ServiceUnavailable);
        }
    }

    private static async Task<IResult> TestModelAsync(
        HttpContext context,
        GatewayAuthenticator authenticator,
        GatewayCatalog catalog,
        AntigravityOAuthModelTestService testService,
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
                "The Antigravity model test request is invalid.",
                "oauth_test_request_invalid",
                "invalid_request"));
        }

        var provider = catalog.FindProviderById(request.ProviderId);
        if (provider is null || provider.Kind != ProviderKind.AntigravityOAuth || !provider.IsEnabled)
        {
            return Results.NotFound(OpenAiApiErrorResponse.Create(
                "An enabled Antigravity OAuth provider is not configured.",
                "oauth_provider_missing",
                "invalid_request"));
        }

        var model = catalog.FindById(request.ProviderModelId);
        if (model is null || !model.IsEnabled || !string.Equals(model.ProviderId, provider.Id, StringComparison.OrdinalIgnoreCase))
        {
            return Results.NotFound(OpenAiApiErrorResponse.Create(
                "The Antigravity OAuth model was not found.",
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
                "The Antigravity model test request is invalid.",
                "oauth_test_keys_invalid",
                "invalid_request"));
        }
    }

    private static async Task<IResult> StartBrowserLoginAsync(
        HttpContext context,
        GatewayAuthenticator authenticator,
        IStoredGatewayConfigurationRepository configuration,
        AntigravityOAuthLoginService loginService,
        CodexOAuthBrowserLoginSessionStore sessions,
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
                "An enabled Antigravity OAuth provider is not configured.",
                "oauth_provider_missing",
                "invalid_request"));
        }

        var provider = ToProvider(storedProvider);
        var timeout = ParseTimeout(context.Request.Query["timeoutSeconds"].ToString());
        CodexOAuthBrowserLoginSession session;
        try
        {
            session = await loginService.StartBrowserLoginAsync(provider, timeout, cancellationToken).ConfigureAwait(false);
        }
        catch (OAuthTokenException exception)
        {
            return Results.BadRequest(OpenAiApiErrorResponse.Create(exception.Message, exception.Code, "invalid_request"));
        }
        catch (HttpRequestException)
        {
            return Results.Json(OpenAiApiErrorResponse.Create(
                "The Antigravity OAuth provider could not be reached.",
                "oauth_provider_unreachable",
                "server_error"), statusCode: StatusCodes.Status503ServiceUnavailable);
        }
        catch (System.ComponentModel.Win32Exception)
        {
            return Results.Json(OpenAiApiErrorResponse.Create(
                "The system browser could not be opened.",
                "oauth_browser_unavailable",
                "server_error"), statusCode: StatusCodes.Status503ServiceUnavailable);
        }
        catch (InvalidOperationException)
        {
            return Results.Json(OpenAiApiErrorResponse.Create(
                "The Antigravity loopback callback is unavailable; verify that port 51121 is not in use.",
                "oauth_callback_unavailable",
                "server_error"), statusCode: StatusCodes.Status503ServiceUnavailable);
        }

        if (!sessions.TryAdd(session))
        {
            await session.DisposeAsync().ConfigureAwait(false);
            return Results.Conflict(OpenAiApiErrorResponse.Create(
                "A browser OAuth login transaction with the same ID already exists.",
                "oauth_login_transaction_exists",
                "invalid_request"));
        }

        var transactionId = session.Instructions.TransactionId;
        return Results.Accepted(
            $"/admin/oauth/antigravity/browser/{Uri.EscapeDataString(transactionId)}",
            new
            {
                transactionId,
                authorizationUri = session.Instructions.AuthorizationUri,
                redirectUri = session.Instructions.RedirectUri,
                expiresAtUtc = session.Instructions.ExpiresAtUtc,
                status = "pending"
            });
    }

    private static async Task<IResult> GetBrowserLoginStatusAsync(
        string transactionId,
        HttpContext context,
        GatewayAuthenticator authenticator,
        CodexOAuthBrowserLoginSessionStore sessions)
    {
        if (await RejectNonLoopbackAsync(context).ConfigureAwait(false) ||
            await GatewayEndpointAuthentication.TryAuthenticateLocalApiKeyAsync(context, authenticator).ConfigureAwait(false))
        {
            return Results.Empty;
        }

        if (!sessions.TryGet(transactionId, out var session) || session is null)
        {
            return Results.NotFound(OpenAiApiErrorResponse.Create(
                "The OAuth login transaction was not found.",
                "oauth_login_transaction_missing",
                "invalid_request"));
        }

        return Results.Ok(ReadStatus(session));
    }

    private static async Task<IResult> CancelBrowserLoginAsync(
        string transactionId,
        HttpContext context,
        GatewayAuthenticator authenticator,
        CodexOAuthBrowserLoginSessionStore sessions)
    {
        if (await RejectNonLoopbackAsync(context).ConfigureAwait(false) ||
            await GatewayEndpointAuthentication.TryAuthenticateLocalApiKeyAsync(context, authenticator).ConfigureAwait(false))
        {
            return Results.Empty;
        }

        if (!sessions.TryRemove(transactionId, out var session) || session is null)
        {
            return Results.NotFound(OpenAiApiErrorResponse.Create(
                "The OAuth login transaction was not found.",
                "oauth_login_transaction_missing",
                "invalid_request"));
        }

        session.Cancel();
        await session.DisposeAsync().ConfigureAwait(false);
        return Results.NoContent();
    }

    private static object ReadStatus(CodexOAuthBrowserLoginSession session)
    {
        if (!session.Completion.IsCompleted)
        {
            return new { transactionId = session.Instructions.TransactionId, status = "pending", expiresAtUtc = session.Instructions.ExpiresAtUtc };
        }
        if (session.Completion.Status == TaskStatus.RanToCompletion)
        {
            var account = session.Completion.Result;
            return new
            {
                transactionId = session.Instructions.TransactionId,
                status = "succeeded",
                accountId = account.Id,
                displayName = account.EffectiveDisplayName,
                email = account.Email,
                subjectId = account.SubjectId
            };
        }
        if (session.Completion.IsCanceled)
        {
            return new { transactionId = session.Instructions.TransactionId, status = "cancelled" };
        }

        var exception = session.Completion.Exception?.GetBaseException();
        return new
        {
            transactionId = session.Instructions.TransactionId,
            status = "failed",
            errorCode = exception is OAuthTokenException oauthException ? oauthException.Code : "oauth_login_failed"
        };
    }

    private static StoredProvider? FindProvider(IReadOnlyList<StoredProvider> providers, string requestedProviderId)
        => providers.FirstOrDefault(candidate => candidate.Kind == ProviderKind.AntigravityOAuth &&
            candidate.Enabled &&
            (string.IsNullOrWhiteSpace(requestedProviderId) ||
             string.Equals(candidate.Id, requestedProviderId, StringComparison.OrdinalIgnoreCase)));

    private static Provider ToProvider(StoredProvider stored)
        => new(stored.Id, stored.Name, stored.BaseUrl, stored.Kind, stored.Enabled,
            stored.TestConcurrency, stored.TimeoutSeconds, stored.Protocol);

    private static TimeSpan ParseTimeout(string raw)
        => int.TryParse(raw, out var seconds) && seconds > 0
            ? TimeSpan.FromSeconds(Math.Clamp(seconds, 30, 900))
            : TimeSpan.FromMinutes(5);

    private static async Task<bool> RejectNonLoopbackAsync(HttpContext context)
    {
        if (context.Connection.RemoteIpAddress is not { } remote || !System.Net.IPAddress.IsLoopback(remote))
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            return true;
        }

        await Task.CompletedTask.ConfigureAwait(false);
        return false;
    }
}

public sealed record AntigravityOAuthModelTestRequest(string? ProviderId, string? ProviderModelId, string[]? TestKeys);
