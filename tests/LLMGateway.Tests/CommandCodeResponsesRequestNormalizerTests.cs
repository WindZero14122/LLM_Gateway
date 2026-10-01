using System.Text.Json;
using LLMGateway.Core;
using LLMGateway.Server.Compatibility;

namespace LLMGateway.Tests;

public sealed class CommandCodeResponsesRequestNormalizerTests
{
    [Fact]
    public void Normalize_downgrades_forced_tool_choice_and_first_party_only_fields()
    {
        const string json = """
            {
              "model":"deepseek/deepseek-v4.1-flash",
              "store":true,
              "tool_choice":{"type":"function","name":"exec_command"},
              "input":[
                {"type":"message","role":"developer","content":[{"type":"input_text","text":"rules"}]}
              ],
              "reasoning":{"effort":"max"},
              "tools":[{"type":"function","name":"exec_command","parameters":{"type":"object"}}]
            }
            """;

        var normalized = CommandCodeResponsesRequestNormalizer.Normalize(json);
        using var document = JsonDocument.Parse(normalized);
        var root = document.RootElement;

        Assert.False(root.TryGetProperty("store", out _));
        Assert.Equal("auto", root.GetProperty("tool_choice").GetString());
        Assert.Equal("system", root.GetProperty("input")[0].GetProperty("role").GetString());
        Assert.Equal("max", root.GetProperty("reasoning").GetProperty("effort").GetString());
        Assert.Equal("exec_command", root.GetProperty("tools")[0].GetProperty("name").GetString());
    }

    [Theory]
    [InlineData(7)]
    [InlineData(true)]
    public void Normalize_ignores_non_string_input_roles(object role)
    {
        var roleJson = role switch
        {
            int value => value.ToString(),
            bool value => value ? "true" : "false",
            _ => throw new ArgumentOutOfRangeException(nameof(role))
        };
        var json = $$"""{"model":"m","input":[{"type":"message","role":{{roleJson}},"content":[]}]}""";

        Assert.Equal(json, CommandCodeResponsesRequestNormalizer.Normalize(json));
    }

    [Theory]
    [InlineData("required", "auto")]
    [InlineData("auto", "auto")]
    [InlineData("none", "none")]
    public void Normalize_downgrades_only_forced_string_tool_choice(string toolChoice, string expected)
    {
        var json = $$"""{"model":"m","tool_choice":"{{toolChoice}}"}""";
        using var document = JsonDocument.Parse(CommandCodeResponsesRequestNormalizer.Normalize(json));

        Assert.Equal(expected, document.RootElement.GetProperty("tool_choice").GetString());
    }

    [Theory]
    [InlineData("auto")]
    [InlineData("none")]
    public void Normalize_leaves_non_forced_tool_choice_unchanged(string toolChoice)
    {
        var json = $$"""{"model":"m","tool_choice":"{{toolChoice}}"}""";

        Assert.Equal(json, CommandCodeResponsesRequestNormalizer.Normalize(json));
    }

    [Theory]
    [InlineData("https://api.commandcode.ai/provider/v1", true)]
    [InlineData("https://example.test/provider/v1", false)]
    public void AppliesTo_matches_only_the_commandcode_host(string baseUrl, bool expected)
    {
        var provider = new Provider("p", "Provider", baseUrl);

        Assert.Equal(expected, CommandCodeResponsesRequestNormalizer.AppliesTo(provider));
    }
}
