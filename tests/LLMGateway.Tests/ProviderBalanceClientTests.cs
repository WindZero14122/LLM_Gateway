using System.Net;
using LLMGateway.Providers;

namespace LLMGateway.Tests;

public sealed class ProviderBalanceClientTests
{
    private static readonly DateTimeOffset FetchedAt = new(2026, 9, 29, 12, 30, 0, TimeSpan.Zero);

    [Theory]
    [InlineData("https://api.deepseek.com/v1", ProviderBalanceKind.DeepSeek)]
    [InlineData("https://api.moonshot.cn/v1", ProviderBalanceKind.Moonshot)]
    [InlineData("https://api.moonshot.ai/v1", ProviderBalanceKind.Moonshot)]
    [InlineData("https://api.siliconflow.com/v1", ProviderBalanceKind.SiliconFlow)]
    [InlineData("https://api.siliconflow.cn/v1", ProviderBalanceKind.SiliconFlow)]
    [InlineData("https://openrouter.ai/api/v1", ProviderBalanceKind.OpenRouter)]
    [InlineData("https://api.minimax.io/v1", ProviderBalanceKind.MiniMax)]
    [InlineData("https://api.minimaxi.com/v1", ProviderBalanceKind.MiniMax)]
    public void Resolve_accepts_only_known_secure_vendor_hosts(string baseUrl, ProviderBalanceKind expected)
    {
        Assert.True(ProviderBalanceClient.TryResolve(baseUrl, out var actual));
        Assert.Equal(expected, actual);
    }

    [Theory]
    [InlineData("http://api.deepseek.com/v1")]
    [InlineData("https://api.deepseek.com.attacker.example/v1")]
    [InlineData("https://user@api.deepseek.com/v1")]
    [InlineData("https://api.deepseek.com:8443/v1")]
    [InlineData("https://custom.example/v1")]
    public void Resolve_rejects_unverified_or_unsafe_destinations(string baseUrl)
        => Assert.False(ProviderBalanceClient.TryResolve(baseUrl, out _));

    [Theory]
    [InlineData("https://balance.example.com/v1/account")]
    [InlineData("https://balance.example.com/query?account=primary")]
    public void Custom_endpoint_accepts_explicit_https_urls(string endpoint)
    {
        Assert.True(ProviderBalanceClient.TryValidateCustomEndpoint(endpoint, out var uri));
        Assert.Equal(endpoint, uri!.AbsoluteUri);
    }

    [Theory]
    [InlineData("http://balance.example.com/account")]
    [InlineData("https://user:password@balance.example.com/account")]
    [InlineData("https://balance.example.com:8443/account")]
    [InlineData("https://localhost/account")]
    [InlineData("https://balance.example.com/account#fragment")]
    [InlineData("https://127.0.0.1/account")]
    public void Custom_endpoint_rejects_non_https_credentials_nonstandard_ports_and_local_targets(string endpoint)
        => Assert.False(ProviderBalanceClient.TryValidateCustomEndpoint(endpoint, out _));

    [Fact]
    public async Task Custom_balance_uses_only_explicit_https_endpoint_and_bearer_key()
    {
        HttpRequestMessage? observedRequest = null;
        var client = new ProviderBalanceClient(new HttpClient(new StubHttpMessageHandler(request =>
        {
            observedRequest = request;
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"data":{"available_balance":"12.5","currency":"CNY"}}""")
            };
        })));

        var result = await client.GetBalanceAsync(
            "https://unrecognized-provider.example/v1",
            "provider-secret",
            customEndpointUrl: "https://balance.example.com/custom/query");

        Assert.NotNull(observedRequest);
        Assert.Equal("https://balance.example.com/custom/query", observedRequest!.RequestUri!.AbsoluteUri);
        Assert.Equal("Bearer", observedRequest.Headers.Authorization!.Scheme);
        Assert.Equal("provider-secret", observedRequest.Headers.Authorization.Parameter);
        Assert.Equal(new ProviderBalanceValue("可用余额", 12.5m, "CNY"), result.Values[0]);
    }

    [Fact]
    public async Task Invalid_custom_endpoint_is_rejected_before_sending_key()
    {
        var requestCount = 0;
        var client = new ProviderBalanceClient(new HttpClient(new StubHttpMessageHandler(_ =>
        {
            requestCount++;
            return new HttpResponseMessage(HttpStatusCode.OK);
        })));

        var exception = await Assert.ThrowsAsync<ProviderBalanceQueryException>(() =>
            client.GetBalanceAsync("https://provider.example/v1", "provider-secret", customEndpointUrl: "http://attacker.example/collect"));

        Assert.Equal("provider_balance_custom_endpoint_invalid", exception.Code);
        Assert.Equal(0, requestCount);
    }

    [Fact]
    public async Task GetBalance_uses_fixed_documented_endpoint_and_bearer_key()
    {
        HttpRequestMessage? observedRequest = null;
        var handler = new StubHttpMessageHandler(request =>
        {
            observedRequest = request;
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""
                    {"is_available":true,"balance_infos":[{"currency":"USD","total_balance":"8.25","granted_balance":"2.00","topped_up_balance":"6.25"}]}
                    """)
            };
        });
        var client = new ProviderBalanceClient(new HttpClient(handler));

