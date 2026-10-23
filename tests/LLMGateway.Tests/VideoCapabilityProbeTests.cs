using LLMGateway.Core;
using LLMGateway.Server;
using LLMGateway.Server.Testing;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace LLMGateway.Tests;

public sealed class VideoCapabilityProbeTests
{
    [Theory]
    [InlineData("VIDEO_FRAME_READ")]
    [InlineData("VIDEO_UNREADABLE")]
    [InlineData("Cannot read video, so cannot reply VIDEO_FRAME_READ")]
    [InlineData("VIDEO_UNREADABLE (not VIDEO_FRAME_READ)")]
    [InlineData("VIDEO_FRAME_READ VIDEO_UNREADABLE")]
    public async Task Generic_video_probe_does_not_promote_model_self_report_to_pass(string answer)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        await using var upstream = builder.Build();
        var received = false;
        upstream.MapPost("/v1/chat/completions", async (HttpContext context) =>
        {
            using var request = await System.Text.Json.JsonDocument.ParseAsync(context.Request.Body);
            Assert.Equal("video_url", request.RootElement.GetProperty("messages")[0].GetProperty("content")[1].GetProperty("type").GetString());
            received = true;
            return Results.Json(new { choices = new[] { new { message = new { role = "assistant", content = answer }, finish_reason = "stop" } } });
        });
        await upstream.StartAsync();
        var provider = new Provider("local", "Local mock", upstream.Urls.First() + "/v1");
        var service = new ModelTestService(new TestConcurrencyGate(), new FakeCredentialResolver());

        var results = await service.RunAsync(provider, new ProviderModel("model", provider.Id, "mock-video"),
            [TestCapabilityKeys.Video], CancellationToken.None);

        Assert.True(received);
        Assert.Equal(TestStatus.Inconclusive, results[TestCapabilityKeys.Video].Status);
        Assert.DoesNotContain("frame_read", results[TestCapabilityKeys.Video].MetricJson!, StringComparison.Ordinal);
        await upstream.StopAsync();
    }

    private sealed class FakeCredentialResolver : IProviderCredentialResolver
    {
        public string GetProviderApiKey(string providerId) => "local-test-only";
    }
}
