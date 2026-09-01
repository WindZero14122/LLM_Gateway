using System.Reflection;

namespace LLMGateway.Server;

public static class GatewayMetadataEndpoints
{
    public static IEndpointRouteBuilder MapGatewayMetadataEndpoints(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet("/", () => Results.Ok(new
        {
            name = "LLM Gateway",
            api = "OpenAI Compatible",
            version = Assembly.GetExecutingAssembly().GetName().Version?.ToString(3) ?? "0.1.0"
        }));

        endpoints.MapGet("/healthz", () => Results.Ok(new { status = "ok" }));
        return endpoints;
    }
}