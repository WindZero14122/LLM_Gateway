using LLMGateway.Core;

namespace LLMGateway.Tests;

public sealed class SkillManifestParserTests
{
    [Fact]
    public void Parse_reads_required_values_and_multiline_description()
    {
        var result = SkillManifestParser.Parse("code-review", "---\nname: code-review\ndescription: >-\n  Review code for\n  correctness and safety.\nmetadata:\n  owner: team\n---\n# Body\n");

        Assert.True(result.IsValid);
        Assert.Equal("code-review", result.Name);
        Assert.Equal("Review code for correctness and safety.", result.Description);
        Assert.True(result.DirectoryNameMatches);
    }

    [Fact]
    public void Parse_reads_quoted_unicode_values_and_keeps_directory_mismatch_visible()
    {
        var result = SkillManifestParser.Parse("old-folder", "---\nname: new-skill\ndescription: \"检查 YAML、链接与路径\"\n---\n");

        Assert.True(result.IsValid);
        Assert.False(result.DirectoryNameMatches);
    }

    [Theory]
    [InlineData("name: missing-description", "缺少必填字段 description。")]
    [InlineData("description: name-missing", "缺少必填字段 name。")]
    [InlineData("name: Upper\ndescription: invalid slug", "name 必须是最多 64 个字符的小写字母、数字和连字符。")]
    public void Parse_reports_missing_or_invalid_metadata(string yaml, string expectedError)
    {
        var result = SkillManifestParser.Parse("test", "---\n" + yaml + "\n---\n");

        Assert.False(result.IsValid);
        Assert.Equal(expectedError, result.Error);
    }

    [Fact]
    public void Parse_reports_unclosed_and_malformed_front_matter()
    {
        Assert.Contains("结束分隔符", SkillManifestParser.Parse("x", "---\nname: x\ndescription: y\n").Error);
        Assert.Contains("无效", SkillManifestParser.Parse("x", "---\nname: [\ndescription: x\n---\n").Error);
    }

    [Fact]
    public void ExtractFrontMatterAndBody_handles_cr_only_newlines_from_winui_textbox()
    {
        const string crSource = "---\rname: alpha\rdescription: Saved.\r---\r# Saved heading\r";
        var parsed = SkillManifestParser.Parse("alpha", crSource);
        var (frontMatter, body, error) = SkillManifestParser.ExtractFrontMatterAndBody(crSource);

        Assert.True(parsed.IsValid);
        Assert.Null(error);
        Assert.Contains("name: alpha", frontMatter);
        Assert.Equal("# Saved heading\r", body);
    }
}
