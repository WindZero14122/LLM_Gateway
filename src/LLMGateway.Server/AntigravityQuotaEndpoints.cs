using System.Net;
using LLMGateway.Core;
using LLMGateway.Providers.Antigravity;
using LLMGateway.Server.OAuth;

namespace LLMGateway.Server;

public static class AntigravityQuotaEndpoints
{
    private static readonly TimeSpan RequestDeadline = TimeSpan.FromSeconds(20);

    public static IEndpointRouteBuilder MapAntigravityQuotaEndpoints(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet("/admin/oauth/antigravity/usage", GetUsageAsync);
        endpoints.MapGet("/admin/oauth/antigravity/quota-estimate", GetEstimateAsync);
        endpoints.MapGet("/admin/oauth/antigravity/quota", () => Results.Json(
            OpenAiApiErrorResponse.Create("The CLI quota endpoint has been retired. Use the Antigravity OAuth usage endpoint.",
                "antigravity_quota_endpoint_retired", "invalid_request_error"),
            statusCode: StatusCodes.Status410Gone));
        return endpoints;
    }

    private static Task<IResult> GetUsageAsync(
        HttpContext context,
        GatewayAuthenticator authenticator,
        AntigravityOAuthQuotaService service,
        CancellationToken cancellationToken)
        => ExecuteAsync(context, authenticator, service, estimateOnly: false, cancellationToken);

    private static Task<IResult> GetEstimateAsync(
        HttpContext context,
        GatewayAuthenticator authenticator,
        AntigravityOAuthQuotaService service,
        CancellationToken cancellationToken)
        => ExecuteAsync(context, authenticator, service, estimateOnly: true, cancellationToken);

    private static async Task<IResult> ExecuteAsync(
        HttpContext context,
        GatewayAuthenticator authenticator,
        AntigravityOAuthQuotaService service,
        bool estimateOnly,
        CancellationToken requestCancellation)
    {
        if (!IsLoopback(context))
        {
            return Error(StatusCodes.Status403Forbidden, "antigravity_quota_loopback_only", "Antigravity quota management is limited to loopback clients.");
        }
        if (await GatewayEndpointAuthentication.TryAuthenticateLocalApiKeyAsync(context, authenticator).ConfigureAwait(false))
        {
            return Results.Empty;
        }

        var providerId = context.Request.Query["providerId"].ToString();
        if (string.IsNullOrWhiteSpace(providerId))
        {
            return Error(StatusCodes.Status400BadRequest, "oauth_provider_id_required", "A providerId is required.");
        }

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(requestCancellation);
        deadline.CancelAfter(RequestDeadline);
        try
        {
            var snapshot = estimateOnly
                ? await service.EstimateLatestAsync(providerId, deadline.Token).ConfigureAwait(false)
                : await service.ReadAsync(providerId, deadline.Token).ConfigureAwait(false);
            return Results.Ok(snapshot);
        }
        catch (OperationCanceledException) when (requestCancellation.IsCancellationRequested)
        {
            return Results.Empty;
        }
        catch (OperationCanceledException)
        {
            return Error(StatusCodes.Status504GatewayTimeout, "antigravity_quota_timeout", "The Antigravity quota request timed out.");
        }
        catch (OAuthTokenException exception)
        {
            return Error(StatusCodeFor(exception.Code), exception.Code, exception.Message);
        }
        catch (AntigravityQuotaSummaryException exception)
        {
            return Error(StatusCodes.Status502BadGateway, exception.Code, exception.Message);
        }
        catch (HttpRequestException)
        {
            return Error(StatusCodes.Status503ServiceUnavailable, "antigravity_quota_unreachable", "The Antigravity quota service could not be reached.");
        }
    }

    private static int StatusCodeFor(string code)
    {
        if (code.EndsWith("_http_403", StringComparison.Ordinal)) return StatusCodes.Status403Forbidden;
        if (code.EndsWith("_http_429", StringComparison.Ordinal)) return StatusCodes.Status429TooManyRequests;
        if (code.EndsWith("_http_401", StringComparison.Ordinal)) return StatusCodes.Status502BadGateway;
        if (code.EndsWith("_http_404", StringComparison.Ordinal)) return StatusCodes.Status404NotFound;
        if (code.StartsWith("oauth_provider_missing", StringComparison.Ordinal) ||
            code.StartsWith("oauth_account_missing", StringComparison.Ordinal) ||
            code == "antigravity_quota_history_missing") return StatusCodes.Status404NotFound;
        if (code is "antigravity_account_changed" or "antigravity_account_identity_missing") return StatusCodes.Status409Conflict;
        if (code == "antigravity_project_missing") return StatusCodes.Status400BadRequest;
        if (code.Contains("invalid", StringComparison.Ordinal) || code.Contains("too_large", StringComparison.Ordinal)) return StatusCodes.Status502BadGateway;
        return StatusCodes.Status503ServiceUnavailable;
    }

    private static IResult Error(int statusCode, string code, string message)
        => Results.Json(OpenAiApiErrorResponse.Create(message, code,
            statusCode >= 500 ? "server_error" : "invalid_request_error"), statusCode: statusCode);

    private static bool IsLoopback(HttpContext context)
        => context.Connection.RemoteIpAddress is { } address && IPAddress.IsLoopback(address);
}
