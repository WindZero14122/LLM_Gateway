using System.Text;
using LLMGateway.Server.OAuth;
using Microsoft.AspNetCore.Http;

namespace LLMGateway.Tests;

internal static class CodexClientTokenFactory
{
    public const string AccountId = "69d7415a-87aa-4042-919d-5103337f4597";

    public static string Create(
        string accountId = AccountId,
        string? subject = "google-oauth2|100990585551408817229",
        string? email = "user@example.com",
        long? expiresAtSeconds = null)
    {
        var payload = new StringBuilder("{");
        payload.Append("\"sub\":\"").Append(subject ?? string.Empty).Append('"');
        if (email is not null) payload.Append(",\"email\":\"").Append(email).Append('"');
        payload.Append(",\"exp\":").Append(expiresAtSeconds ?? DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeSeconds());
        payload.Append(",\"https://api.openai.com/auth\":{\"chatgpt_account_id\":\"").Append(accountId).Append("\"}");
        payload.Append('}');

        return Base64Url(Encoding.UTF8.GetBytes("{\"alg\":\"RS256\",\"typ\":\"JWT\"}"))
            + "." + Base64Url(Encoding.UTF8.GetBytes(payload.ToString()))
            + "." + Base64Url(Encoding.UTF8.GetBytes("signature-not-verified-locally"));
    }

    public static HttpRequest CreateRequest(string? bearer, string? accountHeader)
    {
        var context = new DefaultHttpContext();
        if (bearer is not null) context.Request.Headers.Authorization = "Bearer " + bearer;
        if (accountHeader is not null) context.Request.Headers["chatgpt-account-id"] = accountHeader;
        return context.Request;
    }

    public static string Base64Url(byte[] value) =>
        Convert.ToBase64String(value).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}

public sealed class CodexClientTokenTests
{
    [Theory]
    [InlineData(1L)]
    [InlineData(long.MaxValue)]
    [InlineData(long.MinValue)]
    public void TryRead_rejects_expired_or_out_of_range_expiry_without_throwing(long expiry)
    {
        var request = CodexClientTokenFactory.CreateRequest(CodexClientTokenFactory.Create(expiresAtSeconds: expiry), CodexClientTokenFactory.AccountId);
        Assert.Null(CodexClientToken.TryRead(request));
    }

    [Fact]
    public void TryRead_returns_the_account_claims_of_a_codex_client_token()
    {
        var request = CodexClientTokenFactory.CreateRequest(CodexClientTokenFactory.Create(), CodexClientTokenFactory.AccountId);

        var token = CodexClientToken.TryRead(request);

        Assert.NotNull(token);
        Assert.Equal(CodexClientTokenFactory.AccountId, token.AccountId);
        Assert.Equal("google-oauth2|100990585551408817229", token.SubjectId);
        Assert.Equal("user@example.com", token.Email);
        Assert.NotNull(token.ExpiresAtUtc);
    }

    [Fact]
    public void TryRead_rejects_a_token_whose_account_claim_contradicts_the_header()
    {
        var request = CodexClientTokenFactory.CreateRequest(
            CodexClientTokenFactory.Create(accountId: "11111111-2222-3333-4444-555555555555"),
            CodexClientTokenFactory.AccountId);

        Assert.Null(CodexClientToken.TryRead(request));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("not-a-jwt")]
    [InlineData("eyJhbGciOiJSUzI1NiJ9.only-two-parts")]
    public void TryRead_ignores_anything_that_is_not_a_jwt(string? token)
    {
        var request = CodexClientTokenFactory.CreateRequest(token, CodexClientTokenFactory.AccountId);

        Assert.Null(CodexClientToken.TryRead(request));
    }

    [Fact]
    public void TryRead_requires_the_chatgpt_account_header()
    {
        var request = CodexClientTokenFactory.CreateRequest(CodexClientTokenFactory.Create(), accountHeader: null);

        Assert.Null(CodexClientToken.TryRead(request));
    }

    [Fact]
    public void TryRead_ignores_a_local_api_key_bearer()
    {
        var request = CodexClientTokenFactory.CreateRequest("sk-local-abcdef", CodexClientTokenFactory.AccountId);

        Assert.Null(CodexClientToken.TryRead(request));
    }
}
