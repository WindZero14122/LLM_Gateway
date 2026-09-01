using System.Security.Cryptography;
using System.Text;
using LLMGateway.Core;

namespace LLMGateway.Infrastructure;

/// <summary>OAuth-specific secret boundary over the existing CurrentUser DPAPI protector.</summary>
public sealed class OAuthSecretProtector : IOAuthTokenProtector
{
    private readonly IBytesSecretProtector _protector;

    public OAuthSecretProtector(IBytesSecretProtector? protector = null)
    {
        _protector = protector ?? new WindowsDpapiSecretProtector();
    }

    public string Protect(string secret)
    {
        ArgumentException.ThrowIfNullOrEmpty(secret);
        var bytes = Encoding.UTF8.GetBytes(secret);
        try
        {
            return WindowsDpapiSecretProtector.EnvelopePrefix + Convert.ToBase64String(_protector.Protect(bytes));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(bytes);
        }
    }

    public string Unprotect(string protectedSecret)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(protectedSecret);
        if (!WindowsDpapiSecretProtector.IsProtectedEnvelope(protectedSecret))
        {
            throw new FormatException("The protected OAuth secret has an unknown format.");
        }

        byte[] encrypted;
        try
        {
            encrypted = Convert.FromBase64String(protectedSecret[WindowsDpapiSecretProtector.EnvelopePrefix.Length..]);
        }
        catch (FormatException exception)
        {
            throw new FormatException("The protected OAuth secret is not valid Base64.", exception);
        }

        var plaintext = _protector.Unprotect(encrypted);
        try
        {
            return Encoding.UTF8.GetString(plaintext);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plaintext);
            CryptographicOperations.ZeroMemory(encrypted);
        }
    }
}
