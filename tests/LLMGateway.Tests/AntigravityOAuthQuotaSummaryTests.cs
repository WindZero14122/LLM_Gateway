using System.Net;
using System.Text;
using System.Text.Json;
using LLMGateway.Core.Antigravity;
using LLMGateway.Providers.Antigravity;

namespace LLMGateway.Tests;

public sealed class AntigravityOAuthQuotaSummaryTests
{
    [Theory]
    [InlineData("Gemini 2.5 Pro", AntigravityModelFamily.Gemini)]
    [InlineData("Claude 3.7 Sonnet", AntigravityModelFamily.ClaudeGpt)]
    [InlineData("GPT-4.1", AntigravityModelFamily.ClaudeGpt)]
    public void Classifies_named_model_groups(string displayName, string expectedFamily)
        => Assert.Equal(expectedFamily, AntigravityModelFamily.FromGroupName(displayName));

    [Fact]
    public async Task Client_posts_saved_project_and_parses_dynamic_quota_groups()
    {
        const string payload = """
            {
              "response": {
                "planType": "pro",
                "groups": [
                  { "displayName": "Gemini Models", "buckets": [
                    { "id": "five-hour", "displayName": "5 hours", "remaining": { "case": "remainingFraction", "value": 0.625 }, "window": "5h", "resetTime": "2026-10-04T12:00:00Z" },
                    { "id": "weekly", "displayName": "Weekly", "remainingFraction": 0.4, "window": "weekly" }
                  ]},
                  { "displayName": "Claude/GPT", "buckets": [
                    { "id": "weekly", "displayName": "Weekly", "remainingFraction": 0.8, "window": "weekly" }
                  ]}
                ]
              }
            }
            """;
        Uri? capturedUri = null;
        string? capturedScheme = null;
        string? capturedToken = null;
        string? capturedBody = null;
        var endpoint = new Uri("https://quota.test/v1internal:retrieveUserQuotaSummary");
        using var httpClient = new HttpClient(new StubHandler(request =>
        {
            capturedUri = request.RequestUri;
            capturedScheme = request.Headers.Authorization?.Scheme;
            capturedToken = request.Headers.Authorization?.Parameter;
            capturedBody = request.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(payload, Encoding.UTF8, "application/json") };
        }));
        var options = AntigravityOAuthOptions.CreateDefault() with { QuotaSummaryEndpoint = endpoint };
        var client = new AntigravityOAuthClient(httpClient, options);

        var snapshot = await client.RetrieveQuotaSummaryAsync("access-token", "saved-project", "user@example.test");

        Assert.Equal(endpoint, capturedUri);
        Assert.Equal("Bearer", capturedScheme);
        Assert.Equal("access-token", capturedToken);
        using var requestJson = JsonDocument.Parse(capturedBody!);
        Assert.Equal("saved-project", requestJson.RootElement.GetProperty("project").GetString());
        Assert.Equal("user@example.test", snapshot.AccountDisplayName);
        Assert.Equal(AntigravityQuotaSource.OAuth, snapshot.Source);
        Assert.Equal(AntigravityQuotaIdentityStatus.Verified, snapshot.IdentityStatus);
        Assert.Equal("pro", snapshot.PlanType);
        Assert.Equal(2, snapshot.Groups.Count);
        Assert.Equal(AntigravityModelFamily.Gemini, snapshot.Groups[0].ModelFamily);
        Assert.Equal(AntigravityModelFamily.ClaudeGpt, snapshot.Groups[1].ModelFamily);
        Assert.Equal(62.5m, snapshot.Groups[0].Buckets[0].GetRemainingPercent());
        Assert.Equal(300, snapshot.Groups[0].Buckets[0].GetWindowMinutes());
        Assert.Equal(10_080, snapshot.Groups[0].Buckets[1].GetWindowMinutes());
    }

    [Theory]
    [InlineData("{\"code\":13,\"message\":\"unavailable\"}")]
    [InlineData("{\"response\":{\"groups\":[]}}")]
    [InlineData("not-json")]
    public async Task Client_rejects_invalid_or_error_quota_summaries(string payload)
    {
        using var httpClient = new HttpClient(new StubHandler(_ =>
            new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(payload, Encoding.UTF8, "application/json") }));
        var client = new AntigravityOAuthClient(httpClient, AntigravityOAuthOptions.CreateDefault());

        await Assert.ThrowsAsync<AntigravityQuotaSummaryException>(() =>
            client.RetrieveQuotaSummaryAsync("access-token", "saved-project", null));
    }

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(respond(request));
    }
}
