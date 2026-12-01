using LLMGateway.App;
using LLMGateway.Core;
using LLMGateway.Infrastructure.Persistence;

namespace LLMGateway.Tests;

public sealed class ProviderCredentialInputParserTests
{
    [Fact]
    public void Parse_deduplicates_existing_and_input_values_without_exposing_keys()
    {
        var existing = new[] { "sk-existing-1234" };
        var result = ProviderCredentialInputParser.Parse(
            "sk-new-5678\r\nsk-existing-1234\n\nsk-new-5678\nline with\tcontrol",
            existing);

        var candidate = Assert.Single(result.Candidates);
        Assert.Equal(1, candidate.LineNumber);
        Assert.Equal("sk-new-5678", candidate.Value);
        Assert.Equal("••••5678", candidate.Mask);

        Assert.Equal(2, result.DuplicateCount);
        Assert.Equal(1, result.EmptyLineCount);
        Assert.Equal(1, result.InvalidCount);
        Assert.Null(result.Error);
    }

    [Fact]
    public void Parse_rejects_input_over_the_bounded_size_before_processing_lines()
    {
        var input = new string('a', ProviderCredentialInputParser.MaximumInputBytes + 1);

        var result = ProviderCredentialInputParser.Parse(input, []);

        Assert.Empty(result.Candidates);
        Assert.Equal("批量粘贴内容不能超过 256 KiB。", result.Error);
    }

    [Fact]
    public void Parse_keeps_at_most_one_hundred_unique_candidates_available_for_caller_limit_checks()
    {
        var input = string.Join('\n', Enumerable.Range(0, ProviderCredentialInputParser.MaximumCredentialCount)
            .Select(index => $"sk-key-{index:D3}"));

        var result = ProviderCredentialInputParser.Parse(input, []);

        Assert.Null(result.Error);
        Assert.Equal(ProviderCredentialInputParser.MaximumCredentialCount, result.Candidates.Count);
        Assert.All(result.Candidates, candidate => Assert.StartsWith("••••", candidate.Mask, StringComparison.Ordinal));
    }

    [Fact]
    public void Parse_preserves_existing_keys_so_the_caller_can_enforce_the_combined_limit()
    {
        var existing = Enumerable.Range(0, ProviderCredentialInputParser.MaximumCredentialCount - 1)
            .Select(index => $"sk-existing-{index:D3}")
            .ToArray();

        var result = ProviderCredentialInputParser.Parse("sk-new-100\nsk-existing-000", existing);

        Assert.Equal(ProviderCredentialInputParser.MaximumCredentialCount - 1, existing.Length);
        Assert.Single(result.Candidates);
        Assert.Equal(1, result.DuplicateCount);
    }

    [Fact]
    public void NormalizeDraft_deduplicates_snapshot_legacy_and_detail_rows_by_credential_id()
    {
        var provider = new StoredProvider(
            "provider", "Provider", "https://example.invalid/v1", "dpapi:v1:bGVnYWN5", true, 0,
            Kind: ProviderKind.OpenAiCompatibleApiKey,
            CredentialStrategy: ProviderCredentialStrategy.LegacySingle,
            PrimaryCredentialId: "legacy-id");
        var snapshotCredential = new StoredProviderCredential(
            "legacy-id", provider.Id, "主 Key", "dpapi:v1:bGVnYWN5",
            provider.BaseUrl, UpstreamProtocol.ChatCompletions, true, 0);

        var result = ProviderCredentialInputParser.NormalizeDraft(
            provider, [snapshotCredential, snapshotCredential with { Alias = "旧 Key（主）" }],
            legacyMigrationId: snapshotCredential.Id, protectedLegacyKey: snapshotCredential.ProtectedApiKey);

        var normalized = Assert.Single(result);
        Assert.Equal("legacy-id", normalized.Id);
        Assert.Equal("旧 Key（主）", normalized.Alias);
        Assert.True(normalized.Enabled);
        Assert.Equal(0, normalized.SortOrder);
    }
}
