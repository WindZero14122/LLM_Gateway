using System.Security.Cryptography;
using System.Text;

namespace LLMGateway.Core.OAuth;

public static class OAuthAccountScopeKey
{
    public static string? FromAntigravitySubject(string? subjectId)
    {
        if (string.IsNullOrWhiteSpace(subjectId)) return null;
        var value = "Antigravity\n" + subjectId.Trim();
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
    }
}
