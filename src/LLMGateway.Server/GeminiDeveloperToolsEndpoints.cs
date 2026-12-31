using System.Net;
using LLMGateway.Infrastructure.Persistence;

namespace LLMGateway.Server;

public static class GeminiDeveloperToolsEndpoints
{
    public const string SettingKey = "gemini_developer_tools_enabled";
    public const string StatusPath = "/local/gemini-dev/status";

    public static bool IsEnabled(string? value) => value == "true";

    internal static void MapGeminiDeveloperToolsEndpoints(this WebApplication app)
    {
        app.MapGet(StatusPath, (HttpContext context, IStoredGatewayConfigurationRepository repository) =>
            GetStatusAsync(context, repository.GetAppSettingAsync));
    }

    internal static async Task<IResult> GetStatusAsync(HttpContext context,
        Func<string, CancellationToken, Task<string?>> getSetting)
    {
        context.Response.Headers.CacheControl = "no-store";
        if (context.Connection.RemoteIpAddress is not { } remote || !IPAddress.IsLoopback(remote) ||
            context.Connection.LocalIpAddress is not { } local || !IPAddress.IsLoopback(local) ||
            context.Request.Host.Host != "127.0.0.1" || context.Request.Headers.ContainsKey("Origin"))
        {
            return Results.NotFound();
        }

        var value = await getSetting(SettingKey, context.RequestAborted);
        return Results.Json(new { protocol = "llm-gateway-gemini-dev-v1", enabled = IsEnabled(value) });
    }
}
