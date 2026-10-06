using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using LLMGateway.Server.Compatibility;

namespace LLMGateway.Tests;

public sealed class AntigravityCodexInstructionNormalizerTests
{
    private const string FullTemplate = "FULL TEMPLATE\nLINE TWO";
    private const string CompactTemplate = "COMPACT INSTRUCTIONS\n";

    [Fact]
    public void Default_fingerprints_include_the_current_gpt_6_1_sol_template()
    {
        var fingerprint = Assert.Single(
            AntigravityCodexInstructionNormalizer.DefaultFingerprints,
            candidate => candidate.ProfileId.EndsWith("gpt-6.1-sol", StringComparison.Ordinal));

        Assert.Equal(21769, fingerprint.NormalizedLength);
        Assert.Equal("E1BDD4F8F0DF4B20F4A0FFC8A861CE819DF45325D8CECDFB92E80379CF8D142E", fingerprint.Sha256);
    }

    [Fact]
    public void Replaces_a_verified_template_prefix_and_preserves_appended_rules()
    {
        var normalizer = CreateNormalizer();
        const string input = """
            {"messages":[{"role":"system","content":"FULL TEMPLATE\nLINE TWO\nProject rules"},{"role":"user","content":"hello"}]}
            """;

        var result = normalizer.NormalizeChatRequest(input);

        Assert.Equal(AntigravityInstructionNormalizationStatus.Replaced, result.Status);
        Assert.Equal(1, result.ReplacedCount);
        using var document = JsonDocument.Parse(result.RequestJson);
        var messages = document.RootElement.GetProperty("messages");
        Assert.Equal(CompactTemplate + "\nProject rules", messages[0].GetProperty("content").GetString());
        Assert.Equal("hello", messages[1].GetProperty("content").GetString());
        Assert.True(result.AfterChars < result.BeforeChars);
    }

    [Fact]
    public void Removes_duplicate_verified_templates_and_is_idempotent()
    {
        var normalizer = CreateNormalizer();
        const string input = """
            {"messages":[{"role":"system","content":"FULL TEMPLATE\nLINE TWO\nfirst"},{"role":"developer","content":"FULL TEMPLATE\nLINE TWO\nsecond"},{"role":"user","content":"hello"}]}
            """;

        var first = normalizer.NormalizeChatRequest(input);
        var second = normalizer.NormalizeChatRequest(first.RequestJson);

        Assert.Equal(AntigravityInstructionNormalizationStatus.Replaced, first.Status);
        Assert.Equal(2, first.ReplacedCount);
        Assert.Equal(AntigravityInstructionNormalizationStatus.AlreadyCompact, second.Status);
        Assert.Equal(first.RequestJson, second.RequestJson);
        using var document = JsonDocument.Parse(first.RequestJson);
        var messages = document.RootElement.GetProperty("messages");
        Assert.Equal(CompactTemplate + "\nfirst", messages[0].GetProperty("content").GetString());
        Assert.Equal("\nsecond", messages[1].GetProperty("content").GetString());
    }

    [Fact]
    public void Leaves_unknown_templates_and_user_content_unchanged()
    {
        var normalizer = CreateNormalizer();
        const string input = """
            {"messages":[{"role":"system","content":"UNKNOWN TEMPLATE"},{"role":"user","content":"FULL TEMPLATE\nLINE TWO"}]}
            """;

        var result = normalizer.NormalizeChatRequest(input);

        Assert.Equal(AntigravityInstructionNormalizationStatus.Unchanged, result.Status);
        Assert.Equal(input, result.RequestJson);
    }

    [Fact]
    public void Does_not_match_without_a_newline_boundary()
    {
        var normalizer = CreateNormalizer();
        const string input = """{"messages":[{"role":"system","content":"FULL TEMPLATE\nLINE TWO-not-a-boundary"}]}""";

        var result = normalizer.NormalizeChatRequest(input);

        Assert.Equal(AntigravityInstructionNormalizationStatus.Unchanged, result.Status);
    }

    [Fact]
    public void Normalizes_crlf_without_losing_the_appended_suffix()
    {
        var normalizer = CreateNormalizer();
        const string input = """{"messages":[{"role":"system","content":"FULL TEMPLATE\r\nLINE TWO\r\nProject rules"}]}""";

        var result = normalizer.NormalizeChatRequest(input);

        Assert.Equal(AntigravityInstructionNormalizationStatus.Replaced, result.Status);
        using var document = JsonDocument.Parse(result.RequestJson);
        Assert.Equal(CompactTemplate + "\r\nProject rules", document.RootElement.GetProperty("messages")[0].GetProperty("content").GetString());
    }

    [Fact]
    public void Handles_text_content_parts_and_keeps_non_instruction_messages()
    {
        var normalizer = CreateNormalizer();
        const string input = """
            {"messages":[{"role":"system","content":[{"type":"text","text":"FULL TEMPLATE\nLINE TWO\nrules"}]},{"role":"assistant","content":"FULL TEMPLATE\nLINE TWO"}]}
            """;

        var result = normalizer.NormalizeChatRequest(input);

        Assert.Equal(AntigravityInstructionNormalizationStatus.Replaced, result.Status);
        using var document = JsonDocument.Parse(result.RequestJson);
        Assert.Equal(CompactTemplate + "\nrules", document.RootElement.GetProperty("messages")[0].GetProperty("content")[0].GetProperty("text").GetString());
        Assert.Equal("FULL TEMPLATE\nLINE TWO", document.RootElement.GetProperty("messages")[1].GetProperty("content").GetString());
    }

    private static AntigravityCodexInstructionNormalizer CreateNormalizer()
    {
        var fingerprint = new CodexInstructionTemplateFingerprint(
            "test-template",
            FullTemplate.Length,
            Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(FullTemplate))));
        return new AntigravityCodexInstructionNormalizer([fingerprint], CompactTemplate);
    }
}
