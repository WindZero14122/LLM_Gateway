using System.Text.Json;
using LLMGateway.Core.Search;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace LLMGateway.Server.Search;

/// <summary>
/// 统一搜索下游 HTTP 端点 (/v1/search)。
/// </summary>
public static class SearchEndpoints
{
    public static void MapSearchEndpoints(this WebApplication app)
    {
        app.MapPost("/v1/search", async (
            HttpContext context,
            GatewayRuntimeConfiguration configuration,
            GatewayAuthenticator authenticator,
            SearchExecutionService searchService,
            CancellationToken cancellationToken) =>
        {
            if (!configuration.SearchEnabled)
            {
                return Results.Json(new { error = "search_disabled", message = "Search proxy feature is disabled in settings." }, statusCode: StatusCodes.Status403Forbidden);
            }

            var authResult = await authenticator.AuthenticateAsync(context.Request, cancellationToken).ConfigureAwait(false);
            if (!authResult.IsAuthenticated)
            {
                return Results.Json(new { error = "unauthorized", message = "Valid Local API Key is required." }, statusCode: StatusCodes.Status401Unauthorized);
            }

            SearchQuery? query;
            try
            {
                query = await JsonSerializer.DeserializeAsync<SearchQuery>(context.Request.Body, cancellationToken: cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                return Results.Json(new { error = "invalid_request", message = $"Failed to parse search request body: {ex.Message}" }, statusCode: StatusCodes.Status400BadRequest);
            }

            if (query is null || string.IsNullOrWhiteSpace(query.Query))
            {
                return Results.Json(new { error = "invalid_query", message = "Field 'query' is required and cannot be empty." }, statusCode: StatusCodes.Status400BadRequest);
            }

            try
            {
                var response = await searchService.ExecuteSearchAsync(query, cancellationToken).ConfigureAwait(false);
                return Results.Ok(response);
            }
            catch (InvalidOperationException ex) when (ex.Message == "no_search_providers_available")
            {
                return Results.Json(new { error = "no_search_providers", message = "No enabled search providers are available." }, statusCode: StatusCodes.Status503ServiceUnavailable);
            }
            catch (Exception ex)
            {
                return Results.Json(new { error = "search_failed", message = ex.Message }, statusCode: StatusCodes.Status502BadGateway);
            }
        });

        app.MapGet("/v1/search", async (
            HttpContext context,
            string? q,
            int? count,
            string? time_range,
            GatewayRuntimeConfiguration configuration,
            GatewayAuthenticator authenticator,
            SearchExecutionService searchService,
            CancellationToken cancellationToken) =>
        {
            if (!configuration.SearchEnabled)
            {
                return Results.Json(new { error = "search_disabled", message = "Search proxy feature is disabled in settings." }, statusCode: StatusCodes.Status403Forbidden);
            }

            var authResult = await authenticator.AuthenticateAsync(context.Request, cancellationToken).ConfigureAwait(false);
            if (!authResult.IsAuthenticated)
            {
                return Results.Json(new { error = "unauthorized", message = "Valid Local API Key is required." }, statusCode: StatusCodes.Status401Unauthorized);
            }

            if (string.IsNullOrWhiteSpace(q))
            {
                return Results.Json(new { error = "invalid_query", message = "Query parameter 'q' is required." }, statusCode: StatusCodes.Status400BadRequest);
            }

            var query = new SearchQuery(q, MaxResults: count is > 0 ? count.Value : 5, TimeRange: time_range);

            try
            {
                var response = await searchService.ExecuteSearchAsync(query, cancellationToken).ConfigureAwait(false);
                return Results.Ok(response);
            }
            catch (InvalidOperationException ex) when (ex.Message == "no_search_providers_available")
            {
                return Results.Json(new { error = "no_search_providers", message = "No enabled search providers are available." }, statusCode: StatusCodes.Status503ServiceUnavailable);
            }
            catch (Exception ex)
            {
                return Results.Json(new { error = "search_failed", message = ex.Message }, statusCode: StatusCodes.Status502BadGateway);
            }
        });
    }
}
