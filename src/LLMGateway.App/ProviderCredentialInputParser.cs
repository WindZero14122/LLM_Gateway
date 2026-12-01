using System.Security.Cryptography;
using System.Text;
using LLMGateway.Core;
using LLMGateway.Infrastructure;
using LLMGateway.Infrastructure.Persistence;

namespace LLMGateway.App;

public static class ProviderCredentialInputParser
{
    public const int MaximumCredentialCount = 100;
    public const int MaximumCredentialLength = 8192;
    public const int MaximumInputBytes = 256 * 1024;

    public sealed record Candidate(int LineNumber, string Value, string Mask);

    public sealed record Result(
        IReadOnlyList<Candidate> Candidates,
        int DuplicateCount,
        int EmptyLineCount,
        int InvalidCount,
        string? Error);

    public static Result Parse(string input, IEnumerable<string> existingValues)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(existingValues);
        if (Encoding.UTF8.GetByteCount(input) > MaximumInputBytes)
            return new Result([], 0, 0, 0, "批量粘贴内容不能超过 256 KiB。");

        var seen = new HashSet<string>(StringComparer.Ordinal);
        var parsed = new HashSet<string>(StringComparer.Ordinal);
        foreach (var existing in existingValues)
        {
            if (!string.IsNullOrWhiteSpace(existing))
                seen.Add(Hash(existing));
        }

        var candidates = new List<Candidate>();
        var duplicateCount = 0;
        var emptyLineCount = 0;
        var invalidCount = 0;
        var lines = input.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n').Split('\n');
        for (var index = 0; index < lines.Length; index++)
        {
            var value = lines[index].Trim();
            if (value.Length == 0)
            {
                emptyLineCount++;
                continue;
            }
            if (value.Length > MaximumCredentialLength ||
                value == ProviderApiKeyConstants.UnconfiguredMarker ||
                value.Any(char.IsControl))
            {
                invalidCount++;
                continue;
            }
            var hash = Hash(value);
            if (!parsed.Add(hash))
            {
                duplicateCount++;
                continue;
            }
            if (!seen.Add(hash))
            {
                duplicateCount++;
                continue;
            }
            candidates.Add(new Candidate(index + 1, value, Mask(value)));
        }

        return new Result(candidates, duplicateCount, emptyLineCount, invalidCount, null);
    }

    public static string Mask(string value)
        => value.Length <= 4 ? new string('*', value.Length) : "••••" + value[^4..];

    public static IReadOnlyList<StoredProviderCredential> NormalizeDraft(
        StoredProvider provider,
        IEnumerable<StoredProviderCredential> credentials,
        string? legacyMigrationId,
        string? protectedLegacyKey)
    {
        ArgumentNullException.ThrowIfNull(provider);
        ArgumentNullException.ThrowIfNull(credentials);

        var normalized = credentials
            .Where(credential => string.Equals(credential.ProviderId, provider.Id, StringComparison.OrdinalIgnoreCase))
            .GroupBy(static credential => credential.Id, StringComparer.OrdinalIgnoreCase)
            .Select(static group => group.First())
            .OrderBy(static credential => credential.SortOrder)
            .ToList();
        if (provider.CredentialStrategy != ProviderCredentialStrategy.LegacySingle ||
            string.IsNullOrWhiteSpace(legacyMigrationId) ||
            string.IsNullOrWhiteSpace(protectedLegacyKey))
            return normalized;

        var legacyIndex = normalized.FindIndex(credential =>
            string.Equals(credential.Id, legacyMigrationId, StringComparison.OrdinalIgnoreCase));
        var legacyCredential = new StoredProviderCredential(
            legacyMigrationId,
            provider.Id,
            "旧 Key（主）",
            protectedLegacyKey,
            provider.BaseUrl,
            provider.Protocol ?? UpstreamProtocol.ChatCompletions,
            Enabled: true,
            SortOrder: 0);
        if (legacyIndex >= 0)
            normalized[legacyIndex] = legacyCredential;
        else
            normalized.Insert(0, legacyCredential);
        return normalized;
    }

    public static string Hash(string value)
    {
        var bytes = Encoding.UTF8.GetBytes(value);
        try
        {
            return Convert.ToHexString(SHA256.HashData(bytes));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(bytes);
        }
    }
}
