namespace LLMGateway.Providers.Protocols;

/// <summary>
/// Helpers to format and normalize Responses tool call and tool item identifiers.
/// </summary>
public static class ResponsesToolItemIdentity
{
    public const string FunctionCallPrefix = "fc_";
    public const string CustomToolCallPrefix = "ctc_";

    public static string CreateItemId(string? type)
    {
        var prefix = string.Equals(type, "custom_tool_call", StringComparison.OrdinalIgnoreCase)
            ? CustomToolCallPrefix
            : FunctionCallPrefix;
        return prefix + Guid.NewGuid().ToString("N");
    }

    public static string NormalizeSuppliedItemId(string? type, string? id, string? callId = null)
    {
        var isCustom = string.Equals(type, "custom_tool_call", StringComparison.OrdinalIgnoreCase);
        var expectedPrefix = isCustom ? CustomToolCallPrefix : FunctionCallPrefix;

        if (!string.IsNullOrWhiteSpace(id) && id.StartsWith(expectedPrefix, StringComparison.Ordinal))
        {
            return id;
        }

        var seed = !string.IsNullOrWhiteSpace(callId) ? callId : id;
        if (string.IsNullOrWhiteSpace(seed))
        {
            return CreateItemId(type);
        }

        using var sha = System.Security.Cryptography.SHA256.Create();
        var hash = Convert.ToHexString(sha.ComputeHash(System.Text.Encoding.UTF8.GetBytes(seed)));
        return expectedPrefix + hash[..16].ToLowerInvariant();
    }
}
