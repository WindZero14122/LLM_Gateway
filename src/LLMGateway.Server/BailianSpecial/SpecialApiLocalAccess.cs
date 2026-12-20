using LLMGateway.Infrastructure.Persistence;

namespace LLMGateway.Server;

/// <summary>Revalidates the already authenticated local caller before a specialized upstream request.</summary>
internal static class SpecialApiLocalAccess
{
    internal static StoredLocalApiKey? FindEnabledKey(IEnumerable<StoredLocalApiKey> keys,
        GatewayAuthenticationPartition? partition)
    {
        if (partition is not { IsLocalApiKey: true }) return null;
        return keys.FirstOrDefault(key => key.Enabled &&
            GatewayAuthenticationPartition.ForLocalApiKey(key.Id) == partition);
    }

    internal static bool IsSameEnabledKey(IEnumerable<StoredLocalApiKey> keys,
        GatewayAuthenticationPartition? partition, StoredLocalApiKey original)
        => FindEnabledKey(keys, partition) is { } current &&
            string.Equals(current.KeyHash, original.KeyHash, StringComparison.Ordinal);

    internal static bool IsCanonicalId(string? value)
        => value is { Length: > 0 and <= 128 } && !value.Any(static c => char.IsControl(c) || char.IsWhiteSpace(c));
}
