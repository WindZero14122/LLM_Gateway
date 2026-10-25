using System.Text.Json;
using LLMGateway.Providers;

namespace LLMGateway.Tests;

public sealed class CommandCodeResponsePolicyTests
{
    [Fact]
    public void StreamingCompletion_GainsEndTurnFalseAndPreservesContentAndUsage()
    {
        const string json = """
            {"type":"response.completed","sequence_number":7,"response":{"id":"resp-1","object":"response","status":"completed","output":[{"type":"message","role":"assistant","content":[{"type":"output_text","text":"I will continue."}]}],"usage":{"input_tokens":11,"output_tokens":4,"total_tokens":15}}}
            """;

        Assert.True(CommandCodeResponsePolicy.TryRequireContinuation(json, streaming: true, out var rewritten));
        using var result = JsonDocument.Parse(rewritten);
        var root = result.RootElement;
        Assert.Equal(7, root.GetProperty("sequence_number").GetInt32());
        var response = root.GetProperty("response");
        Assert.False(response.GetProperty("end_turn").GetBoolean());
        Assert.Equal("I will continue.", response.GetProperty("output")[0].GetProperty("content")[0].GetProperty("text").GetString());
        Assert.Equal(15, response.GetProperty("usage").GetProperty("total_tokens").GetInt32());
    }

    [Fact]
    public void StreamingDone_GainsEndTurnFalse()
    {
        const string json = """{"type":"response.done","response":{"id":"resp-1","status":"completed"}}""";

        Assert.True(CommandCodeResponsePolicy.TryRequireContinuation(json, streaming: true, out var rewritten));
        using var result = JsonDocument.Parse(rewritten);
        Assert.False(result.RootElement.GetProperty("response").GetProperty("end_turn").GetBoolean());
    }

    [Fact]
    public void StreamingCompletion_AllowsMissingNestedStatus()
    {
        const string json = """{"type":"response.completed","response":{"id":"resp-1"}}""";

        Assert.True(CommandCodeResponsePolicy.TryRequireContinuation(json, streaming: true, out var rewritten));
        using var result = JsonDocument.Parse(rewritten);
        Assert.False(result.RootElement.GetProperty("response").GetProperty("end_turn").GetBoolean());
    }

    [Fact]
    public void StreamingCompletion_OverridesExistingTrueEndTurn()
    {
        const string json = """{"type":"response.completed","response":{"status":"completed","end_turn":true}}""";

        Assert.True(CommandCodeResponsePolicy.TryRequireContinuation(json, streaming: true, out var rewritten));
        using var result = JsonDocument.Parse(rewritten);
        Assert.False(result.RootElement.GetProperty("response").GetProperty("end_turn").GetBoolean());
    }

    [Fact]
    public void NonStreamingResponse_GainsEndTurnFalse()
    {
        const string json = """{"id":"resp-1","object":"response","status":"completed","output":[{"type":"message"}]}""";

        Assert.True(CommandCodeResponsePolicy.TryRequireContinuation(json, streaming: false, out var rewritten));
        using var result = JsonDocument.Parse(rewritten);
        Assert.False(result.RootElement.GetProperty("end_turn").GetBoolean());
    }

    [Theory]
    [InlineData("""{"type":"response.completed","response":{"status":"completed","end_turn":false}}""")]
    [InlineData("""{"type":"response.completed","response":{"status":"completed","end_turn":"false"}}""")]
    [InlineData("""{"type":"response.output_text.delta","response":{"status":"in_progress"}}""")]
    [InlineData("""{"type":"response.failed","response":{"status":"failed"}}""")]
    [InlineData("""{"type":"response.completed","response":{"status":"incomplete"}}""")]
    [InlineData("""[]""")]
    [InlineData("""not-json""")]
    public void TryRequireContinuation_LeavesUnrelatedAndInvalidPayloadsUnchanged(string json)
    {
        Assert.False(CommandCodeResponsePolicy.TryRequireContinuation(json, streaming: true, out var rewritten));
        Assert.Equal(json, rewritten);
    }

    [Fact]
    public void NonStreamingPolicy_DoesNotTreatStreamingEnvelopeAsFinalResponse()
    {
        const string json = """{"type":"response.completed","response":{"status":"completed"}}""";

        Assert.False(CommandCodeResponsePolicy.TryRequireContinuation(json, streaming: false, out var rewritten));
        Assert.Equal(json, rewritten);
    }
}
