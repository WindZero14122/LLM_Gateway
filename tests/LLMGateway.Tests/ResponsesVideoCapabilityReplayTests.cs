using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using LLMGateway.Core;
using LLMGateway.Infrastructure;
using LLMGateway.Infrastructure.Persistence;
using LLMGateway.Server;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace LLMGateway.Tests;

public sealed class ResponsesVideoCapabilityReplayTests
{
    [Theory]
    [InlineData(false, UpstreamProtocol.ChatCompletions, false)]
    [InlineData(false, UpstreamProtocol.ChatCompletions, true)]
    [InlineData(true, UpstreamProtocol.ChatCompletions, false)]
    [InlineData(true, UpstreamProtocol.ChatCompletions, true)]
    [InlineData(false, UpstreamProtocol.Responses, false)]
    [InlineData(false, UpstreamProtocol.Responses, true)]
    [InlineData(true, UpstreamProtocol.Responses, false)]
    [InlineData(true, UpstreamProtocol.Responses, true)]
    public async Task Screenshot_in_tool_history_requires_vision_and_survives_route_switch(
        bool portable, UpstreamProtocol protocol, bool visionSupported)
    {
        await using var fixture = await Fixture.StartAsync(portable, protocol, vision: true);
        const string firstRequest = """
            {"model":"Stub/Source","input":[
              {"role":"user","content":"Inspect the fixture"},
              {"type":"function_call","call_id":"screen","name":"js","arguments":"{}"},
              {"type":"function_call_output","call_id":"screen","output":[
                {"type":"input_text","text":"Fixture screenshot"},
                {"type":"input_image","image_url":"data:image/png;base64,AQID"}]}]}
            """;
        using var first = await fixture.PostAsync(firstRequest);
        var firstBody = await first.Content.ReadAsStringAsync();
        Assert.True(first.StatusCode == HttpStatusCode.OK, firstBody);
        using var firstJson = JsonDocument.Parse(firstBody);
        using var second = await fixture.PostAsync(JsonSerializer.Serialize(new
        {
            model = "Stub/" + (visionSupported ? "Supported" : "Unsupported"),
            previous_response_id = firstJson.RootElement.GetProperty("id").GetString(), input = "What did you see?"
        }));
        var secondBody = await second.Content.ReadAsStringAsync();
        if (!visionSupported)
        {
            Assert.Equal(HttpStatusCode.UnprocessableEntity, second.StatusCode);
            Assert.Contains("provider_model_capability_mismatch", secondBody);
            Assert.Contains("Vision", secondBody);
            Assert.Single(fixture.UpstreamBodies);
            return;
        }
        Assert.True(second.StatusCode == HttpStatusCode.OK, secondBody);
        Assert.Equal(2, fixture.UpstreamBodies.Count);
        using var upstream = JsonDocument.Parse(fixture.UpstreamBodies[1]);
        Assert.False(upstream.RootElement.TryGetProperty("previous_response_id", out _));
        Assert.Contains("data:image/png;base64,AQID", fixture.UpstreamBodies[1]);
        Assert.Contains(protocol == UpstreamProtocol.Responses ? "input_image" : "image_url", fixture.UpstreamBodies[1]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Race_route_preserves_custom_tool_screenshot_observations(bool portable)
    {
        await using var fixture = await Fixture.StartAsync(portable, UpstreamProtocol.ChatCompletions, vision: true);
        const string request = """
            {"model":"ScreenshotPool","input":[
              {"role":"user","content":"Inspect the fixture"},
              {"type":"custom_tool_call","call_id":"screen","name":"js","input":"fixture()"},
              {"type":"custom_tool_call_output","call_id":"screen","output":[
                {"type":"input_image","image_url":"data:image/png;base64,AQID"}]}]}
            """;
        using var response = await fixture.PostAsync(request);
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.OK, body);
        using var upstream = JsonDocument.Parse(Assert.Single(fixture.UpstreamBodies));
        var messages = upstream.RootElement.GetProperty("messages");
        Assert.Equal(new[] { "user", "assistant", "tool", "user" },
            messages.EnumerateArray().Select(message => message.GetProperty("role").GetString()));
        Assert.Equal("data:image/png;base64,AQID", messages[3].GetProperty("content")[1].GetProperty("image_url").GetProperty("url").GetString());
    }

    [Theory]
    [InlineData(false, UpstreamProtocol.ChatCompletions, false)]
    [InlineData(false, UpstreamProtocol.ChatCompletions, true)]
    [InlineData(true, UpstreamProtocol.ChatCompletions, false)]
    [InlineData(true, UpstreamProtocol.ChatCompletions, true)]
    [InlineData(false, UpstreamProtocol.Responses, false)]
    [InlineData(false, UpstreamProtocol.Responses, true)]
    [InlineData(true, UpstreamProtocol.Responses, false)]
    [InlineData(true, UpstreamProtocol.Responses, true)]
    public async Task Text_continuation_checks_video_added_by_cross_route_history(
        bool portable, UpstreamProtocol protocol, bool videoSupported)
    {
        await using var fixture = await Fixture.StartAsync(portable, protocol);
        using var first = await fixture.PostAsync(VideoRequest("Source"));
        var firstBody = await first.Content.ReadAsStringAsync();
        Assert.True(first.StatusCode == HttpStatusCode.OK, firstBody);
        using var firstDocument = JsonDocument.Parse(firstBody);
        var previousId = firstDocument.RootElement.GetProperty("id").GetString();
        Assert.Single(fixture.UpstreamBodies);

        var target = videoSupported ? "Supported" : "Unsupported";
        using var second = await fixture.PostAsync(JsonSerializer.Serialize(new
        {
            model = "Stub/" + target, previous_response_id = previousId, input = "Describe the video again.", stream = false
        }));
        var secondBody = await second.Content.ReadAsStringAsync();
        if (!videoSupported)
        {
            Assert.Equal(HttpStatusCode.UnprocessableEntity, second.StatusCode);
            Assert.Contains("provider_model_capability_mismatch", secondBody, StringComparison.Ordinal);
            Assert.Contains("Video", secondBody, StringComparison.Ordinal);
            Assert.Single(fixture.UpstreamBodies);
            return;
        }

        Assert.True(second.StatusCode == HttpStatusCode.OK, secondBody);
        Assert.Equal(2, fixture.UpstreamBodies.Count);
        using var forwarded = JsonDocument.Parse(fixture.UpstreamBodies[1]);
        Assert.False(forwarded.RootElement.TryGetProperty("previous_response_id", out _));
        Assert.Contains(protocol == UpstreamProtocol.Responses ? "input_video" : "video_url",
            forwarded.RootElement.GetRawText(), StringComparison.Ordinal);
        Assert.Contains("https://media.example.com/video.mp4", forwarded.RootElement.GetRawText(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false, UpstreamProtocol.ChatCompletions)]
    [InlineData(true, UpstreamProtocol.ChatCompletions)]
    [InlineData(false, UpstreamProtocol.Responses)]
    [InlineData(true, UpstreamProtocol.Responses)]
    public async Task Missing_history_is_reported_before_video_capability_rejection(bool portable, UpstreamProtocol protocol)
    {
        await using var fixture = await Fixture.StartAsync(portable, protocol);
        using var response = await fixture.PostAsync(VideoRequest("Unsupported", "resp-not-stored"));
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Contains("previous_response_unavailable", await response.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        Assert.Empty(fixture.UpstreamBodies);
    }

    [Fact]
    public async Task Authentication_is_checked_before_history_or_video_capabilities()
    {
        await using var fixture = await Fixture.StartAsync(true, UpstreamProtocol.ChatCompletions);
        using var response = await fixture.PostAsync(VideoRequest("Unsupported", "resp-not-stored"), "invalid-key");
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Empty(fixture.UpstreamBodies);
    }

    private static string VideoRequest(string model, string? previousId = null)
        => JsonSerializer.Serialize(new
        {
            model = "Stub/" + model, previous_response_id = previousId, stream = false,
            input = new[] { new { role = "user", content = new[] { new { type = "input_video", video_url = "https://media.example.com/video.mp4" } } } }
        }, new JsonSerializerOptions { DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull });

    private sealed class Fixture : IAsyncDisposable
    {
        private const string ApiKey = "sk-video-replay-test";
        private readonly string _root = Path.Combine(Path.GetTempPath(), "llmgateway-video-replay-" + Guid.NewGuid().ToString("N"));
        private WebApplication _upstream = null!;
        private WebApplication _gateway = null!;
        private HttpClient _client = null!;
        public List<string> UpstreamBodies { get; } = [];

        public static async Task<Fixture> StartAsync(bool portable, UpstreamProtocol protocol, bool vision = false)
        {
            var fixture = new Fixture();
            try
            {
                await fixture.InitializeAsync(portable, protocol, vision);
                return fixture;
            }
            catch
            {
                await fixture.DisposeAsync();
                throw;
            }
        }

        private async Task InitializeAsync(bool portable, UpstreamProtocol protocol, bool vision)
        {
            var builder = WebApplication.CreateBuilder();
            builder.WebHost.UseUrls("http://127.0.0.1:0");
            builder.Logging.ClearProviders();
            _upstream = builder.Build();
            _upstream.MapPost("/v1/chat/completions", async (HttpContext context) =>
            {
                await CaptureAsync(context);
                using var request = JsonDocument.Parse(UpstreamBodies[^1]);
                if (request.RootElement.TryGetProperty("stream", out var stream) && stream.ValueKind == JsonValueKind.True)
                {
                    context.Response.ContentType = "text/event-stream";
                    var chunk = JsonSerializer.Serialize(new
                    {
                        id = "chatcmpl-screen", choices = new[] { new { index = 0,
                            delta = new { role = "assistant", content = "Fixture screenshot observed." }, finish_reason = "stop" } },
                        usage = new { prompt_tokens = 5, completion_tokens = 2, total_tokens = 7 }
                    });
                    await context.Response.WriteAsync("data: " + chunk + "\n\ndata: [DONE]\n\n");
                    return Results.Empty;
                }
                return Results.Json(new
                {
                    id = "chatcmpl-video-" + UpstreamBodies.Count, @object = "chat.completion",
                    choices = new[] { new { index = 0, message = new { role = "assistant", content = "Video description." }, finish_reason = "stop" } },
                    usage = new { prompt_tokens = 5, completion_tokens = 2, total_tokens = 7 }
                });
            });
            _upstream.MapPost("/v1/responses", async (HttpContext context) =>
            {
                await CaptureAsync(context);
                return Results.Json(new
                {
                    id = "resp-video-" + UpstreamBodies.Count, @object = "response", status = "completed",
                    output = new[] { new { type = "message", role = "assistant", content = new[] { new { type = "output_text", text = "Video description." } } } },
                    usage = new { input_tokens = 5, output_tokens = 2, total_tokens = 7 }
                });
            });
            await _upstream.StartAsync();
            var directories = new LocalAppDataDirectoryProvider("LLMGateway", _root);
            var repository = new SqliteGatewayConfigurationRepository(directories);
            await repository.InitializeAsync();
            await repository.SetAppSettingAsync(GatewayRuntimeConfiguration.PortableContextSettingKey, portable ? "true" : "false");
            await repository.UpsertLocalApiKeyAsync(new StoredLocalApiKey(
                "local", "Video replay tests", LocalApiKey.ComputeSecretHash(ApiKey), true, DateTime.UtcNow, null));
            await repository.UpsertProviderAsync(new StoredProvider(
                "stub", "Stub", _upstream.Urls.First() + "/v1", new WindowsDpapiSecretProtector().Protect("fake-secret"), true, 0,
                Protocol: protocol));
            foreach (var name in new[] { "Source", "Supported", "Unsupported" })
            {
                await repository.UpsertProviderModelAsync(new StoredProviderModel(
                    name.ToLowerInvariant(), "stub", name.ToLowerInvariant(), name,
                    GatewayConfigurationJson.SerializeCapabilities(CapabilityProfile.FromStates(new Dictionary<Capability, CapabilityState>
                    {
                        [Capability.TextGeneration] = CapabilityState.Supported,
                        [Capability.Video] = name == "Unsupported" ? CapabilityState.Unsupported : CapabilityState.Supported,
                        [Capability.Vision] = vision && name != "Unsupported" ? CapabilityState.Supported : CapabilityState.Unsupported,
                        [Capability.ToolCalling] = CapabilityState.Supported
                    })), true, 0));
            }
            await repository.UpsertRacePoolAsync(new StoredRacePool("screenshot-pool", "Screenshot Pool", false,
                [new StoredRacePoolMember("screenshot-member", "screenshot-pool", "supported", 0, true)]));
            await repository.UpsertExposedModelAsync(new StoredExposedModel(
                "screenshot-exposed", "ScreenshotPool", "Screenshot Pool", "Race", null, null, true, 0, "screenshot-pool"));
            _gateway = GatewayHost.CreateHost("http://127.0.0.1:0", directories);
            await _gateway.StartAsync();
            _client = new HttpClient { BaseAddress = new Uri(_gateway.Urls.First()) };
        }

        private async Task CaptureAsync(HttpContext context)
        {
            using var reader = new StreamReader(context.Request.Body);
            UpstreamBodies.Add(await reader.ReadToEndAsync());
        }

        public async Task<HttpResponseMessage> PostAsync(string payload, string apiKey = ApiKey)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, "/v1/responses")
            {
                Content = new StringContent(payload, Encoding.UTF8, "application/json")
            };
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
            return await _client.SendAsync(request);
        }

        public async ValueTask DisposeAsync()
        {
            _client?.Dispose();
            if (_gateway is not null) { await _gateway.StopAsync(); await _gateway.DisposeAsync(); }
            if (_upstream is not null) { await _upstream.StopAsync(); await _upstream.DisposeAsync(); }
            try { Directory.Delete(_root, recursive: true); } catch { }
        }
    }
}
