using System.Security.Cryptography;
using System.Text;
using LLMGateway.Core;

namespace LLMGateway.Infrastructure;

public interface ILocalApiKeyService
{
    string GenerateKey();

    string HashKey(string apiKey);

    bool VerifyKey(string apiKey, string storedHash);
}

/// <summary>
/// Creates local gateway credentials and verifies only their SHA-256 hash.
/// Callers should show the generated value once and persist HashKey's result.
/// </summary>
public sealed class LocalApiKeyService : ILocalApiKeyService
{
    public const string Prefix = "sk-local-";
    public const int DefaultEntropyBytes = 32;
    // Kept as an accepted input marker for forward compatibility. New hashes
    // intentionally use the same lowercase 64-hex format as Core.LocalApiKey.
    public const string HashPrefix = "sha256:";

    private readonly int _entropyBytes;

    public LocalApiKeyService(int entropyBytes = DefaultEntropyBytes)
    {
        if (entropyBytes < 16)
        {
            throw new ArgumentOutOfRangeException(nameof(entropyBytes), "At least 16 random bytes are required.");
        }

        _entropyBytes = entropyBytes;
    }

    public string GenerateKey() => CreateKey(_entropyBytes);

    public string Generate() => GenerateKey();

    public string HashKey(string apiKey) => Hash(apiKey);

    public string HashApiKey(string apiKey) => HashKey(apiKey);

    public bool VerifyKey(string apiKey, string storedHash) => Verify(apiKey, storedHash);

    public bool VerifyApiKey(string apiKey, string storedHash) => VerifyKey(apiKey, storedHash);

    public static string CreateKey(int entropyBytes = DefaultEntropyBytes)
    {
        if (entropyBytes < 16)
        {
            throw new ArgumentOutOfRangeException(nameof(entropyBytes), "At least 16 random bytes are required.");
        }

        var random = RandomNumberGenerator.GetBytes(entropyBytes);
        return Prefix + Base64UrlEncode(random);
    }

    public static string Hash(string apiKey)
    {
        ArgumentNullException.ThrowIfNull(apiKey);
        if (apiKey.Length == 0)
        {
            throw new ArgumentException("An API key cannot be empty.", nameof(apiKey));
        }

        var digest = SHA256.HashData(Encoding.UTF8.GetBytes(apiKey));
        return Convert.ToHexString(digest).ToLowerInvariant();
    }

    public static bool Verify(string apiKey, string storedHash)
    {
        if (string.IsNullOrEmpty(apiKey) || string.IsNullOrWhiteSpace(storedHash))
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

        byte[] expected;
        try
        {
            expected = Convert.FromHexString(encodedHash);
        }
        catch (FormatException)
        {
            return false;
        }

        var actual = SHA256.HashData(Encoding.UTF8.GetBytes(apiKey));
        return CryptographicOperations.FixedTimeEquals(actual, expected);
    }

    public static bool IsHash(string storedHash)
        => LocalApiKey.IsSecretHash(storedHash);

    private static string Base64UrlEncode(ReadOnlySpan<byte> value)
    {
        return Convert.ToBase64String(value)
            .TrimEnd('=')
            .Replace('+', '-')
            .Replace('/', '_');
    }
}

/// <summary>Hash-only helper for composition roots that do not need generation.</summary>
public static class LocalApiKeyHasher
{
    public static string Hash(string apiKey) => LocalApiKeyService.Hash(apiKey);

    public static bool Verify(string apiKey, string storedHash) => LocalApiKeyService.Verify(apiKey, storedHash);
}

/// <summary>Generator-shaped alias for <see cref="LocalApiKeyService"/>.</summary>
public sealed class LocalApiKeyGenerator
{
    private readonly LocalApiKeyService _service;

    public LocalApiKeyGenerator(int entropyBytes = LocalApiKeyService.DefaultEntropyBytes)
    {
        _service = new LocalApiKeyService(entropyBytes);
    }

    public string Generate() => _service.GenerateKey();

    public string GenerateKey() => _service.GenerateKey();
}
