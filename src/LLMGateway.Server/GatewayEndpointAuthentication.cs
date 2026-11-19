namespace LLMGateway.Server;

/// <summary>
/// Shared Bearer Local API Key authentication for every /v1 endpoint group so
/// the usage API is protected exactly like the OpenAI-compatible API.
/// </summary>
internal static class GatewayEndpointAuthentication
{
    /// <returns><see langword="true"/> when an error response was written.</returns>
    public static async Task<bool> TryAuthenticateAsync(HttpContext context, GatewayAuthenticator authenticator)
        => await TryAuthenticateAsync(context, authenticator, strictLocalApiKeyOnly: false).ConfigureAwait(false);

    /// <summary>Requires a Local API Key and never accepts a Codex client token.</summary>
    public static async Task<bool> TryAuthenticateLocalApiKeyAsync(HttpContext context, GatewayAuthenticator authenticator)
        => await TryAuthenticateAsync(context, authenticator, strictLocalApiKeyOnly: true).ConfigureAwait(false);

    private static async Task<bool> TryAuthenticateAsync(
        HttpContext context,
        GatewayAuthenticator authenticator,
        bool strictLocalApiKeyOnly)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(authenticator);
        var result = strictLocalApiKeyOnly
            ? await authenticator.AuthenticateLocalApiKeyAsync(context.Request, context.RequestAborted).ConfigureAwait(false)
            : await authenticator.AuthenticateAsync(context.Request, context.RequestAborted).ConfigureAwait(false);
        if (result.IsAuthenticated)
        {
            return false;
        }

        var (statusCode, message, code) = result.Status switch
        {
            GatewayAuthenticationStatus.NotInitialized =>
                (StatusCodes.Status503ServiceUnavailable, "The gateway has not been initialized with a Local API Key.", "gateway_not_initialized"),
            GatewayAuthenticationStatus.MissingKey =>
                (StatusCodes.Status401Unauthorized, "A Bearer Local API Key is required.", "local_api_key_required"),
            _ =>
                (StatusCodes.Status401Unauthorized, "The Local API Key is invalid.", "invalid_local_api_key")
        };

        context.Response.StatusCode = statusCode;
        await Results.Json(OpenAiApiErrorResponse.Create(message, code, "authentication_error"), statusCode: statusCode)
            .ExecuteAsync(context)
            .ConfigureAwait(false);
        return true;
    }
}
