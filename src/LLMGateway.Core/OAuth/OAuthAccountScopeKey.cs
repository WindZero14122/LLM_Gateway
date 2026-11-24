using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Globalization;
using LLMGateway.Core;

namespace LLMGateway.Core.OAuth;

public static class OAuthAccountScopeKey
{
    public static string? FromCodexIdentity(string? chatGptAccountId, string? subjectId)
    {
        if (string.IsNullOrWhiteSpace(chatGptAccountId) || string.IsNullOrWhiteSpace(subjectId)) return null;
        var accountId = chatGptAccountId.Trim();
        var subject = subjectId.Trim();
        var value = "Codex\n" +
                    accountId.Length.ToString(CultureInfo.InvariantCulture) + ":" + accountId + "\n" +
                    subject.Length.ToString(CultureInfo.InvariantCulture) + ":" + subject;
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
    }

    public static string? FromCodexAccount(OAuthAccount? account)
    {
        if (account is null) return null;
        return FromCodexIdentityMetadata(account.MetadataJson, account.SubjectId);
    }

    public static string? FromCodexIdentityMetadata(string? metadataJson, string? subjectId)
    {
        if (string.IsNullOrWhiteSpace(metadataJson)) return null;
        try
        {
            using var document = JsonDocument.Parse(metadataJson);
            var root = document.RootElement;
            var chatGptAccountId = root.ValueKind == JsonValueKind.Object &&
                                   root.TryGetProperty("chatgptAccountId", out var value) &&
                                   value.ValueKind == JsonValueKind.String
                ? value.GetString()
                : null;
            return FromCodexIdentity(chatGptAccountId, subjectId);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public static string? FromAntigravitySubject(string? subjectId)
    {
        if (string.IsNullOrWhiteSpace(subjectId)) return null;
        var value = "Antigravity\n" + subjectId.Trim();
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
    }
}
