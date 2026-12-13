using System.Net;
using System.Text;
using System.Text.Json;
using LLMGateway.Core;
using LLMGateway.Core.Usage;
using LLMGateway.Infrastructure;
using LLMGateway.Infrastructure.Persistence;
using LLMGateway.Providers;
using LLMGateway.Server;
using LLMGateway.Server.Mcp;
using LLMGateway.Server.OAuth;
using LLMGateway.Server.Search;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.AspNetCore.Http;

namespace LLMGateway.Tests;

/// <summary>describe_image 业务逻辑：模型解析、payload、JSON 校验、记账（不启完整 MCP client）。</summary>
public sealed class ImageRecognitionToolsTests
{
    private const string TinyPngDataUrl = "data:image/png;base64,iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg==";
    private const string ValidJsonAnswer = """
        ```json
        {"image_summary":"蓝底圆形","texts":[],"elements":[],"relationships":[],"metadata":[]}
        ```
        """;

    [Fact]
    public async Task DescribeImage_WithoutVisionModel_ThrowsNoVisionModel()
    {
        await using var fixture = await TestFixture.CreateAsync(includeVision: false);
        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            fixture.Tools.DescribeImageAsync(TinyPngDataUrl));
        Assert.Equal("no_vision_model_configured", exception.Message);
    }

    [Fact]
    public async Task DescribeImage_AutoSelectsFirstVisionModel()
    {
        await using var fixture = await TestFixture.CreateAsync(includeVision: true);
        fixture.UpstreamClient.ResponseBody = SuccessBody(ValidJsonAnswer, usage: "{\"prompt_tokens\":12,\"completion_tokens\":8,\"total_tokens\":20}");
        var result = await fixture.Tools.DescribeImageAsync(TinyPngDataUrl);
        Assert.Contains("\"image_summary\"", result, StringComparison.Ordinal);
        // payload 里 model 是上游模型 ID（非 public id），且含图片 data URL。
        Assert.Contains("\"model\":\"vision-upstream\"", fixture.UpstreamClient.LastRequest!.RawJson, StringComparison.Ordinal);
        Assert.Contains("\"image_url\"", fixture.UpstreamClient.LastRequest!.RawJson, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData("XHigh", "xhigh")]
    [InlineData("bogus", null)]
    public async Task DescribeImage_OnlyAppliesConfiguredVisionDefault(string? configured, string? expected)
    {
        await using var fixture = await TestFixture.CreateAsync(includeVision: true, defaultEffort: configured);
        fixture.UpstreamClient.ResponseBody = SuccessBody(ValidJsonAnswer);
        await fixture.Tools.DescribeImageAsync(TinyPngDataUrl);
        using var request = System.Text.Json.JsonDocument.Parse(fixture.UpstreamClient.LastRequest!.RawJson);
        Assert.Equal(expected is not null, request.RootElement.TryGetProperty("reasoning_effort", out var actual));
        if (expected is not null) Assert.Equal(expected, actual.GetString());
    }

    [Fact]
    public async Task DescribeImage_ConfiguredPublicId_IsUsed()
    {
        await using var fixture = await TestFixture.CreateAsync(includeVision: true, configurePublicId: "vision-pub");
        fixture.UpstreamClient.ResponseBody = SuccessBody(ValidJsonAnswer);
        var result = await fixture.Tools.DescribeImageAsync(TinyPngDataUrl);
        Assert.Contains("\"image_summary\"", result, StringComparison.Ordinal);
    }

    [Fact]
    public async Task DescribeImage_ConfiguredModelWithUnsupportedVision_ThrowsCapabilityMismatch()
    {
        await using var fixture = await TestFixture.CreateAsync(includeVision: true, configurePublicId: "no-vision-pub");
        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            fixture.Tools.DescribeImageAsync(TinyPngDataUrl));
        Assert.Equal("provider_model_capability_mismatch", exception.Message);
    }

    [Fact]
    public async Task DescribeImage_ConfiguredModelWithUnknownVision_ForwardsToUpstream()
    {
        // Vision 未测（Unknown）不再在网关侧直接失败：交给上游裁决，否则未测模型永远无法识图。
        await using var fixture = await TestFixture.CreateAsync(includeVision: true, configurePublicId: "text-pub");
        fixture.UpstreamClient.ResponseBody = SuccessBody(ValidJsonAnswer);
        var result = await fixture.Tools.DescribeImageAsync(TinyPngDataUrl);
        Assert.Contains("\"image_summary\"", result, StringComparison.Ordinal);
        Assert.Contains("\"model\":\"text-upstream\"", fixture.UpstreamClient.LastRequest!.RawJson, StringComparison.Ordinal);
    }

    [Fact]
    public async Task DescribeImage_InvalidModelOutput_Throws()
    {
        await using var fixture = await TestFixture.CreateAsync(includeVision: true);
        fixture.UpstreamClient.ResponseBody = SuccessBody("这不是 JSON");
        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            fixture.Tools.DescribeImageAsync(TinyPngDataUrl));
        Assert.StartsWith("invalid_model_output", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void DescribeError_DoesNotReturnModelOutputOrArbitraryExceptionText()
    {
        Assert.Equal(
            "invalid_model_output",
            ImageRecognitionTools.DescribeError(new InvalidOperationException("invalid_model_output: private OCR text")));
        Assert.Equal(
            "operation_failed",
            ImageRecognitionTools.DescribeError(new InvalidOperationException("private upstream response")));
        Assert.Equal(
            "operation_failed",
            ImageRecognitionTools.DescribeError(new InvalidOperationException("private_ocr_text")));
        Assert.Equal(
            "upstream_http_429",
            ImageRecognitionTools.DescribeError(new InvalidOperationException("upstream_http_429")));
    }

    [Fact]
    public async Task DescribeImage_RecordsAnOversizedResponseAsAFailureWithoutTokenUsage()
    {
        await using var fixture = await TestFixture.CreateAsync(includeVision: true);
        using var content = new ByteArrayContent([0]);
        content.Headers.ContentLength = UpstreamResponseReader.MaxResponseBodyBytes + 1;
        fixture.UpstreamClient.ResponseContent = content;

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Tools.DescribeImageAsync(TinyPngDataUrl));

        Assert.Equal("upstream_response_too_large", error.Message);
        var record = Assert.Single(await fixture.Ledger.GetRecentAsync());
        Assert.Equal(502, record.FinalStatusCode);
        var attempt = Assert.Single(record.Attempts);
        Assert.False(attempt.IsWinner);
        Assert.Equal(UsageTokens.Unknown, attempt.Tokens);
        Assert.Equal("upstream_response_too_large", attempt.FailureReason);
    }

    [Fact]
    public async Task DescribeImage_RecordsUsageWithMcpRequestId()
    {
        await using var fixture = await TestFixture.CreateAsync(includeVision: true);
        fixture.UpstreamClient.ResponseBody = SuccessBody(ValidJsonAnswer, usage: "{\"prompt_tokens\":12,\"completion_tokens\":8,\"total_tokens\":20}");
        await fixture.Tools.DescribeImageAsync(TinyPngDataUrl);
        var record = Assert.Single(await fixture.Ledger.GetRecentAsync());
        Assert.StartsWith("mcp-", record.RequestId, StringComparison.Ordinal);
        Assert.Equal("Vision Provider/Vision Model", record.PublicModelId);
        Assert.Equal(200, record.FinalStatusCode);
        Assert.Equal(20, record.Attempts.Single().Tokens.TotalTokens);
        Assert.Equal(12, record.Attempts.Single().Tokens.InputTokens);
        Assert.Equal(8, record.Attempts.Single().Tokens.OutputTokens);
    }

    private static string SuccessBody(string content, string? usage = null)
        => "{\"choices\":[{\"message\":{\"content\":" + JsonSerializer.Serialize(content) + "}}]"
           + (usage is null ? "" : ",\"usage\":" + usage)
           + "}";

    private sealed class TestFixture : IAsyncDisposable
    {
        private readonly string _tempDir = Path.Combine(Path.GetTempPath(), "llm-tools-test-" + Guid.NewGuid().ToString("N"));

        public GatewayCatalog Catalog { get; set; } = new();
        public InMemoryUsageLedger Ledger { get; } = new();
        public StubUpstreamClient UpstreamClient { get; } = new();
        public ImageRecognitionTools Tools { get; private set; } = null!;

        public static async Task<TestFixture> CreateAsync(bool includeVision, string? configurePublicId = null, string? defaultEffort = null)
        {
            var fixture = new TestFixture();
            var protector = new TestProtector();
            var dataDirectories = new LocalAppDataDirectoryProvider("LLMGateway", fixture._tempDir);
            var repository = new SqliteGatewayConfigurationRepository(dataDirectories);
            await repository.InitializeAsync();

            if (includeVision)
            {
                await repository.UpsertProviderAsync(new StoredProvider("vision-provider", "Vision Provider", "https://vision.example/v1", protector.Protect("vision-secret"), true, 0));
                await repository.UpsertProviderModelAsync(new StoredProviderModel(
                    "vision-model", "vision-provider", "vision-upstream", "Vision Model",
                    GatewayConfigurationJson.SerializeCapabilities(CapabilityProfile.FromSupported(Capability.Vision)),
                    true, 0, PublicModelId: "vision-pub"));
            }

            await repository.UpsertProviderAsync(new StoredProvider("text-provider", "Text Provider", "https://text.example/v1", protector.Protect("text-secret"), true, 1));
            await repository.UpsertProviderModelAsync(new StoredProviderModel(
                "text-model", "text-provider", "text-upstream", "Text Model",
                GatewayConfigurationJson.SerializeCapabilities(CapabilityProfile.FromSupported(Capability.TextGeneration)),
                true, 0, PublicModelId: "text-pub"));

            // 显式声明「不支持视觉」：只有这种明确结论才允许在网关侧拒绝。
            await repository.UpsertProviderModelAsync(new StoredProviderModel(
                "no-vision-model", "text-provider", "no-vision-upstream", "No Vision Model",
                GatewayConfigurationJson.SerializeCapabilities(CapabilityProfile.FromStates(
                    new Dictionary<Capability, CapabilityState>
                    {
                        [Capability.TextGeneration] = CapabilityState.Supported,
                        [Capability.Vision] = CapabilityState.Unsupported,
                    })),
                true, 1, PublicModelId: "no-vision-pub"));

            if (configurePublicId is not null)
            {
                await repository.SetAppSettingAsync("Mcp.VisionModel", configurePublicId);
            }

            if (defaultEffort is not null)
                await repository.SetAppSettingAsync(ReasoningDefaults.VisionSettingKey, defaultEffort);
            var quotaManager = new SearchQuotaManager();
            var snapshots = new GatewayRuntimeSnapshotStore(new HttpContextAccessor());
            fixture.Catalog = new GatewayCatalog(snapshots);
            var configuration = new GatewayRuntimeConfiguration(
                repository,
                new LocalApiKeyService(),
                protector,
                NullLogger<GatewayRuntimeConfiguration>.Instance,
                new JsonFileDevelopmentConfigurationStore(Path.Combine(fixture._tempDir, "legacy.json"), protector),
                quotaManager,
                new CodexOAuthRuntimeConfiguration(
                    new ConfigurationBuilder().Build(),
                    repository,
                    protector,
                    NullLogger<CodexOAuthRuntimeConfiguration>.Instance,
                    snapshots),
                snapshots);
            await configuration.ReloadAsync();

            fixture.Tools = new ImageRecognitionTools(
                configuration,
                fixture.Catalog,
                fixture.UpstreamClient,
                fixture.Ledger,
                new StubHttpClientFactory(),
                new InternalModelExecutionService(fixture.Catalog, new ServiceCollection().BuildServiceProvider()));
            return fixture;
        }

        public ValueTask DisposeAsync()
        {
            try
            {
                Directory.Delete(_tempDir, recursive: true);
            }
            catch
            {
                // 临时目录清理失败不影响测试结论。
            }

            return ValueTask.CompletedTask;
        }
    }

    private sealed class StubUpstreamClient : IUpstreamClient
    {
        public string ResponseBody { get; set; } = "{}";
        public HttpContent? ResponseContent { get; set; }
        public UpstreamRequest? LastRequest { get; private set; }

        public Task<UpstreamResponse> SendAsync(UpstreamRequest request, CancellationToken cancellationToken = default)
        {
            LastRequest = request;
            var response = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = ResponseContent ?? new StringContent(ResponseBody, Encoding.UTF8, "application/json")
            };
            return Task.FromResult(new UpstreamResponse(response));
        }
    }

    private sealed class StubHttpClientFactory : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(new SocketsHttpHandler { UseProxy = false });
    }

    private sealed class TestProtector : IReversibleSecretProtector
    {
        public string Protect(string plaintext) => "dpapi:v1:" + Convert.ToBase64String(Encoding.UTF8.GetBytes(plaintext));

        public string Unprotect(string protectedValue)
            => protectedValue.StartsWith("dpapi:v1:", StringComparison.Ordinal)
                ? Encoding.UTF8.GetString(Convert.FromBase64String(protectedValue["dpapi:v1:".Length..]))
                : throw new InvalidOperationException("Unexpected protected value format.");
    }
}
