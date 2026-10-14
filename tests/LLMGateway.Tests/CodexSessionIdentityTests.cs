using LLMGateway.Server;
using Microsoft.AspNetCore.Http;

namespace LLMGateway.Tests;

public sealed class CodexSessionIdentityTests
{
    [Fact]
    public void Ignores_overlong_header_and_uses_bounded_body_identity()
    {
        var context = new DefaultHttpContext();
        context.Request.Headers["session_id"] = new string('x', 513);

        var identity = CodexSessionIdentity.Extract(context, "{\"session_id\":\"body-session\"}");

        Assert.Equal("body-session", identity);
    }

    [Fact]
    public void Ignores_control_characters_and_uses_prompt_cache_key_as_fallback()
    {
        var context = new DefaultHttpContext();
        context.Request.Headers["session_id"] = "invalid\r\nsession";

        var identity = CodexSessionIdentity.Extract(context, "{\"prompt_cache_key\":\"cache-partition\"}");

        Assert.Equal("cache-partition", identity);
    }
}