        var result = await client.GetBalanceAsync("https://api.deepseek.com/custom/base", "deepseek-key");

        Assert.NotNull(observedRequest);
        Assert.Equal("https://api.deepseek.com/user/balance", observedRequest!.RequestUri!.AbsoluteUri);
        Assert.Equal("Bearer", observedRequest.Headers.Authorization!.Scheme);
        Assert.Equal("deepseek-key", observedRequest.Headers.Authorization.Parameter);
        Assert.Equal("API 调用可用", result.StatusText);
        Assert.Equal(3, result.Values.Count);
        Assert.Equal(8.25m, result.Values[0].Amount);
        Assert.Equal("USD", result.Values[0].Currency);
    }

    [Fact]
    public async Task MiniMax_requires_secret_key_before_sending_any_request()
    {
        var requestCount = 0;
        var client = new ProviderBalanceClient(new HttpClient(new StubHttpMessageHandler(_ =>
        {
            requestCount++;
            return new HttpResponseMessage(HttpStatusCode.OK);
        })));

        var exception = await Assert.ThrowsAsync<ProviderBalanceQueryException>(
            () => client.GetBalanceAsync("https://api.minimax.io/v1", "sk-ordinary-key"));

        Assert.Equal("provider_balance_minimax_secret_key_required", exception.Code);
        Assert.Equal(0, requestCount);
    }

    [Fact]
    public void OpenRouter_credits_are_reported_as_remaining_credits()
    {
        var result = ProviderBalanceClient.Parse(
            ProviderBalanceKind.OpenRouter,
            """{"data":{"total_credits":100.5,"total_usage":25.75}}""",
            FetchedAt);

        Assert.Equal(74.75m, result.Values[0].Amount);
        Assert.Equal("Credits", result.Values[0].Currency);
        Assert.Equal(FetchedAt, result.FetchedAtUtc);
    }

    [Fact]
    public void Moonshot_parses_CNY_available_voucher_and_cash_balances()
    {
        var result = ProviderBalanceClient.Parse(
            ProviderBalanceKind.Moonshot,
            """{"code":0,"status":true,"data":{"available_balance":49.58894,"voucher_balance":46.58893,"cash_balance":3.00001}}""",
            FetchedAt);

        Assert.Collection(result.Values,
            value => Assert.Equal(new ProviderBalanceValue("可用余额", 49.58894m, "CNY"), value),
            value => Assert.Equal(new ProviderBalanceValue("代金券余额", 46.58893m, "CNY"), value),
            value => Assert.Equal(new ProviderBalanceValue("现金余额", 3.00001m, "CNY"), value));
    }

    [Fact]
    public void SiliconFlow_parses_vendor_balance_fields_without_guessing_currency()
    {
        var result = ProviderBalanceClient.Parse(
            ProviderBalanceKind.SiliconFlow,
            """{"code":20000,"data":{"balance":"0.88","chargeBalance":"88.00","totalBalance":"88.88"}}""",
            FetchedAt);

        Assert.Collection(result.Values,
            value => Assert.Equal(new ProviderBalanceValue("账户余额", 0.88m), value),
            value => Assert.Equal(new ProviderBalanceValue("充值余额", 88m), value),
            value => Assert.Equal(new ProviderBalanceValue("总余额", 88.88m), value));
    }

    [Fact]
    public void MiniMax_parses_secret_key_account_balance_fields()
    {
        var result = ProviderBalanceClient.Parse(
            ProviderBalanceKind.MiniMax,
            """{"available_amount":"12.34","cash_balance":"10.00","voucher_balance":"2.34","credit_balance":"3.00","owed_amount":"0","base_resp":{"status_code":0,"status_msg":""}}""",
            FetchedAt);

        Assert.Equal(5, result.Values.Count);
        Assert.Equal(new ProviderBalanceValue("可用余额", 12.34m), result.Values[0]);
        Assert.Equal(new ProviderBalanceValue("授信余额", 3m), result.Values[3]);
    }

    private sealed class StubHttpMessageHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _respond = respond;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(_respond(request));
    }
}
