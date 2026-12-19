using System.Security.Cryptography;
using LLMGateway.Core.ProjectContext;

namespace LLMGateway.Infrastructure.ProjectContext;

public sealed class ProjectContextCredentialService
{
    public const int DefaultEntropyBytes = 32;

    public (string RawKey, string KeyHash) GenerateCredential(bool unbound = false)
    {
        var entropy = RandomNumberGenerator.GetBytes(DefaultEntropyBytes);
        var base64 = Convert.ToBase64String(entropy)
            .Replace('+', '-')
            .Replace('/', '_')
            .TrimEnd('=');
        var rawKey = (unbound ? ProjectContextConstants.UnboundCredentialPrefix : ProjectContextConstants.ProjectCredentialPrefix) + base64;
        var keyHash = ComputeKeyHash(rawKey);
        return (rawKey, keyHash);
    }

    public static string ComputeKeyHash(string rawKey)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(rawKey);
        var bytes = System.Text.Encoding.UTF8.GetBytes(rawKey.Trim());
        return Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
    }

    public static bool VerifyCredential(string rawKey, string storedHash)
    {
        if (string.IsNullOrWhiteSpace(rawKey) || string.IsNullOrWhiteSpace(storedHash))
            return false;
        var computed = ComputeKeyHash(rawKey);
        return CryptographicOperations.FixedTimeEquals(
            System.Text.Encoding.UTF8.GetBytes(computed),
            System.Text.Encoding.UTF8.GetBytes(storedHash.Trim().ToLowerInvariant()));
    }
}
