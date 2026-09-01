using System.Net;
using LLMGateway.Providers.Antigravity;

namespace LLMGateway.Tests;

public sealed class AntigravityOAuthProbeTests
{
    [Fact]
    public async Task Probe_reports_reachable_json_without_sending_authorization()
    {
        HttpRequestMessage? captured = null;
        var handler = new Handler(request =>
        {
            captured = request;
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{}", System.Text.Encoding.UTF8, "application/json")
            };
        });

        var result = await new AntigravityOAuthProbe(new HttpClient(handler)).ProbeAsync(new Uri("https://example.test/metadata"));

        Assert.True(result.IsReachable);
        Assert.Equal("metadata_endpoint_reachable", result.Code);
        Assert.Null(captured!.Headers.Authorization);
    }

    [Fact]
    public async Task Probe_maps_authentication_required_without_leaking_body()
    {
        var handler = new Handler(_ => new HttpResponseMessage(HttpStatusCode.Unauthorized)
        {
            Content = new StringContent("secret-provider-detail")
        });

        var result = await new AntigravityOAuthProbe(new HttpClient(handler)).ProbeAsync(new Uri("https://example.test/metadata"));

        Assert.False(result.IsReachable);
        Assert.Equal("authentication_required", result.Code);
        Assert.DoesNotContain("secret-provider-detail", result.Code);
    }

    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> callback) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(callback(request));
    }
}
