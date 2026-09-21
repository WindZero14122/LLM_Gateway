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
            version = Assembly.GetEntryAssembly()?.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
                      ?? Assembly.GetExecutingAssembly().GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
                      ?? "unknown"
        }));

        endpoints.MapGet("/healthz", () => Results.Ok(new { status = "ok" }));
        return endpoints;
    }
}