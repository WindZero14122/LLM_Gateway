using System.Security.Cryptography;
using System.Text;

namespace LLMGateway.Providers.OAuth;

/// <summary>Creates PKCE S256 values and opaque OAuth state values.</summary>
public sealed record PkceChallenge(string CodeVerifier, string CodeChallenge)
{
    public static PkceChallenge Create()
    {
        var verifier = Base64Url(RandomNumberGenerator.GetBytes(32));
        var challenge = Base64Url(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));
        return new PkceChallenge(verifier, challenge);
    }

    public static string CreateState()
        => Base64Url(RandomNumberGenerator.GetBytes(32));

    public static string HashState(string state)
    {
        ArgumentException.ThrowIfNullOrEmpty(state);
        return Base64Url(SHA256.HashData(Encoding.ASCII.GetBytes(state)));
    }

    public static bool VerifyState(string state, string expectedHash)
    {
        if (string.IsNullOrEmpty(state) || string.IsNullOrEmpty(expectedHash))
        {
            return false;
        }

        var actual = Encoding.ASCII.GetBytes(HashState(state));
        var expected = Encoding.ASCII.GetBytes(expectedHash);
        return CryptographicOperations.FixedTimeEquals(actual, expected);
    }

    private static string Base64Url(ReadOnlySpan<byte> bytes)
        => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}
