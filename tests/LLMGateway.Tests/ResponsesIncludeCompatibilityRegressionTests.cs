using System.Text.Json;
using LLMGateway.Providers.Protocols;

namespace LLMGateway.Tests;

public sealed class ResponsesIncludeCompatibilityRegressionTests
{
    [Theory]
    [InlineData("output.encrypted_content")]
    [InlineData("reasoning.encrypted_content", "output.encrypted_content")]
    public void Drops_only_opaque_output_replay_includes_for_chat(params string[] include)
    {
        var request = JsonSerializer.Serialize(new
        {
            model = "m",
            input = "continue",
            include
        });

        using var converted = JsonDocument.Parse(OpenAiProtocolAdapter.ResponsesRequestToChatCompletions(request, "m"));

        Assert.False(converted.RootElement.TryGetProperty("include", out _));
        Assert.Equal("continue", converted.RootElement.GetProperty("messages")[0].GetProperty("content").GetString());
    }

    [Theory]
    [InlineData("output.encrypted_content", "future.entry")]
    [InlineData("output.encrypted_content", null)]
    public void Still_rejects_unknown_or_malformed_include_entries(string? known, string? invalid)
    {
        var include = invalid is null ? new string?[] { known, null } : [known, invalid];
        var request = JsonSerializer.Serialize(new { model = "m", input = "hi", include });

        var exception = Assert.Throws<ProtocolAdapterException>(() =>
            OpenAiProtocolAdapter.ResponsesRequestToChatCompletions(request, "m"));

        Assert.Equal("unsupported_protocol_parameter", exception.Code);
        Assert.Equal("include", exception.Parameter);
        Assert.DoesNotContain("future.entry", exception.Message, StringComparison.Ordinal);
    }
}
