using System.Text.Json;
using System.Text.Json.Nodes;
using LLMGateway.Core;
using LLMGateway.Core.Usage;
using LLMGateway.Infrastructure;
using LLMGateway.Infrastructure.Persistence;
using LLMGateway.Server;
using LLMGateway.Server.Mcp;
using LLMGateway.Server.Testing;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace LLMGateway.Tests;

/// <summary>Real host/DI/catalog/proxy/SQLite usage path, with only the HTTP model response simulated.</summary>
public sealed class VideoAnalysisIntegrationTests
{
    [Fact]
    public async Task Default_model_uses_native_video_and_returns_verified_source_metadata_with_usage()
    {
        await using var fixture = await Fixture.CreateAsync();

        var result = await fixture.Service.AnalyzeAsync(new VideoAnalysisRequest(null!, VideoTestAsset.DataUrl));

        var json = JsonSerializer.SerializeToElement(result);
        Assert.Equal("video-public", json.GetProperty("model_public_id").GetString());
        Assert.Equal("native_video", json.GetProperty("input_mode").GetString());
        Assert.Equal("source", json.GetProperty("time_basis").GetString());
        Assert.Equal(42, json.GetProperty("duration_ms").GetInt64());
        Assert.StartsWith("sha256:", json.GetProperty("source_id").GetString());
        Assert.False(json.GetProperty("audio_track_present").GetBoolean());
        Assert.False(json.GetProperty("audio_support_verified").GetBoolean());
        Assert.False(json.GetProperty("audio_evidence_present").GetBoolean());
        Assert.Equal(1, json.GetProperty("schema_version").GetInt32());
        Assert.Equal(40, json.GetProperty("segments")[0].GetProperty("end_ms").GetInt64());
        using var sent = JsonDocument.Parse(Assert.Single(fixture.Requests));
        Assert.Equal("stub-video", sent.RootElement.GetProperty("model").GetString());
        AssertNativeVideo(sent.RootElement, VideoTestAsset.DataUrl);
        await fixture.AssertUsageAsync();
    }

    [Fact]
    public async Task Qwen_override_survives_runtime_reload_and_sends_its_json_text_and_reasoning_contract()
    {
        await using var fixture = await Fixture.CreateAsync(qwenOverride: true);

        await fixture.Service.AnalyzeAsync(new VideoAnalysisRequest("video-public", VideoTestAsset.DataUrl));

        using var sent = JsonDocument.Parse(Assert.Single(fixture.Requests));
        var request = sent.RootElement;
        Assert.Equal("json_object", request.GetProperty("response_format").GetProperty("type").GetString());
        Assert.Equal("text", Assert.Single(request.GetProperty("modalities").EnumerateArray()).GetString());
        Assert.Equal("none", request.GetProperty("reasoning_effort").GetString());
        AssertNativeVideo(request, VideoTestAsset.DataUrl.Replace("data:video/mp4;base64,", "data:;base64,", StringComparison.Ordinal));
        await fixture.AssertUsageAsync();
    }

    [Theory]
    [InlineData("race", "video_analysis_requires_direct_model")]
    [InlineData("unsupported", "provider_model_capability_mismatch")]
    [InlineData("require_audio", "video_audio_support_not_verified")]
    [InlineData("responses_protocol", "unsupported_video_analysis_protocol")]
    public async Task Invalid_analysis_routes_or_audio_requirement_fail_before_model_request(string scenario, string expectedError)
    {
        await using var fixture = await Fixture.CreateAsync(
            unsupported: scenario == "unsupported", race: scenario == "race",
            protocol: scenario == "responses_protocol" ? UpstreamProtocol.Responses : UpstreamProtocol.ChatCompletions);
        var request = new VideoAnalysisRequest(scenario == "race" ? "video-race" : "video-public", VideoTestAsset.DataUrl,
            RequireAudio: scenario == "require_audio");

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Service.AnalyzeAsync(request));

