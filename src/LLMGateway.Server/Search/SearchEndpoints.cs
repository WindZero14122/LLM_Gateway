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
        // DSH 内置 dsh-web-search-deepseek 会把 baseURL 自动拼接为 /messages。
        // 此入口只做 Anthropic Messages <-> 统一搜索协议转换，不复制调度逻辑。
        app.MapPost("/v1/search/messages", async (
            HttpContext context,
            GatewayRuntimeConfiguration configuration,
            GatewayAuthenticator authenticator,
            SearchExecutionService searchService,
            CancellationToken cancellationToken) =>
        {
            if (!configuration.SearchEnabled)
            {
                return Results.Json(new { type = "error", error = new { type = "search_disabled", message = "Search proxy feature is disabled in settings." } }, statusCode: StatusCodes.Status403Forbidden);
            }

            var authResult = await authenticator.AuthenticateSearchCompatibilityAsync(context.Request, cancellationToken).ConfigureAwait(false);
            if (!authResult.IsAuthenticated)
            {
                return Results.Json(new { type = "error", error = new { type = "unauthorized", message = "Valid Local API Key is required." } }, statusCode: StatusCodes.Status401Unauthorized);
            }

            JsonElement requestBody;
            try
            {
                requestBody = await JsonSerializer.DeserializeAsync<JsonElement>(context.Request.Body, cancellationToken: cancellationToken).ConfigureAwait(false);
            }
            catch (JsonException)
            {
                return Results.Json(new { type = "error", error = new { type = "invalid_request", message = "Request body is not valid JSON." } }, statusCode: StatusCodes.Status400BadRequest);
            }

            SearchQuery query;
            try
            {
                query = AnthropicSearchCompatibility.ParseRequest(requestBody);
            }
            catch (ArgumentException ex)
            {
                return Results.Json(new { type = "error", error = new { type = "invalid_query", message = ex.Message } }, statusCode: StatusCodes.Status400BadRequest);
            }
            catch (InvalidDataException ex)
            {
                return Results.Json(new { type = "error", error = new { type = "invalid_request", message = ex.Message } }, statusCode: StatusCodes.Status400BadRequest);
            }

            try
            {
                var response = await searchService.ExecuteSearchAsync(query, cancellationToken, SearchRequestChannel.Messages).ConfigureAwait(false);
                var anthropic = AnthropicSearchCompatibility.CreateResponse(
                    response,
                    requestBody.TryGetProperty("model", out var model) && model.ValueKind == JsonValueKind.String ? model.GetString() : null);
                return Results.Json(anthropic, statusCode: StatusCodes.Status200OK);
            }
            catch (InvalidOperationException ex) when (ex.Message == "no_search_providers_available")
            {
                return Results.Json(new { type = "error", error = new { type = "no_search_providers", message = "No enabled search providers are available." } }, statusCode: StatusCodes.Status503ServiceUnavailable);
            }
            catch (TimeoutException)
            {
                return Results.Json(new { type = "error", error = new { type = "search_timeout", message = "Search upstream timed out." } }, statusCode: StatusCodes.Status504GatewayTimeout);
            }
            catch (InvalidOperationException ex) when (ex.Message == "search_rate_limited")
            {
                return Results.Json(new { type = "error", error = new { type = "search_rate_limited", message = "Search provider request limits were reached." } }, statusCode: StatusCodes.Status429TooManyRequests);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception exception)
            {
                context.RequestServices.GetRequiredService<ILoggerFactory>()
                    .CreateLogger("LLMGateway.Server.Search")
                    .LogWarning("Search compatibility request failed with {ExceptionType}.", exception.GetType().Name);
                return Results.Json(new { type = "error", error = new { type = "search_failed", message = "The search upstream request failed." } }, statusCode: StatusCodes.Status502BadGateway);
            }
        });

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
            catch (JsonException)
            {
                return Results.Json(new { error = "invalid_request", message = "Request body is not valid JSON." }, statusCode: StatusCodes.Status400BadRequest);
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
            catch (InvalidOperationException ex) when (ex.Message == "search_rate_limited")
            {
                return Results.Json(new { error = "search_rate_limited", message = "Search provider request limits were reached." }, statusCode: StatusCodes.Status429TooManyRequests);
            }
            catch (TimeoutException)
            {
                return Results.Json(new { error = "search_timeout", message = "Search upstream timed out." }, statusCode: StatusCodes.Status504GatewayTimeout);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception exception)
            {
                context.RequestServices.GetRequiredService<ILoggerFactory>()
                    .CreateLogger("LLMGateway.Server.Search")
                    .LogWarning("Search request failed with {ExceptionType}.", exception.GetType().Name);
                return Results.Json(new { error = "search_failed", message = "The search upstream request failed." }, statusCode: StatusCodes.Status502BadGateway);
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
            catch (InvalidOperationException ex) when (ex.Message == "search_rate_limited")
            {
                return Results.Json(new { error = "search_rate_limited", message = "Search provider request limits were reached." }, statusCode: StatusCodes.Status429TooManyRequests);
            }
            catch (TimeoutException)
            {
                return Results.Json(new { error = "search_timeout", message = "Search upstream timed out." }, statusCode: StatusCodes.Status504GatewayTimeout);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception exception)
            {
                context.RequestServices.GetRequiredService<ILoggerFactory>()
                    .CreateLogger("LLMGateway.Server.Search")
                    .LogWarning("Search request failed with {ExceptionType}.", exception.GetType().Name);
                return Results.Json(new { error = "search_failed", message = "The search upstream request failed." }, statusCode: StatusCodes.Status502BadGateway);
            }
        });
    }
}
