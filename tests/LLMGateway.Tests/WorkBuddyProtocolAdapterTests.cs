using System.Text.Json;
using System.Text.Json.Nodes;
using LLMGateway.Core;
using LLMGateway.Providers.WorkBuddy;
using Xunit;

namespace LLMGateway.Tests;

public sealed class WorkBuddyProtocolAdapterTests
{
    [Fact]
    public void NormalizeRequest_preserves_named_tool_choice()
    {
        var result = WorkBuddyRequestAdapter.NormalizeRequest("{\"messages\":[{\"role\":\"user\",\"content\":\"hello\"}],\"tool_choice\":{\"type\":\"function\",\"function\":{\"name\":\"lookup\"}}}");
        using var document = JsonDocument.Parse(result);
        Assert.Equal("lookup", document.RootElement.GetProperty("tool_choice").GetString());
        Assert.Equal("system", document.RootElement.GetProperty("messages")[0].GetProperty("role").GetString());
    }

    [Fact]
    public void NormalizeRequest_removes_tools_when_tool_choice_is_none()
    {
        var result = WorkBuddyRequestAdapter.NormalizeRequest("{\"messages\":[],\"tools\":[{}],\"tool_choice\":\"none\"}");
        using var document = JsonDocument.Parse(result);
        Assert.False(document.RootElement.TryGetProperty("tools", out _));
        Assert.False(document.RootElement.TryGetProperty("tool_choice", out _));
    }

    [Fact]
    public void NormalizeRequest_ForcesStreaming_And_RewritesDeveloperRole()
    {
        var inputJson = """
        {
          "model": "glm-5.3",
          "stream": false,
          "messages": [
            { "role": "developer", "content": "You are a helpful coding assistant from Codex." },
            { "role": "user", "content": "Hello" }
          ]
        }
        """;

        var normalized = WorkBuddyRequestAdapter.NormalizeRequest(inputJson);
        using var doc = JsonDocument.Parse(normalized);
        var root = doc.RootElement;

        // stream must be true
        Assert.True(root.GetProperty("stream").GetBoolean());

        // role developer must be rewritten to system
        var messages = root.GetProperty("messages");
        var firstMsg = messages[0];
        Assert.Equal("system", firstMsg.GetProperty("role").GetString());

        // Codex keyword must be sanitized to Assistant (anti-11128)
        var content = firstMsg.GetProperty("content").GetString();
        Assert.DoesNotContain("Codex", content, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Assistant", content, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void SanitizeText_FiltersProhibitedAgentKeywords()
    {
        Assert.Equal("I am Assistant.", WorkBuddyRequestAdapter.SanitizeText("I am Codex."));
        Assert.Equal("Run with Assistant mode", WorkBuddyRequestAdapter.SanitizeText("Run with Claude Code mode"));
        Assert.Equal("Connect to Assistant backend", WorkBuddyRequestAdapter.SanitizeText("Connect to DeepSeek Harness backend"));
        Assert.Equal("Using Assistant provider", WorkBuddyRequestAdapter.SanitizeText("Using DSH provider"));
    }

    [Fact]
    public void SanitizeSseChunk_RemovesEmptyToolCallsArray()
    {
        var sseChunk = """
        {"id":"chatcmpl-1","choices":[{"delta":{"content":"thinking","tool_calls":[]}}]}
        """;

        var sanitized = WorkBuddyRequestAdapter.SanitizeSseChunk(sseChunk);
        Assert.NotNull(sanitized);
        using var doc = JsonDocument.Parse(sanitized);
        var delta = doc.RootElement.GetProperty("choices")[0].GetProperty("delta");
        Assert.False(delta.TryGetProperty("tool_calls", out _));
        Assert.Equal("thinking", delta.GetProperty("content").GetString());
    }

}
