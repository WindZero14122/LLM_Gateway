using LLMGateway.Core;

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
        GatewayCatalog catalog)
    {
        if (await GatewayEndpointAuthentication.TryAuthenticateAsync(context, authenticator).ConfigureAwait(false))
        {
            return;
        }

        var models = catalog.GetEnabledModels()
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
        ChatCompletionProxy proxy)
    {
        if (await GatewayEndpointAuthentication.TryAuthenticateAsync(context, authenticator).ConfigureAwait(false))
        {
            return;
        }

        await proxy.ForwardAsync(context).ConfigureAwait(false);
    }
}
