using LLMGateway.App;
using System.Text.Json;

namespace LLMGateway.Tests;

public sealed class ModelTestPayloadFormatterTests
{
    [Fact]
    public void FormatForDisplay_indents_valid_json_and_preserves_its_values()
    {
        const string payload = "{\"model\":\"gemini-3.8-flash-high\",\"request\":{\"contents\":[{\"role\":\"user\",\"parts\":[{\"text\":\"你好\"}]}]}}";

        var formatted = ModelTestPayloadFormatter.FormatForDisplay(payload);

        Assert.Contains(Environment.NewLine + "  \"model\"", formatted, StringComparison.Ordinal);
        Assert.Contains(Environment.NewLine + "  \"request\"", formatted, StringComparison.Ordinal);
        Assert.Contains("\"text\": \"你好\"", formatted, StringComparison.Ordinal);
        using var document = JsonDocument.Parse(formatted);
        Assert.Equal("gemini-3.8-flash-high", document.RootElement.GetProperty("model").GetString());
        Assert.Equal("你好", document.RootElement.GetProperty("request").GetProperty("contents")[0]
            .GetProperty("parts")[0].GetProperty("text").GetString());
    }

    [Theory]
    [InlineData("upstream returned plain text\nwith line breaks")]
    [InlineData("{not valid json")]
    public void FormatForDisplay_leaves_non_json_text_unchanged(string payload)
    {
        Assert.Equal(payload, ModelTestPayloadFormatter.FormatForDisplay(payload));
    }
}
