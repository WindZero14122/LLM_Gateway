using System.Reflection;

namespace LLMGateway.App;

internal static class MicrosoftToDoClientConfiguration
{
    private const string ClientIdMetadataKey = "LLMGateway.MicrosoftToDo.ClientId";

    public static string DefaultClientId { get; } =
        typeof(App).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
            .FirstOrDefault(attribute => string.Equals(attribute.Key, ClientIdMetadataKey, StringComparison.Ordinal))
            ?.Value?.Trim() ?? string.Empty;
}
