using System.Globalization;
using LLMGateway.Core.Usage;

namespace LLMGateway.Server;

public static class UsageEndpoints
{
    public static IEndpointRouteBuilder MapUsageEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var api = endpoints.MapGroup("/v1/usage");
        api.MapGet("/summary", GetSummaryAsync);
        api.MapGet("/groups", GetGroupsAsync);
        return endpoints;
    }

    private static async Task GetSummaryAsync(
        HttpContext context,
        GatewayAuthenticator authenticator,
        IUsageLedger ledger,
        CancellationToken cancellationToken)
    {
        if (await GatewayEndpointAuthentication.TryAuthenticateAsync(context, authenticator).ConfigureAwait(false))
        {
            return;
        }

        if (!TryParseFrom(context.Request.Query["from"].ToString(), out var from))
        {
            await WriteErrorAsync(context, StatusCodes.Status400BadRequest, "The from query parameter must be an ISO-8601 date/time.", "invalid_from", "from").ConfigureAwait(false);
            return;
        }

        var providerId = context.Request.Query["providerId"].ToString();
        var providerModelId = context.Request.Query["providerModelId"].ToString();
        var summary = await ledger.GetSummaryAsync(from, providerId, providerModelId, cancellationToken).ConfigureAwait(false);
        await Results.Json(new
        {
            summary.RequestCount,
            summary.SuccessfulRequestCount,
            summary.AttemptCount,
            summary.InputTokens,
            summary.CachedReadTokens,
            summary.CacheWriteTokens,
            summary.OutputTokens,
            summary.EstimatedCost,
            summary.CostCurrency,
            summary.CacheSavings,
            summary.CacheHitRate,
            summary.CacheMeasuredInputTokens,
            summary.CacheMeasuredReadTokens,
            summary.CacheMeasuredAttemptCount,
            summary.CacheMeasurementCoverage,
            summary.AverageTimeToFirstMeaningfulOutputMilliseconds,
            summary.AverageDurationMilliseconds
        }).ExecuteAsync(context).ConfigureAwait(false);
    }

    private static async Task GetGroupsAsync(
        HttpContext context,
        GatewayAuthenticator authenticator,
        IUsageLedger ledger,
        CancellationToken cancellationToken)
    {
        if (await GatewayEndpointAuthentication.TryAuthenticateAsync(context, authenticator).ConfigureAwait(false))
        {
            return;
        }

        if (!TryParseGroupBy(context.Request.Query["groupBy"].ToString(), out var groupBy))
        {
            await WriteErrorAsync(context, StatusCodes.Status400BadRequest, "The groupBy query parameter must be day, provider, providerModel, or exposedModel.", "invalid_group_by", "groupBy").ConfigureAwait(false);
            return;
        }

        if (!TryParseFrom(context.Request.Query["from"].ToString(), out var from))
        {
            await WriteErrorAsync(context, StatusCodes.Status400BadRequest, "The from query parameter must be an ISO-8601 date/time.", "invalid_from", "from").ConfigureAwait(false);
            return;
        }

        var providerId = context.Request.Query["providerId"].ToString();
        var providerModelId = context.Request.Query["providerModelId"].ToString();
        var groups = await ledger.GetGroupsAsync(groupBy, from, providerId, providerModelId, cancellationToken).ConfigureAwait(false);
        await Results.Json(new { groups = groups.Select(ToPayload).ToArray() }).ExecuteAsync(context).ConfigureAwait(false);
    }

    private static bool TryParseFrom(string? value, out DateTimeOffset? from)
    {
        from = null;
        if (string.IsNullOrWhiteSpace(value))
        {
            return true;
        }

        if (DateTimeOffset.TryParse(
                value,
                CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                out var parsed))
        {
            from = parsed;
            return true;
        }

        return false;
    }

    private static bool TryParseGroupBy(string? value, out UsageGroupBy groupBy)
    {
        switch (value?.Trim().ToLowerInvariant())
        {
            case "day":
                groupBy = UsageGroupBy.Day;
                return true;
            case "provider":
                groupBy = UsageGroupBy.Provider;
                return true;
            case "providermodel":
                groupBy = UsageGroupBy.ProviderModel;
                return true;
            case "exposedmodel":
                groupBy = UsageGroupBy.ExposedModel;
                return true;
            default:
                groupBy = UsageGroupBy.Day;
                return false;
        }
    }

    private static object ToPayload(UsageGroup group)
        => new
        {
            key = group.Key,
            requestCount = group.Summary.RequestCount,
            successfulRequestCount = group.Summary.SuccessfulRequestCount,
            attemptCount = group.Summary.AttemptCount,
            inputTokens = group.Summary.InputTokens,
            cachedReadTokens = group.Summary.CachedReadTokens,
            cacheWriteTokens = group.Summary.CacheWriteTokens,
            outputTokens = group.Summary.OutputTokens,
            estimatedCost = group.Summary.EstimatedCost,
            costCurrency = group.Summary.CostCurrency,
            cacheSavings = group.Summary.CacheSavings,
            cacheHitRate = group.Summary.CacheHitRate,
            cacheMeasuredInputTokens = group.Summary.CacheMeasuredInputTokens,
            cacheMeasuredReadTokens = group.Summary.CacheMeasuredReadTokens,
            cacheMeasuredAttemptCount = group.Summary.CacheMeasuredAttemptCount,
            cacheMeasurementCoverage = group.Summary.CacheMeasurementCoverage,
            averageTimeToFirstMeaningfulOutputMilliseconds = group.Summary.AverageTimeToFirstMeaningfulOutputMilliseconds,
            averageDurationMilliseconds = group.Summary.AverageDurationMilliseconds
        };

    private static async Task WriteErrorAsync(HttpContext context, int statusCode, string message, string code, string? parameter = null)
    {
        context.Response.StatusCode = statusCode;
        await Results.Json(OpenAiApiErrorResponse.Create(message, code, param: parameter), statusCode: statusCode)
            .ExecuteAsync(context)
            .ConfigureAwait(false);
    }
}
