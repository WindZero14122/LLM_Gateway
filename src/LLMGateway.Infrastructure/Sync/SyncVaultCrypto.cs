using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace LLMGateway.Infrastructure.Sync;

public sealed record VaultHeader(
    int Version,
    string SpaceId,
    string KdfSaltBase64,
    int KdfIterations,
    string WrappedDataKeyBase64);

public sealed class SyncVaultCrypto
{
    private const int KeySize = 32; // 256 bits
    private const int NonceSize = 12; // 96 bits
    private const int TagSize = 16; // 128 bits
    internal const int EncryptedPayloadOverheadBytes = NonceSize + TagSize;
    private const int SaltSize = 32;
    private const int Iterations = 600_000;
    private const int MinimumKdfIterations = 100_000;
    private const int MaximumKdfIterations = 2_000_000;

    public static VaultHeader CreateVault(string spaceId, string passphrase)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(spaceId);
        ArgumentException.ThrowIfNullOrWhiteSpace(passphrase);

        var salt = RandomNumberGenerator.GetBytes(SaltSize);
        var derivedKey = Rfc2898DeriveBytes.Pbkdf2(
            Encoding.UTF8.GetBytes(passphrase),
            salt,
            Iterations,
            HashAlgorithmName.SHA256,
            KeySize);

        var dataKey = RandomNumberGenerator.GetBytes(KeySize);
        var wrappedKey = EncryptBytes(dataKey, derivedKey, Encoding.UTF8.GetBytes(spaceId));

        return new VaultHeader(
            1,
            spaceId,
            Convert.ToBase64String(salt),
            Iterations,
            Convert.ToBase64String(wrappedKey));
    }

    public static byte[] UnlockDataKey(VaultHeader header, string passphrase)
    {
        ArgumentNullException.ThrowIfNull(header);
        ArgumentException.ThrowIfNullOrWhiteSpace(passphrase);
        if (header.Version != 1 || header.KdfIterations is < MinimumKdfIterations or > MaximumKdfIterations)
        {
            throw new CryptographicException("Unsupported or invalid sync vault parameters.");
        }

        var salt = Convert.FromBase64String(header.KdfSaltBase64);
        if (salt.Length != SaltSize) throw new CryptographicException("Invalid sync vault KDF salt length.");
        var derivedKey = Rfc2898DeriveBytes.Pbkdf2(
            Encoding.UTF8.GetBytes(passphrase),
            salt,
            header.KdfIterations,
            HashAlgorithmName.SHA256,
            KeySize);

        var wrappedBytes = Convert.FromBase64String(header.WrappedDataKeyBase64);
        if (wrappedBytes.Length != NonceSize + TagSize + KeySize) throw new CryptographicException("Invalid wrapped data key length.");
        var dataKey = DecryptBytes(wrappedBytes, derivedKey, Encoding.UTF8.GetBytes(header.SpaceId));
        if (dataKey.Length != KeySize) throw new CryptographicException("Invalid data key length.");
        return dataKey;
    }

    public static byte[] EncryptBytes(byte[] plaintext, byte[] key, byte[]? associatedData = null)
    {
        ArgumentNullException.ThrowIfNull(plaintext);
        ArgumentNullException.ThrowIfNull(key);

        var nonce = RandomNumberGenerator.GetBytes(NonceSize);
        var ciphertext = new byte[plaintext.Length];
        var tag = new byte[TagSize];

        using var aesGcm = new AesGcm(key, TagSize);
        aesGcm.Encrypt(nonce, plaintext, ciphertext, tag, associatedData);

        var result = new byte[NonceSize + TagSize + ciphertext.Length];
        Buffer.BlockCopy(nonce, 0, result, 0, NonceSize);
        Buffer.BlockCopy(tag, 0, result, NonceSize, TagSize);
        Buffer.BlockCopy(ciphertext, 0, result, NonceSize + TagSize, ciphertext.Length);
        return result;
    }

    public static byte[] DecryptBytes(byte[] payload, byte[] key, byte[]? associatedData = null)
    {
        ArgumentNullException.ThrowIfNull(payload);
        ArgumentNullException.ThrowIfNull(key);
        if (payload.Length < NonceSize + TagSize)
        {
            throw new CryptographicException("Ciphertext payload is too short.");
        }

        var nonce = new byte[NonceSize];
        var tag = new byte[TagSize];
        var cipherLength = payload.Length - NonceSize - TagSize;
        var ciphertext = new byte[cipherLength];

        Buffer.BlockCopy(payload, 0, nonce, 0, NonceSize);
        Buffer.BlockCopy(payload, NonceSize, tag, 0, TagSize);
        Buffer.BlockCopy(payload, NonceSize + TagSize, ciphertext, 0, cipherLength);

        var plaintext = new byte[cipherLength];
        using var aesGcm = new AesGcm(key, TagSize);
        aesGcm.Decrypt(nonce, ciphertext, tag, plaintext, associatedData);
        return plaintext;
    }
}
