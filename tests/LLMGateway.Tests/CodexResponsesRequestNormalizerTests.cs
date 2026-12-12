using System.Text;
using System.Text.Json;
using LLMGateway.Providers;
using LLMGateway.Server.OAuth;

namespace LLMGateway.Tests;

public sealed class CodexResponsesRequestNormalizerTests
{
    [Theory]
    [InlineData("""{"model":"public","stream":true,"input":"你好 <world>","prompt_cache_key":"stable","metadata":{"system":"keep"}}""")]
    [InlineData("""{"model":"public","max_output_tokens":100,"input":[{"type":"message","role":"system","id":"original","content":"policy"},{"type":"function_call","id":"legacy","call_id":"call_1","arguments":"{}"},{"type":"reasoning","encrypted_content":"OPAQUE"}]}""")]
    [InlineData("""{"Model":"untouched","model":"public","input":[{"role":"user","content":[{"type":"input_image","image_url":"data:image/png;base64,AA=="}]}]}""")]
    public void Mapped_utf8_requests_match_the_existing_payload(string request)
    {
        const string upstreamModel = "codex-upstream";
        var expected = CodexResponsesRequestNormalizer.Normalize(OpenAiRequestJson.ReplaceModelId(request, upstreamModel));
        using var original = JsonDocument.Parse(request);
        var actual = CodexResponsesRequestNormalizer.RewriteMappedRequest(original.RootElement, upstreamModel);
        Assert.Equal(expected, Encoding.UTF8.GetString(actual.Span));
    }

    [Fact]
    public void Mapped_fast_mode_matches_sequential_normalization()
    {
        const string input = """{"Service_Tier":"default","service_tier":"flex","model":"public","max_output_tokens":100,"input":[{"role":"system","content":"策略"}]}""";
        const string model = "codex-upstream";
        var expected = CodexResponsesRequestNormalizer.Normalize(
            CodexFastModeRequest.Apply(OpenAiRequestJson.ReplaceModelId(input, model), true));
        using var document = JsonDocument.Parse(input);
        var actual = CodexResponsesRequestNormalizer.RewriteMappedRequest(document.RootElement, model, true);
        Assert.Equal(expected, Encoding.UTF8.GetString(actual.Span));
    }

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
        Assert.StartsWith("msg_", input[0].GetProperty("id").GetString()!);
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
    [Fact]
    public void Normalizes_invalid_tool_item_ids_to_fc_and_ctc_prefixes()
    {
        const string request = """
            {
              "model": "m",
              "input": [
                { "type": "function_call", "id": "call_1580296", "call_id": "call_1580296", "name": "exec_command", "arguments": "{}" },
                { "type": "custom_tool_call", "id": "call_3448586", "call_id": "call_3448586", "name": "custom_exec", "input": "{}" },
                { "type": "function_call", "id": "fc_valid_123", "call_id": "call_keep", "name": "valid", "arguments": "{}" },
                { "type": "custom_tool_call", "id": "ctc_valid_456", "call_id": "call_keep2", "name": "valid_custom", "input": "{}" }
              ]
            }
            """;

        var normalized = CodexResponsesRequestNormalizer.Normalize(request);
        using var document = JsonDocument.Parse(normalized);
        var input = document.RootElement.GetProperty("input");

        Assert.StartsWith("fc_", input[0].GetProperty("id").GetString()!);
        Assert.Equal("call_1580296", input[0].GetProperty("call_id").GetString());

        Assert.StartsWith("ctc_", input[1].GetProperty("id").GetString()!);
        Assert.Equal("call_3448586", input[1].GetProperty("call_id").GetString());

        Assert.Equal("fc_valid_123", input[2].GetProperty("id").GetString());
        Assert.Equal("call_keep", input[2].GetProperty("call_id").GetString());

        Assert.Equal("ctc_valid_456", input[3].GetProperty("id").GetString());
        Assert.Equal("call_keep2", input[3].GetProperty("call_id").GetString());
    }
    [Fact]
    public void Message_ids_are_stable_and_only_complete_messages_are_changed()
    {
        const string request = """
            {"input":[
              {"type":"message","role":"assistant","id":"item_93be4fae-5833-4aa2-89ff-e79ee76f8270","content":"hello"},
              {"role":"user","id":"item_93be4fae-5833-4aa2-89ff-e79ee76f8270","content":"next"},
              {"type":"message","role":"assistant","id":"msg_native","content":"native"},
              {"type":"message","role":"user","content":"no id"},
              {"type":"item_reference","id":"item_reference"},
              {"type":"reasoning","id":"rs_native","encrypted_content":"opaque"},
              {"type":"message","role":"user","id":42,"content":"malformed"}
            ],"prompt_cache_key":"stable"}
            """;
        var normalized = CodexResponsesRequestNormalizer.Normalize(request);
        Assert.Equal(normalized, CodexResponsesRequestNormalizer.Normalize(request));
        Assert.Equal(normalized, CodexResponsesRequestNormalizer.Normalize(normalized));
        using var document = JsonDocument.Parse(normalized);
        var input = document.RootElement.GetProperty("input");
        Assert.StartsWith("msg_", input[0].GetProperty("id").GetString()!);
        Assert.Equal(input[0].GetProperty("id").GetString(), input[1].GetProperty("id").GetString());
        Assert.Equal("msg_native", input[2].GetProperty("id").GetString());
        Assert.False(input[3].TryGetProperty("id", out _));
        Assert.Equal("item_reference", input[4].GetProperty("id").GetString());
        Assert.Equal("opaque", input[5].GetProperty("encrypted_content").GetString());
        Assert.Equal(42, input[6].GetProperty("id").GetInt32());
        Assert.Equal("stable", document.RootElement.GetProperty("prompt_cache_key").GetString());
    }
}
