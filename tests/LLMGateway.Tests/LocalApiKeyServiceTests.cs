using LLMGateway.Infrastructure;
using LLMGateway.Core;

namespace LLMGateway.Tests;

public sealed class LocalApiKeyServiceTests
{
    [Fact]
    public void Generated_local_key_is_high_entropy_and_verified_by_its_hash()
    {
        var service = new LocalApiKeyService();
        var key = service.GenerateKey();
        var hash = service.HashKey(key);

        Assert.StartsWith(LocalApiKeyService.Prefix, key, StringComparison.Ordinal);
        Assert.Matches("^[0-9a-f]{64}$", hash);
        Assert.True(service.VerifyKey(key, hash));
        Assert.False(service.VerifyKey(key + "x", hash));
    }

    [Fact]
    public void Domain_local_api_key_rejects_non_sha256_secret_values()
    {
        Assert.Throws<ArgumentException>(() => new LocalApiKey("key-1", "Desktop", "plaintext"));

        var hash = LocalApiKey.ComputeSecretHash("sk-local-test");
        var imported = new LocalApiKey("key-1", "Desktop", LocalApiKey.HashPrefix + hash.ToUpperInvariant());
        Assert.Equal(hash, imported.SecretHash);
        Assert.True(imported.MatchesSecret("sk-local-test"));
    }

    [Fact]
    public void Dpapi_recovery_value_round_trips_without_plaintext_storage()
    {
        var protector = new WindowsDpapiSecretProtector();
        const string rawKey = "sk-local-test";

        var protectedValue = protector.Protect(rawKey);

        Assert.StartsWith(WindowsDpapiSecretProtector.EnvelopePrefix, protectedValue, StringComparison.Ordinal);
        Assert.DoesNotContain(rawKey, protectedValue, StringComparison.Ordinal);
        Assert.Equal(rawKey, protector.Unprotect(protectedValue));
    }
}
