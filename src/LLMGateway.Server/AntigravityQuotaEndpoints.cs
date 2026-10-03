using System.Net;
using LLMGateway.Providers.Antigravity;

namespace LLMGateway.Server;

public static class AntigravityQuotaEndpoints
{
    public static IEndpointRouteBuilder MapAntigravityQuotaEndpoints(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet("/admin/oauth/antigravity/quota", GetQuotaAsync);
        return endpoints;
    }

    private static async Task<IResult> GetQuotaAsync(
        HttpContext context,
        GatewayAuthenticator authenticator,
        AntigravityQuotaService service,
        CancellationToken cancellationToken)
    {
        if (!IsLoopback(context))
        {
            return Error(StatusCodes.Status403Forbidden, "antigravity_quota_loopback_only", "Antigravity quota management is limited to loopback clients.");
        }

        if (await GatewayEndpointAuthentication.TryAuthenticateAsync(context, authenticator).ConfigureAwait(false))
        {
            return Results.Empty;
        }

        try
        {
            var snapshot = await service.ReadAsync(cancellationToken).ConfigureAwait(false);
            return Results.Ok(snapshot);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return Results.Empty;
        }
        catch (AntigravityCliQuotaException exception)
        {
            var statusCode = exception.Code switch
            {
                "antigravity_cli_timeout" => StatusCodes.Status504GatewayTimeout,
                "antigravity_cli_failed" or "antigravity_cli_output_too_large" or "antigravity_cli_response_invalid" => StatusCodes.Status502BadGateway,
                _ => StatusCodes.Status400BadRequest
            };
            return Error(statusCode, exception.Code, exception.Message);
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
