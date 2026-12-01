namespace LLMGateway.Core;

public enum ProviderCredentialStrategy
{
    LegacySingle = 0,
    PrimaryBackup = 1,
    RoundRobin = 2
}

public static class ProviderCredentialEndpoint
{
    public static bool Matches(string first, string second)
        => string.Equals(Normalize(first), Normalize(second), StringComparison.Ordinal);

    private static string Normalize(string endpoint)
        => (Uri.TryCreate(endpoint.Trim(), UriKind.Absolute, out var uri) ? uri.AbsoluteUri : endpoint.Trim()).TrimEnd('/');
}
