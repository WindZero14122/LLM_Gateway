using LLMGateway.Infrastructure.Sync;
using System.Security.Cryptography;
using Xunit;

namespace LLMGateway.Tests;

public class SyncVaultCryptoTests
{
    [Fact]
    public void CreateVault_And_UnlockDataKey_MatchesKey()
    {
        var spaceId = "test-space-123";
        var password = "SuperSecretPassword123!";

        var vault = SyncVaultCrypto.CreateVault(spaceId, password);
        Assert.NotNull(vault);
        Assert.Equal(spaceId, vault.SpaceId);

        var dataKey = SyncVaultCrypto.UnlockDataKey(vault, password);
        Assert.NotNull(dataKey);
        Assert.Equal(32, dataKey.Length);
    }

    [Fact]
    public void UnlockDataKey_WrongPassword_ThrowsCryptographicException()
    {
        var spaceId = "test-space-123";
        var vault = SyncVaultCrypto.CreateVault(spaceId, "PasswordA");

        Assert.ThrowsAny<CryptographicException>(() => SyncVaultCrypto.UnlockDataKey(vault, "PasswordB"));
    }

    [Fact]
    public void EncryptDecrypt_RoundTrip_PreservesData()
    {
        var key = RandomNumberGenerator.GetBytes(32);
        var original = System.Text.Encoding.UTF8.GetBytes("Hello, LLM Gateway WebDAV Sync!");

        var encrypted = SyncVaultCrypto.EncryptBytes(original, key);
        var decrypted = SyncVaultCrypto.DecryptBytes(encrypted, key);

        Assert.Equal(original, decrypted);
    }
}
