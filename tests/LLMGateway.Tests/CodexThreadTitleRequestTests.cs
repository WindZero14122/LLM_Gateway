using LLMGateway.Server;

namespace LLMGateway.Tests;

public sealed class CodexThreadTitleRequestTests
{
    [Fact]
    public void Recognizes_thread_title_from_body_metadata()
    {
        Assert.True(CodexThreadTitleRequest.IsThreadTitleRequest(
            """{"model":"m","client_metadata":{"x-codex-turn-metadata":"{\"request_kind\":\"turn\",\"thread_source\":\"thread_title\"}"}}"""));
        Assert.False(CodexThreadTitleRequest.IsThreadTitleRequest(
            """{"model":"m","client_metadata":{"x-codex-turn-metadata":"{\"request_kind\":\"turn\",\"thread_source\":\"user\"}"}}"""));
        Assert.False(CodexThreadTitleRequest.IsThreadTitleRequest(
            """{"model":"m","client_metadata":{"x-codex-turn-metadata":"not-json"}}"""));
        Assert.False(CodexThreadTitleRequest.IsThreadTitleRequest("{}"));
        Assert.False(CodexThreadTitleRequest.IsThreadTitleRequest("invalid json"));
    }

    [Fact]
    public void Recognizes_thread_title_from_header_metadata()
    {
        const string titleMetadata = """{"request_kind":"turn","thread_source":"thread_title"}""";
        const string userMetadata = """{"request_kind":"turn","thread_source":"user"}""";

        Assert.True(CodexThreadTitleRequest.IsThreadTitleRequest("""{"model":"m"}""", titleMetadata));
        Assert.False(CodexThreadTitleRequest.IsThreadTitleRequest("""{"model":"m"}""", userMetadata));
        Assert.False(CodexThreadTitleRequest.IsThreadTitleRequest("""{"model":"m"}""", "invalid"));
        Assert.False(CodexThreadTitleRequest.IsThreadTitleRequest("""{"model":"m"}""", null));
    }
}
