using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using ZstdSharp;
using LLMGateway.Core;
using LLMGateway.Infrastructure;
using LLMGateway.Infrastructure.Persistence;
using LLMGateway.Server;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace LLMGateway.Tests;

/// <summary>
/// /v1/chat/completions 能力门回归：能力「未测（Unknown）」不等于「不支持（Unsupported）」。
/// 旧行为把两者一起拒绝，导致带图（含历史消息里的截图）的请求对未测视觉能力的模型
/// 直接 422——实测 DeepSeek 官方源本身支持图片，因此成功率被网关自己打成 0。
/// 使用临时数据目录 + 本地假上游，不触碰真实 %LOCALAPPDATA%\LLMGateway 与运行中的网关。
/// </summary>
public sealed class ChatCompletionCapabilityGateTests : IAsyncLifetime
{
    private const string ApiKey = "sk-local-capability-test";
    private const string UpstreamAnswer = "UPSTREAM_REACHED";
    private const string PngDataUrl = "data:image/png;base64,iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg==";

    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), "llm-gateway-capability-tests-" + Guid.NewGuid().ToString("N"));
    private readonly List<string> _upstreamBodies = [];
    private WebApplication _app = null!;
    private WebApplication _upstream = null!;
    private HttpClient _client = null!;

    public async Task InitializeAsync()
    {
        _upstream = await StartFakeUpstreamAsync();

        var dataDirectories = new LocalAppDataDirectoryProvider("LLMGateway", _tempDir);
        var repository = new SqliteGatewayConfigurationRepository(dataDirectories);
        await repository.InitializeAsync();

        var protector = new WindowsDpapiSecretProtector();
        await repository.UpsertLocalApiKeyAsync(new StoredLocalApiKey(
            "test-key", "Desktop", LocalApiKey.ComputeSecretHash(ApiKey), true, DateTime.UtcNow, null));
        await repository.UpsertProviderAsync(new StoredProvider(
            "stub-provider", "Stub Source", _upstream.Urls.First() + "/v1", protector.Protect("stub-secret"), true, 0));

        // 视觉能力未测：只有 TextGeneration 被声明 → Vision = Unknown（真实场景里绝大多数模型都是这个状态）。
        await repository.UpsertProviderModelAsync(new StoredProviderModel(
            "stub-unknown-vision", "stub-provider", "stub-upstream-unknown", "Image Unknown",
            GatewayConfigurationJson.SerializeCapabilities(CapabilityProfile.FromSupported(Capability.TextGeneration)),
            true, 0));
        // 视觉能力被显式标记为不支持：应当继续在网关侧拒绝。
        await repository.UpsertProviderModelAsync(new StoredProviderModel(
            "stub-unsupported-vision", "stub-provider", "stub-upstream-unsupported", "Image Unsupported",
            GatewayConfigurationJson.SerializeCapabilities(CapabilityProfile.FromStates(
                new Dictionary<Capability, CapabilityState>
                {
                    [Capability.TextGeneration] = CapabilityState.Supported,
                    [Capability.Vision] = CapabilityState.Unsupported,
                })),
            true, 1));

        foreach (var videoSupported in new[] { true, false })
        {
            await repository.UpsertProviderModelAsync(new StoredProviderModel(
                "stub-video-" + videoSupported, "stub-provider", "stub-video", "Video " + videoSupported,
                GatewayConfigurationJson.SerializeCapabilities(CapabilityProfile.FromStates(
                    new Dictionary<Capability, CapabilityState>
                    {
                        [Capability.TextGeneration] = CapabilityState.Supported,
                        [Capability.Vision] = videoSupported ? CapabilityState.Unsupported : CapabilityState.Supported,
                        [Capability.Video] = videoSupported ? CapabilityState.Supported : CapabilityState.Unsupported
                    })), true, 2));
        }

        await repository.UpsertProviderModelAsync(new StoredProviderModel(
            "stub-name-casing", "stub-provider", "deepseek-Flash", "deepseek-flash",
            GatewayConfigurationJson.SerializeCapabilities(CapabilityProfile.FromSupported(Capability.TextGeneration)),
            true, 3));

        _app = GatewayHost.CreateHost("http://127.0.0.1:0", dataDirectories);
        await _app.StartAsync();
        _client = new HttpClient { BaseAddress = new Uri(_app.Urls.First()) };
    }

    public async Task DisposeAsync()
    {
        _client?.Dispose();
        if (_app is not null)
        {
            await _app.StopAsync();
            await _app.DisposeAsync();
        }

        if (_upstream is not null)
        {
            await _upstream.StopAsync();
            await _upstream.DisposeAsync();
        }

        try
        {
            Directory.Delete(_tempDir, recursive: true);
        }
        catch
        {
            // 临时目录清理失败不影响测试结论。
        }
    }

    [Fact]
    public async Task ImageRequest_WithUnknownVisionCapability_IsForwardedToUpstream()
    {
        const string model = "Stub Source/Image Unknown";
        var (status, body) = await PostAsync(ImageRequestBody(model));

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Contains(UpstreamAnswer, body, StringComparison.Ordinal);
        var forwarded = Assert.Single(_upstreamBodies);
        Assert.Contains("image_url", forwarded, StringComparison.Ordinal);
        Assert.Contains("stub-upstream-unknown", forwarded, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ImageRequest_WithUnsupportedVisionCapability_IsRejectedWithCapabilityName()
    {
        var (status, body) = await PostAsync(ImageRequestBody("Stub Source/Image Unsupported"));

        Assert.Equal(HttpStatusCode.UnprocessableEntity, status);
        Assert.Contains("provider_model_capability_mismatch", body, StringComparison.Ordinal);
        // 错误信息必须点名是哪个能力不满足，否则用户无法自查。
        Assert.Contains("Vision", body, StringComparison.Ordinal);
        Assert.Empty(_upstreamBodies);
    }

    [Fact]
    public async Task TextRequest_WithUnsupportedVisionCapability_StillReachesUpstream()
    {
        const string model = "Stub Source/Image Unsupported";
        var payload = "{\"model\":\"" + model + "\",\"messages\":[{\"role\":\"user\",\"content\":\"hi\"}],\"max_tokens\":8}";
        var (status, body) = await PostAsync(payload);

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Contains(UpstreamAnswer, body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Large_zstd_request_is_forwarded_through_the_normal_chat_route()
    {
        const string userMessagePrefix = "你好🌱";
        var userMessage = userMessagePrefix + new string('x', 1024 * 1024);
        var payload = JsonSerializer.Serialize(new
        {
            model = "Stub Source/Image Unknown",
            messages = new[] { new { role = "user", content = userMessage } },
            max_tokens = 8
        });
        using var request = new HttpRequestMessage(HttpMethod.Post, "/v1/chat/completions");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", ApiKey);
        request.Content = new ByteArrayContent(CompressZstd(Encoding.UTF8.GetBytes(payload)));
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        request.Content.Headers.ContentEncoding.Add("zstd");

        using var response = await _client.SendAsync(request);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains(UpstreamAnswer, await response.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        using var forwarded = JsonDocument.Parse(Assert.Single(_upstreamBodies));
        Assert.Equal("stub-upstream-unknown", forwarded.RootElement.GetProperty("model").GetString());
        Assert.Equal(userMessage, forwarded.RootElement.GetProperty("messages")[0].GetProperty("content").GetString());
    }

    [Theory]
    [InlineData(true, HttpStatusCode.OK)]
    [InlineData(false, HttpStatusCode.UnprocessableEntity)]
    public async Task Video_requires_video_capability_independently_of_vision(bool videoSupported, HttpStatusCode expected)
    {
        var payload = "{\"model\":\"Stub Source/Video " + videoSupported + "\",\"messages\":[{\"role\":\"user\",\"content\":[{\"type\":\"video_url\",\"video_url\":{\"url\":\"https://example.com/v.mp4\"}}]}]}";
        var (status, body) = await PostAsync(payload);
        Assert.Equal(expected, status);
        if (videoSupported)
            Assert.Contains("video_url", Assert.Single(_upstreamBodies), StringComparison.Ordinal);
        else
        {
            Assert.Contains("Video", body, StringComparison.Ordinal);
            Assert.Empty(_upstreamBodies);
        }
    }

    [Fact]
    public async Task Image_requires_vision_without_requiring_video()
    {
        var (status, _) = await PostAsync(ImageRequestBody("Stub Source/Video False"));
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Single(_upstreamBodies);
    }

    [Theory]
    [InlineData("Stub Source/DeepSeek-Flash")]
    [InlineData("Stub Source/deepseek-flash")]
    public async Task Formatted_and_legacy_names_send_the_exact_upstream_model_id(string publicId)
    {
        var payload = JsonSerializer.Serialize(new
        {
            model = publicId,
            messages = new[] { new { role = "user", content = "hi" } },
            max_tokens = 8
        });

        var (status, body) = await PostAsync(payload);

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Contains(UpstreamAnswer, body, StringComparison.Ordinal);
        using var forwarded = JsonDocument.Parse(Assert.Single(_upstreamBodies));
        Assert.Equal("deepseek-Flash", forwarded.RootElement.GetProperty("model").GetString());
    }

    private static string ImageRequestBody(string model) =>
        "{\"model\":\"" + model + "\",\"max_tokens\":8,\"messages\":[{\"role\":\"user\",\"content\":[" +
        "{\"type\":\"text\",\"text\":\"what is this\"}," +
        "{\"type\":\"image_url\",\"image_url\":{\"url\":\"" + PngDataUrl + "\"}}]}]}";

    private static byte[] CompressZstd(byte[] value)
    {
        using var compressor = new Compressor();
        return compressor.Wrap(value).ToArray();
    }

    private async Task<(HttpStatusCode Status, string Body)> PostAsync(string payload)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/v1/chat/completions");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", ApiKey);
        request.Content = new StringContent(payload, Encoding.UTF8, "application/json");
        var response = await _client.SendAsync(request);
        var body = await response.Content.ReadAsStringAsync();
        return (response.StatusCode, body);
    }

    /// <summary>本地假上游：记录收到的请求体并返回一个可识别的非流式完成响应。</summary>
    private async Task<WebApplication> StartFakeUpstreamAsync()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        var app = builder.Build();
        app.MapPost("/v1/chat/completions", async (HttpContext context) =>
        {
            using var reader = new StreamReader(context.Request.Body);
            _upstreamBodies.Add(await reader.ReadToEndAsync());
            return Results.Json(new
            {
                id = "stub-completion",
                @object = "chat.completion",
                model = "stub-upstream",
                choices = new[]
                {
                    new { index = 0, message = new { role = "assistant", content = UpstreamAnswer }, finish_reason = "stop" },
                },
                usage = new { prompt_tokens = 1, completion_tokens = 1, total_tokens = 2 },
            });
        });
        await app.StartAsync();
        return app;
    }
}
