using System.Text.Json;
using LLMGateway.Core;

namespace LLMGateway.Server.OAuth;

internal sealed record CodexReplayAccountBinding(string AccountId, string? ChatGptAccountId, string? SubjectId)
{
    internal static CodexReplayAccountBinding FromAccount(OAuthAccount account)
        => new(account.Id, ReadChatGptAccountId(account.MetadataJson), account.SubjectId);

    internal bool Matches(OAuthAccessTokenLease lease)
        => string.Equals(AccountId, lease.AccountId, StringComparison.Ordinal) &&
           string.Equals(ChatGptAccountId, lease.ChatGptAccountId, StringComparison.Ordinal) &&
           string.Equals(SubjectId, lease.AccountSubjectId, StringComparison.Ordinal);

    internal static string? ReadChatGptAccountId(string json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            using var document = JsonDocument.Parse(json);
            return document.RootElement.ValueKind == JsonValueKind.Object &&
                   document.RootElement.TryGetProperty("chatgptAccountId", out var value) &&
                   value.ValueKind == JsonValueKind.String &&
                   !string.IsNullOrWhiteSpace(value.GetString())
                ? value.GetString()
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
