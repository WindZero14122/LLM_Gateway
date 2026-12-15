using LLMGateway.Core;
using LLMGateway.Server.OAuth;

namespace LLMGateway.Server;

public static class OpenAiGatewayEndpoints
{
    public static IEndpointRouteBuilder MapOpenAiGatewayEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var api = endpoints.MapGroup("/v1");
        api.MapGet("/models", GetModelsAsync);
        api.MapPost("/chat/completions", PostChatCompletionsAsync);
        return endpoints;
    }

    private static async Task GetModelsAsync(
        HttpContext context,
        GatewayAuthenticator authenticator,
        GatewayCatalog catalog,
        GatewayRuntimeConfiguration runtime,
        CodexAccountResolver accounts)
    {
        if (await GatewayEndpointAuthentication.TryAuthenticateAsync(context, authenticator).ConfigureAwait(false))
        {
            return;
        }

        IEnumerable<ExposedModel> entries;
        if (runtime.CodexConnectionMode == CodexConnectionMode.Statistics &&
            CodexClientToken.GetAuthenticated(context) is { } token)
        {
            entries = (await CodexStatisticsCatalog.BuildAsync(runtime.CurrentSnapshot.Catalog, accounts,
                token, context.RequestAborted, context.RequestServices.GetService<ICodexStatisticsModelDiscovery>(),
                CodexStatisticsCatalog.ReadClientVersion(context)).ConfigureAwait(false)).Select(entry => entry.Exposed);
        }
        else
        {
            entries = catalog.GetEnabledModels();
        }
        var models = entries
            .Select(model => new
            {
                id = model.PublicModelId,
                @object = "model",
                created = 0,
                owned_by = "llm-gateway"
            });
        await Results.Json(new { @object = "list", data = models }).ExecuteAsync(context).ConfigureAwait(false);
    }

    private static async Task PostChatCompletionsAsync(
        HttpContext context,
        GatewayAuthenticator authenticator,
        ChatCompletionProxy proxy,
        GatewayRuntimeConfiguration runtime)
    {
        if (await GatewayEndpointAuthentication.TryAuthenticateAsync(context, authenticator).ConfigureAwait(false))
        {
            return;
        }

        // The legacy chat router uses the public catalog and provider-account fallback.
        // Statistics-only clients must use the exact-account Responses route instead.
        if (runtime.CodexConnectionMode == CodexConnectionMode.Statistics &&
            CodexClientToken.GetAuthenticated(context) is not null)
        {
            await Results.Json(OpenAiApiErrorResponse.Create(
                "Use /v1/responses in Codex statistics mode.", "codex_responses_required", "invalid_request_error"),
                statusCode: StatusCodes.Status403Forbidden).ExecuteAsync(context).ConfigureAwait(false);
            return;
        }

        await proxy.ForwardAsync(context).ConfigureAwait(false);
    }
}
