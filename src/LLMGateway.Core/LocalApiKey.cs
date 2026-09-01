using System.Security.Cryptography;
using System.Text;

namespace LLMGateway.Core;

/// <summary>
/// A local API key identity. The raw secret is never retained by the domain
/// object; callers can create one from a secret or provide a precomputed hash.
/// </summary>
public sealed record LocalApiKey
{
    /// <summary>Optional marker accepted when importing a previously persisted hash.</summary>
    public const string HashPrefix = "sha256:";

    public string Id { get; }

    public string KeyId => Id;

    public string Name { get; }

    public string SecretHash { get; }

    public string Hash => SecretHash;

    public IReadOnlySet<string> Scopes { get; }

    public bool IsEnabled { get; }

    public DateTimeOffset CreatedAt { get; }

    public DateTimeOffset? ExpiresAt { get; }

    public LocalApiKey(
        string id,
        string name,
        string secretHash,
        IEnumerable<string>? scopes = null,
        bool isEnabled = true,
        DateTimeOffset? createdAt = null,
        DateTimeOffset? expiresAt = null)
    {
        Id = DomainGuard.Required(id, nameof(id));
        Name = DomainGuard.Required(name, nameof(name));
        SecretHash = NormalizeSecretHash(secretHash);
        Scopes = new HashSet<string>((scopes ?? Array.Empty<string>())
            .Where(static scope => !string.IsNullOrWhiteSpace(scope))
            .Select(static scope => scope.Trim()), StringComparer.OrdinalIgnoreCase);
        IsEnabled = isEnabled;
        CreatedAt = createdAt ?? DateTimeOffset.UtcNow;
        if (expiresAt is { } expiry && expiry <= CreatedAt)
        {
            throw new ArgumentOutOfRangeException(nameof(expiresAt), "An API key must expire after it is created.");
        }

        ExpiresAt = expiresAt;
    }

    public static LocalApiKey Create(
        string id,
        string name,
        string rawSecret,
        IEnumerable<string>? scopes = null,
        bool isEnabled = true,
        DateTimeOffset? createdAt = null,
        DateTimeOffset? expiresAt = null)
    {
        var secret = DomainGuard.Required(rawSecret, nameof(rawSecret));
        return new LocalApiKey(
            id,
            name,
            ComputeSecretHash(secret),
            scopes,
            isEnabled,
            createdAt,
            expiresAt);
    }

    public bool IsUsableAt(DateTimeOffset? now = null)
    {
        var instant = now ?? DateTimeOffset.UtcNow;
        return IsEnabled && (ExpiresAt is null || instant < ExpiresAt.Value);
    }

    public bool CanUseScope(string scope, DateTimeOffset? now = null)
        => IsUsableAt(now)
            && (Scopes.Count == 0 || Scopes.Contains(DomainGuard.Required(scope, nameof(scope))));

    public bool MatchesSecret(string rawSecret)
    {
        var candidate = ComputeSecretHash(DomainGuard.Required(rawSecret, nameof(rawSecret)));
        var expectedBytes = Encoding.UTF8.GetBytes(SecretHash);
        var candidateBytes = Encoding.UTF8.GetBytes(candidate);
        return CryptographicOperations.FixedTimeEquals(expectedBytes, candidateBytes);
    }

    public static string ComputeSecretHash(string rawSecret)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(DomainGuard.Required(rawSecret, nameof(rawSecret))));
        return Convert.ToHexString(bytes).ToLowerInvariant();
    }

    /// <summary>
    /// Returns whether a persisted value is a SHA-256 digest encoded as
    /// hexadecimal. The historical <c>sha256:</c> marker is accepted on
    /// import, but the domain object always stores the canonical 64-hex form.
    /// </summary>
    public static bool IsSecretHash(string? storedHash)
    {
        if (string.IsNullOrWhiteSpace(storedHash))
        {
            return false;
        }

        var encodedHash = storedHash.StartsWith(HashPrefix, StringComparison.OrdinalIgnoreCase)
            ? storedHash[HashPrefix.Length..]
            : storedHash;
        if (encodedHash.Length != SHA256.HashSizeInBytes * 2)
        {
            return false;
        }

        try
        {
            _ = Convert.FromHexString(encodedHash);
            return true;
        }
        catch (FormatException)
        {
            return false;
        }
    }

    private static string NormalizeSecretHash(string secretHash)
    {
        var required = DomainGuard.Required(secretHash, nameof(secretHash));
        if (!IsSecretHash(required))
        {
            throw new ArgumentException("The local API key secret must be a SHA-256 hash.", nameof(secretHash));
        }

        var encodedHash = required.StartsWith(HashPrefix, StringComparison.OrdinalIgnoreCase)
            ? required[HashPrefix.Length..]
            : required;
        return encodedHash.ToLowerInvariant();
    }
}
