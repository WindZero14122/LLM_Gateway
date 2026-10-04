using System.Text.Json;
using LLMGateway.Server.OAuth;

namespace LLMGateway.Tests;

public sealed class CodexResponsesRequestNormalizerTests
{
    [Fact]
    public void Converts_only_system_messages_in_input_and_preserves_other_fields()
    {
        const string request = """
            {
              "model": "m",
              "input": [
                { "type": "message", "role": "system", "id": "typed", "content": [{ "type": "input_text", "text": "directive" }], "metadata": { "role": "system" } },
                { "role": "system", "content": "implicit message" },
                { "type": "message", "role": "developer", "content": "developer history" },
                { "type": "message", "role": "user", "content": "user history" },
                { "type": "function_call", "role": "system", "name": "tool", "arguments": "{}" },
                "opaque input"
              ],
              "metadata": { "role": "system" }
            }
            """;

        var normalized = CodexResponsesRequestNormalizer.Normalize(request);

        using var document = JsonDocument.Parse(normalized);
        var root = document.RootElement;
        var input = root.GetProperty("input");
        Assert.Equal("developer", input[0].GetProperty("role").GetString());
        Assert.Equal("typed", input[0].GetProperty("id").GetString());
        Assert.Equal("directive", input[0].GetProperty("content")[0].GetProperty("text").GetString());
        Assert.Equal("system", input[0].GetProperty("metadata").GetProperty("role").GetString());
        Assert.Equal("developer", input[1].GetProperty("role").GetString());
        Assert.Equal("developer", input[2].GetProperty("role").GetString());
        Assert.Equal("user", input[3].GetProperty("role").GetString());
        Assert.Equal("function_call", input[4].GetProperty("type").GetString());
        Assert.Equal("system", input[4].GetProperty("role").GetString());
        Assert.Equal(JsonValueKind.String, input[5].ValueKind);
        Assert.Equal("system", root.GetProperty("metadata").GetProperty("role").GetString());
        Assert.Equal(normalized, CodexResponsesRequestNormalizer.Normalize(normalized));
    }

    [Fact]
    public void Leaves_requests_without_system_messages_unchanged()
    {
        const string request = "{\"model\":\"m\",\"input\":[{\"type\":\"message\",\"role\":\"user\",\"content\":\"hello\"}]}";

        Assert.Same(request, CodexResponsesRequestNormalizer.Normalize(request));
    }
}
