using System.Net;
using LLMGateway.Core;
using LLMGateway.Providers.OAuth;
using LLMGateway.Server.OAuth;

namespace LLMGateway.Tests;

public sealed class OAuthFlowTests
{
    [Fact]
    public void Pkce_uses_s256_and_base64url_encoding()
    {
        var challenge = PkceChallenge.Create();

        Assert.NotEmpty(challenge.CodeVerifier);
        Assert.NotEmpty(challenge.CodeChallenge);
        Assert.DoesNotContain("+", challenge.CodeVerifier);
        Assert.DoesNotContain("/", challenge.CodeVerifier);
        Assert.DoesNotContain("=", challenge.CodeVerifier);
        Assert.Equal(challenge.CodeChallenge, Base64UrlSha256(challenge.CodeVerifier));
    }

    [Fact]
    public void State_verification_is_rejected_for_tampering()
    {
        var state = PkceChallenge.CreateState();
        var hash = PkceChallenge.HashState(state);

        Assert.True(PkceChallenge.VerifyState(state, hash));
        Assert.False(PkceChallenge.VerifyState(state + "x", hash));
        Assert.False(PkceChallenge.VerifyState(state, hash + "x"));
    }

    [Fact]
    public void Transaction_store_is_one_shot_and_removes_expired_values()
    {
        var store = new InMemoryOAuthLoginTransactionStore();
        var transaction = new OAuthLoginTransaction("tx", OAuthProviderKind.Codex, "hash", "verifier", new Uri("http://127.0.0.1/"), DateTimeOffset.UtcNow.AddMinutes(1));

        Assert.True(store.TryAdd(transaction));
        Assert.True(store.TryTake("tx", out var taken));
        Assert.Equal(transaction, taken);
        Assert.False(store.TryTake("tx", out _));

        var expired = transaction with { TransactionId = "expired", ExpiresAtUtc = DateTimeOffset.UtcNow.AddMinutes(-1) };
        Assert.False(store.TryAdd(expired));
        Assert.Equal(0, store.RemoveExpired(DateTimeOffset.UtcNow));
    }

    [Fact]
    public async Task Loopback_listener_returns_callback_and_only_binds_loopback()
    {
        await using var listener = LoopbackOAuthCallbackListener.Start("tx");
        Assert.Contains(await Dns.GetHostAddressesAsync(listener.RedirectUri.Host), IPAddress.IsLoopback);
        Assert.Equal("localhost", listener.RedirectUri.Host);
        Assert.Equal("/auth/callback", listener.RedirectUri.AbsolutePath);
        Assert.Contains(listener.RedirectUri.Port, new[] { 1455, 1457 });

        using var client = new HttpClient();
        var callbackTask = listener.WaitAsync(TimeSpan.FromSeconds(5));
        var response = await client.GetAsync(new Uri(listener.RedirectUri, "?code=abc&state=xyz"));
        var callback = await callbackTask;

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("abc", callback.Code);
        Assert.Equal("xyz", callback.State);
        Assert.Contains("登录成功", await response.Content.ReadAsStringAsync());
    }

    private static string Base64UrlSha256(string value)
    {
        var bytes = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.ASCII.GetBytes(value));
        return Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    }
}