        Assert.Equal(expectedError, exception.Message);
        Assert.Empty(fixture.Requests);
        Assert.Empty(await fixture.Ledger.GetRecentAsync());
    }

    [Theory]
    [InlineData("finish", "incomplete_video_analysis_response")]
    [InlineData("refusal", "video_analysis_refused")]
    [InlineData("schema", "invalid_video_analysis_response")]
    [InlineData("timestamp", "invalid_video_analysis_timeline")]
    public async Task Invalid_model_answers_are_rejected_after_real_proxy_usage_is_recorded(string scenario, string expectedError)
    {
        await using var fixture = await Fixture.CreateAsync();
        var analysis = JsonNode.Parse(Fixture.ValidAnalysis)!;
        if (scenario == "schema") analysis["schema_version"] = 2;
        if (scenario == "timestamp") analysis["segments"]![0]!["end_ms"] = 43;
        fixture.ResponseBody = Fixture.Completion(analysis.ToJsonString(),
            finish: scenario == "finish" ? "length" : "stop",
            refusal: scenario == "refusal" ? "Cannot analyze the supplied media." : null);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Service.AnalyzeAsync(
            new VideoAnalysisRequest("video-public", VideoTestAsset.DataUrl)));

        Assert.Equal(expectedError, exception.Message);
        Assert.Single(fixture.Requests);
        await fixture.AssertUsageAsync();
    }

    [Fact]
    public async Task Verified_audio_model_still_rejects_require_audio_when_source_has_no_audio_track()
    {
        await using var fixture = await Fixture.CreateAsync(settings: new Dictionary<string, string>
        {
            ["Video.AudioVerifiedModels"] = "[\"video-model\"]"
        });

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Service.AnalyzeAsync(
            new VideoAnalysisRequest("video-public", VideoTestAsset.DataUrl, RequireAudio: true)));

        Assert.Equal("video_audio_track_missing", error.Message);
        Assert.Empty(fixture.Requests);
        Assert.Empty(await fixture.Ledger.GetRecentAsync());
    }

    [Fact]
    public async Task Require_audio_returns_audio_flags_when_verified_model_and_synthetic_audio_metadata_have_evidence()
    {
        await using var fixture = await Fixture.CreateAsync(settings: new Dictionary<string, string>
        {
            ["Video.AudioVerifiedModels"] = "[\"video-model\"]"
        });
        var analysis = JsonNode.Parse(Fixture.ValidAnalysis)!;
        analysis["segments"]![0]!["audio_description"] = "Synthetic audio evidence for service contract testing.";
        analysis["segments"]![0]!["transcript"] = "Synthetic transcript.";
        fixture.ResponseBody = Fixture.Completion(analysis.ToJsonString());
        // Only HasAudio is synthetic. This validates service policy, not audio decoding or model perception.
        var service = fixture.CreateServiceWithSyntheticAudioMetadata();

        var result = await service.AnalyzeAsync(new VideoAnalysisRequest("video-public", VideoTestAsset.DataUrl, RequireAudio: true));

        var json = JsonSerializer.SerializeToElement(result);
        Assert.True(json.GetProperty("audio_track_present").GetBoolean());
        Assert.True(json.GetProperty("audio_support_verified").GetBoolean());
        Assert.True(json.GetProperty("audio_evidence_present").GetBoolean());
        Assert.Equal("Synthetic transcript.", json.GetProperty("segments")[0].GetProperty("transcript").GetString());
        Assert.Equal(42, json.GetProperty("duration_ms").GetInt64());
        Assert.Single(fixture.Requests);
        await fixture.AssertUsageAsync();
    }

    [Fact]
    public async Task Require_audio_rejects_missing_evidence_despite_verified_model_and_synthetic_audio_metadata_and_keeps_usage()
    {
        await using var fixture = await Fixture.CreateAsync(settings: new Dictionary<string, string>
        {
            ["Video.AudioVerifiedModels"] = "[\"video-model\"]"
        });
        var service = fixture.CreateServiceWithSyntheticAudioMetadata();

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => service.AnalyzeAsync(
            new VideoAnalysisRequest("video-public", VideoTestAsset.DataUrl, RequireAudio: true)));

        Assert.Equal("video_audio_evidence_missing", error.Message);
        Assert.Single(fixture.Requests);
        await fixture.AssertUsageAsync();
    }

    [Fact]
    public async Task Source_identity_mismatch_is_rejected_before_model_request_and_releases_slot()
    {
        await using var fixture = await Fixture.CreateAsync();

        var error = await Assert.ThrowsAsync<ArgumentException>(() => fixture.Service.AnalyzeAsync(
            new VideoAnalysisRequest("video-public", VideoTestAsset.DataUrl, SourceId: "sha256:" + new string('0', 64))));

        Assert.Equal("video_source_id_mismatch", error.Message);
        Assert.Empty(fixture.Requests);
        Assert.Empty(await fixture.Ledger.GetRecentAsync());
        await fixture.Service.AnalyzeAsync(new VideoAnalysisRequest("video-public", VideoTestAsset.DataUrl));
        Assert.Single(fixture.Requests);
    }

    [Fact]
    public async Task Runtime_byte_limit_is_enforced_before_model_request()
    {
        await using var fixture = await Fixture.CreateAsync(settings: new Dictionary<string, string>
        {
            ["Video.MaxInlineBytes"] = "8"
        });

        var error = await Assert.ThrowsAsync<ArgumentException>(() => fixture.Service.AnalyzeAsync(
            new VideoAnalysisRequest("video-public", VideoTestAsset.DataUrl)));

        Assert.Equal("video_too_large", error.Message);
        Assert.Empty(fixture.Requests);
        Assert.Empty(await fixture.Ledger.GetRecentAsync());
    }

    [Fact]
    public async Task Already_cancelled_request_never_reaches_model_and_does_not_consume_slot()
    {
        await using var fixture = await Fixture.CreateAsync();
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => fixture.Service.AnalyzeAsync(
            new VideoAnalysisRequest("video-public", VideoTestAsset.DataUrl), cancellation.Token));

        Assert.Empty(fixture.Requests);
        Assert.Empty(await fixture.Ledger.GetRecentAsync());
        await fixture.Service.AnalyzeAsync(new VideoAnalysisRequest("video-public", VideoTestAsset.DataUrl));
        Assert.Single(fixture.Requests);
    }

    [Fact]
    public async Task Malformed_persisted_runtime_settings_are_not_silently_replaced_with_defaults()
    {
        await using var fixture = await Fixture.CreateAsync(settings: new Dictionary<string, string>
        {
            ["Video.MaxInlineBytes"] = "not-a-number"
        });

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Service.AnalyzeAsync(
            new VideoAnalysisRequest("video-public", VideoTestAsset.DataUrl)));

        Assert.Equal("invalid_video_analysis_settings", error.Message);
        Assert.Empty(fixture.Requests);
        Assert.Empty(await fixture.Ledger.GetRecentAsync());
    }

    [Fact]
    public async Task Concurrent_analysis_is_rejected_and_successful_completion_releases_global_slot()
    {
        await using var fixture = await Fixture.CreateAsync();
        var arrived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.BeforeResponse = async context =>
        {
            arrived.TrySetResult();
            await release.Task.WaitAsync(context.RequestAborted);
        };
        var request = new VideoAnalysisRequest("video-public", VideoTestAsset.DataUrl);
        var first = fixture.Service.AnalyzeAsync(request);
        try
        {
            await arrived.Task.WaitAsync(TimeSpan.FromSeconds(5));

            var busy = await Assert.ThrowsAsync<VideoAnalysisException>(() => fixture.Service.AnalyzeAsync(request));

            Assert.Equal(429, busy.StatusCode);
            Assert.Equal("video_analysis_busy", busy.Code);
            Assert.Single(fixture.Requests);
        }
        finally { release.TrySetResult(); }
        await first;
        await fixture.Service.AnalyzeAsync(request);
        Assert.Equal(2, fixture.Requests.Count);
        Assert.Equal(2, (await fixture.Ledger.GetRecentAsync()).Count);
    }

    [Fact]
    public async Task Total_timeout_cancels_model_request_and_releases_slot_for_next_analysis()
    {
        await using var fixture = await Fixture.CreateAsync(settings: new Dictionary<string, string>
        {
            ["Video.TimeoutSeconds"] = "1"
        });
        fixture.BeforeResponse = context => Task.Delay(Timeout.Infinite, context.RequestAborted);
        var request = new VideoAnalysisRequest("video-public", VideoTestAsset.DataUrl);

        var timeout = await Assert.ThrowsAsync<VideoAnalysisException>(() => fixture.Service.AnalyzeAsync(request));

        Assert.Equal(504, timeout.StatusCode);
        Assert.Equal("video_analysis_timeout", timeout.Code);
        Assert.Single(fixture.Requests);
        fixture.BeforeResponse = null;
        // Reuse the same service and admission gate. The follow-up verifies the
        // released slot, not whether a full local round trip fits a 1-second CI budget.
        await fixture.SetTimeoutAsync("20");
        await fixture.Service.AnalyzeAsync(request).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(2, fixture.Requests.Count);
        var records = await fixture.Ledger.GetRecentAsync();
        Assert.Contains(records, record => record.Attempts.Any(attempt => attempt.Tokens.TotalTokens == 18));
    }

    private static void AssertNativeVideo(JsonElement request, string expectedUrl)
    {
        var content = request.GetProperty("messages")[0].GetProperty("content");
        Assert.Equal(2, content.GetArrayLength());
        Assert.Equal("text", content[0].GetProperty("type").GetString());
        Assert.Equal("video_url", content[1].GetProperty("type").GetString());
        Assert.Equal(expectedUrl, content[1].GetProperty("video_url").GetProperty("url").GetString());
        Assert.DoesNotContain("image_url", request.GetRawText(), StringComparison.Ordinal);
    }

    private sealed class Fixture : IAsyncDisposable
    {
        internal const string ValidAnalysis = """
            {"schema_version":1,"summary":"A short silent test clip.","segments":[{"start_ms":0,"end_ms":40,"visual_description":"A solid test frame.","audio_description":null,"transcript":null,"on_screen_text":[],"clip_reason":"Single source scene."}],"warnings":[]}
            """;
        private readonly string _directory = Path.Combine(Path.GetTempPath(), "llm-video-integration-" + Guid.NewGuid().ToString("N"));
        private WebApplication _upstream = null!;
        private WebApplication _gateway = null!;
        public List<string> Requests { get; } = [];
        public string ResponseBody { get; set; } = Completion(ValidAnalysis);
        public Func<HttpContext, Task>? BeforeResponse { get; set; }
        public VideoAnalysisService Service => _gateway.Services.GetRequiredService<VideoAnalysisService>();
        public IUsageLedger Ledger => _gateway.Services.GetRequiredService<IUsageLedger>();

        public async Task SetTimeoutAsync(string seconds)
        {
            var repository = _gateway.Services.GetRequiredService<IStoredGatewayConfigurationRepository>();
            await repository.SetAppSettingAsync("Video.TimeoutSeconds", seconds);
            await _gateway.Services.GetRequiredService<GatewayRuntimeConfiguration>().ReloadAsync();
        }

        public VideoAnalysisService CreateServiceWithSyntheticAudioMetadata() => new(
            _gateway.Services.GetRequiredService<InternalModelExecutionService>(),
            _gateway.Services.GetRequiredService<GatewayCatalog>(),
            _gateway.Services.GetRequiredService<GatewayRuntimeConfiguration>(),
            new SyntheticAudioMetadataLoader(_gateway.Services.GetRequiredService<IVideoSourceLoader>()));

        public static async Task<Fixture> CreateAsync(bool qwenOverride = false, bool unsupported = false,
            bool race = false, UpstreamProtocol protocol = UpstreamProtocol.ChatCompletions,
            IReadOnlyDictionary<string, string>? settings = null)
        {
            var fixture = new Fixture();
            try
            {
                var builder = WebApplication.CreateBuilder();
                builder.WebHost.UseUrls("http://127.0.0.1:0");
                builder.Logging.ClearProviders();
                fixture._upstream = builder.Build();
                fixture._upstream.MapPost("/v1/chat/completions", async (HttpContext context) =>
                {
                    using var reader = new StreamReader(context.Request.Body);
                    fixture.Requests.Add(await reader.ReadToEndAsync());
                    Assert.Equal("Bearer stub-video-secret", context.Request.Headers.Authorization.ToString());
                    if (fixture.BeforeResponse is { } beforeResponse) await beforeResponse(context);
                    return Results.Text(fixture.ResponseBody, "application/json");
                });
                await fixture._upstream.StartAsync();
                var directories = new LocalAppDataDirectoryProvider("LLMGateway", fixture._directory);
                var repository = new SqliteGatewayConfigurationRepository(directories);
                await repository.InitializeAsync();
                await repository.UpsertProviderAsync(new StoredProvider("video-provider", "Video mock",
                    fixture._upstream.Urls.First() + "/v1", new WindowsDpapiSecretProtector().Protect("stub-video-secret"), true, 0,
                    Protocol: protocol));
                var capabilities = CapabilityProfile.FromStates(new Dictionary<Capability, CapabilityState>
                {
                    [Capability.TextGeneration] = CapabilityState.Supported,
                    [Capability.Video] = unsupported ? CapabilityState.Unsupported : CapabilityState.Supported
                });
                await repository.UpsertProviderModelAsync(new StoredProviderModel("video-model", "video-provider", "stub-video", "Video mock",
                    GatewayConfigurationJson.SerializeCapabilities(capabilities), true, 0, PublicModelId: "video-public"));
                await repository.UpsertExposedModelAsync(new StoredExposedModel("video-direct-map", "video-public", "Video public",
                    "Direct", "video-model", null, true, 0));
                await repository.SetAppSettingAsync("Video.AnalysisModel", "video-public");
                if (qwenOverride)
                    await repository.SetAppSettingAsync("Video.ModelProfiles", "{\"video-model\":\"QwenOmni\"}");
                if (settings is not null)
                    foreach (var setting in settings)
                        await repository.SetAppSettingAsync(setting.Key, setting.Value);
                if (race)
                {
                    await repository.SaveRacePoolAsync(new StoredRacePool("video-pool", "Video pool", true,
                        [new StoredRacePoolMember("member", "video-pool", "video-model", 0, true)], EnableInternalReuse: true),
                        new StoredExposedModel("video-race-map", "video-race", "Video race", "Race", null, null, true, 0, "video-pool"));
                }
                fixture._gateway = GatewayHost.CreateHost("http://127.0.0.1:0", directories);
                await fixture._gateway.StartAsync();
                // Resolve through the actual host container, including the production source loader.
                _ = fixture.Service;
                return fixture;
            }
            catch
            {
                await fixture.DisposeAsync();
                throw;
            }
        }

        public async Task AssertUsageAsync()
        {
            var record = Assert.Single(await Ledger.GetRecentAsync());
            var attempt = Assert.Single(record.Attempts);
            Assert.Equal("video-provider", attempt.ProviderId);
            Assert.Equal("video-model", attempt.ProviderModelId);
            Assert.Equal("stub-video", attempt.UpstreamModelId);
            Assert.Equal(11, attempt.Tokens.InputTokens);
            Assert.Equal(7, attempt.Tokens.OutputTokens);
            Assert.Equal(18, attempt.Tokens.TotalTokens);
        }

        public static string Completion(string content, string finish = "stop", string? refusal = null) =>
            JsonSerializer.Serialize(new
            {
                id = "video-test-completion", @object = "chat.completion", model = "stub-video",
                choices = new[] { new { index = 0, message = new { role = "assistant", content, refusal }, finish_reason = finish } },
                usage = new { prompt_tokens = 11, completion_tokens = 7, total_tokens = 18 }
            });

        public async ValueTask DisposeAsync()
        {
            if (_gateway is not null) { await _gateway.StopAsync(); await _gateway.DisposeAsync(); }
            if (_upstream is not null) { await _upstream.StopAsync(); await _upstream.DisposeAsync(); }
            // SQLite pooling may retain the isolated database handle after host disposal.
            // Cleanup must not replace an assertion failure with a directory-lock error.
            try { if (Directory.Exists(_directory)) Directory.Delete(_directory, recursive: true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    private sealed class SyntheticAudioMetadataLoader(IVideoSourceLoader inner) : IVideoSourceLoader
    {
        public async Task<VideoSource> LoadAsync(VideoMediaInput media, int maximumBytes, CancellationToken cancellationToken)
        {
            var source = await inner.LoadAsync(media, maximumBytes, cancellationToken);
            // The embedded MP4 remains silent; emulate only the metadata boundary for policy tests.
            return source with { HasAudio = true };
        }
    }
}
