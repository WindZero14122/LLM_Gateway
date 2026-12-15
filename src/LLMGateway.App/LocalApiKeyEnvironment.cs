namespace LLMGateway.App;

internal enum LocalApiKeyEnvironmentResult { Saved, AlreadySaved, NameOccupied, InvalidVariableName, InvalidKey, WriteNotVerified }

internal static class LocalApiKeyEnvironment
{
    internal const string DefaultName = "LLM_GATEWAY_API_KEY";

    internal static string NormalizeName(string? name) => (name ?? "").Trim().ToUpperInvariant();

    internal static LocalApiKeyEnvironmentResult Save(
        string? name,
        string rawKey,
        Func<string, string?> readUserVariable,
        Action<string, string> writeUserVariable)
    {
        var normalized = NormalizeName(name);
        if (normalized.Length is < 9 or > 64 || normalized[0] is < 'A' or > 'Z' ||
            !normalized.EndsWith("_API_KEY", StringComparison.Ordinal) ||
            normalized.Any(c => !char.IsAsciiLetterOrDigit(c) && c != '_'))
            return LocalApiKeyEnvironmentResult.InvalidVariableName;
        if (!rawKey.StartsWith(LLMGateway.Infrastructure.LocalApiKeyService.Prefix, StringComparison.Ordinal) ||
            rawKey.Length <= LLMGateway.Infrastructure.LocalApiKeyService.Prefix.Length ||
            rawKey.Any(c => char.IsWhiteSpace(c) || char.IsControl(c)))
            return LocalApiKeyEnvironmentResult.InvalidKey;

        var current = readUserVariable(normalized);
        if (string.Equals(current, rawKey, StringComparison.Ordinal))
            return LocalApiKeyEnvironmentResult.AlreadySaved;
        if (current is not null)
            return LocalApiKeyEnvironmentResult.NameOccupied;

        writeUserVariable(normalized, rawKey);
        return string.Equals(readUserVariable(normalized), rawKey, StringComparison.Ordinal)
            ? LocalApiKeyEnvironmentResult.Saved : LocalApiKeyEnvironmentResult.WriteNotVerified;
    }
}
