using System.Buffers.Binary;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using LLMGateway.Core;
using LLMGateway.Core.Usage;
using LLMGateway.Infrastructure;
using LLMGateway.Infrastructure.Persistence;
using LLMGateway.Providers;
using LLMGateway.Server;
using LLMGateway.Server.Media;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace LLMGateway.Tests;

public sealed class BailianNativeMediaProtocolTests
{
    private const string LegacyGrantSetting = "SpecialApi.AllowedModelGrants";
    private const string VendorKey = "sk-sp-fixture-native-media";
    private const string LocalKey = "native-media-local-fixture";
    private const string SecondKey = "native-media-other-fixture";
    private const string SpeechBody = "{\"model\":\"qwen-audio-3.0-tts-plus\", \"input\":{\"text\":\"hello\",\"voice\":\"example\",\"format\":\"wav\"}}";
    private const string SpeechReply = "{\"request_id\":\"raw-fixture\", \"output\":{\"audio\":{\"url\":\"https://synthesis.example.test/signed.wav?marker=synthetic\"}},\"usage\":{\"input_tokens\":8,\"characters\":5}}";
    private const string VideoBody = "{\"model\":\"wan3.0-video\",\"input\":{\"prompt\":\"cloudless test\"},\"parameters\":{\"duration\":5}}";
    private const string VideoReply = "{\"output\":{\"task_id\":\"native-task-fixture-01\",\"task_status\":\"PENDING\"},\"request_id\":\"fixture\"}";

    [Fact]
    public async Task Speech_is_byte_for_byte_native_and_never_downloads_the_returned_url()
    {
        var fake = new FakeTransport(SpeechReply);
        await using var app = await StartAsync(fake, BailianNativeModelCatalog.Synthesis);
        using var client = Client(app);
        using var response = await SendAsync(client, HttpMethod.Post, BailianMediaProvider.SynthesisPath, SpeechBody);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(SpeechReply, await response.Content.ReadAsStringAsync());
        var sent = Assert.Single(fake.Calls);
        Assert.Equal(BailianNativeModelCatalog.Synthesis.TokenPlanEndpoint, sent.Endpoint);
        Assert.Equal(VendorKey, sent.Bearer);
        Assert.Equal(SpeechBody, sent.Body);
        Assert.Null(sent.Consent);
        Assert.Null(sent.Forbidden);
        var ledger = app.Services.GetRequiredService<IUsageLedger>();
        var record = Assert.Single(await ledger.GetRecentAsync());
        Assert.Equal(8L, Assert.Single(record.Attempts).Tokens.InputTokens);
        Assert.Null(Assert.Single(record.Attempts).EstimatedCost);
    }

    [Fact]
    public async Task Explicit_consent_exact_membership_and_no_remote_input_are_required()
    {
        var fake = new FakeTransport(SpeechReply);
        await using var app = await StartAsync(fake, BailianNativeModelCatalog.Synthesis);
        using var client = Client(app);
        using var noConsent = await SendAsync(client, HttpMethod.Post, BailianMediaProvider.SynthesisPath, SpeechBody, consent: false);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, noConsent.StatusCode);
        using var wrongKey = await SendAsync(client, HttpMethod.Post, BailianMediaProvider.SynthesisPath, SpeechBody, key: VendorKey);
        Assert.Equal(HttpStatusCode.Unauthorized, wrongKey.StatusCode);
        using var missingKey = await SendAsync(client, HttpMethod.Post, BailianMediaProvider.SynthesisPath, SpeechBody, key: null);
        Assert.Equal(HttpStatusCode.Unauthorized, missingKey.StatusCode);
        using var callback = await SendAsync(client, HttpMethod.Post, BailianMediaProvider.SynthesisPath,
            SpeechBody.Replace("\"voice\":\"example\"", "\"voice\":\"example\",\"callback_url\":\"https://unsafe.example.test\""));
        Assert.Equal(HttpStatusCode.BadRequest, callback.StatusCode);
        using var wrongPath = await SendAsync(client, HttpMethod.Post, BailianMediaProvider.TranscriptionPath, SpeechBody);
        Assert.Equal(HttpStatusCode.NotFound, wrongPath.StatusCode);
        var store = app.Services.GetRequiredService<IStoredGatewayConfigurationRepository>();
        var row = Assert.Single((await store.LoadAsync()).ProviderModels, row => row.Id == "plan-tts");
        await store.UpsertProviderModelAsync(row with { Enabled = false });
        using var disabled = await SendAsync(client, HttpMethod.Post, BailianMediaProvider.SynthesisPath, SpeechBody);
        Assert.Equal(HttpStatusCode.NotFound, disabled.StatusCode);
        Assert.Empty(fake.Calls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Shared_dashscope_path_preserves_distinct_native_asr_and_image_wire(bool asr)
    {
        var native = asr ? BailianNativeModelCatalog.Transcription : BailianNativeModelCatalog.ImageGeneration;
        var body = asr
            ? JsonSerializer.Serialize(new
            {
                model = native.UpstreamModelId,
                input = new { messages = new[] { new { role = "user", content = new[] { new
                {
                    type = "input_audio", input_audio = new { data = "data:audio/wav;base64," + Wave() }
                } } } } },
                parameters = new { format = "wav", sample_rate = 16000 }
            })
            : """{"model":"wan2.7-image","input":{"messages":[{"role":"user","content":[{"text":"a simple test"}]}]},"parameters":{"n":1,"size":"1024*1024"}}""";
        var reply = asr ? """{"output":{"text":"hello","sentence":{"words":[]}},"usage":{"duration":1}}"""
            : """{"output":{"choices":[{"message":{"content":[{"image":"https://fixture.invalid/image.png"}]}}]},"usage":{"image_count":1}}""";
        var fake = new FakeTransport(reply);
        await using var app = await StartAsync(fake, native);
        using var client = Client(app);
        using var result = await SendAsync(client, HttpMethod.Post, BailianMediaProvider.TranscriptionPath, body);
        Assert.Equal(HttpStatusCode.OK, result.StatusCode);
        Assert.Equal(reply, await result.Content.ReadAsStringAsync());
        var sent = Assert.Single(fake.Calls);
        Assert.Equal(body, sent.Body);
        Assert.Equal(native.TokenPlanEndpoint, sent.Endpoint);
    }

    [Fact]
    public async Task A_valid_key_does_not_enable_legacy_implicit_native_dispatch()
    {
        var fake = new FakeTransport(SpeechReply);
        await using var app = await StartAsync(fake, BailianNativeModelCatalog.Synthesis, explicitModel: false);
        using var client = Client(app);
        using var response = await SendAsync(client, HttpMethod.Post, BailianMediaProvider.SynthesisPath, SpeechBody);
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Empty(fake.Calls);
    }

    [Fact]
    public async Task Pay_as_you_go_provider_is_not_a_fallback_for_unconfigured_native_token_plan_models()
    {
        var native = BailianNativeModelCatalog.Synthesis;
        var fake = new FakeTransport(SpeechReply);
        await using var app = await StartAsync(fake, native, explicitModel: false);
        var store = app.Services.GetRequiredService<IStoredGatewayConfigurationRepository>();
        var protector = app.Services.GetRequiredService<IReversibleSecretProtector>();
        const string paygo = "fixture-paygo";
        await store.UpsertProviderAsync(new(paygo, "Other billing path", BailianMediaProvider.PayAsYouGoBaseUrl,
            protector.Protect("sk-paygo-fake-credential"), true, 1, Kind: ProviderKind.BailianPayAsYouGo));
        await store.UpsertProviderModelAsync(new(native.GetProviderModelId(paygo), paygo, native.UpstreamModelId,
            native.DisplayName, "{}", true, 0, PrimaryModelType: native.ModelType));
        await app.Services.GetRequiredService<GatewayRuntimeConfiguration>().ReloadAsync();

        using var client = Client(app);
        using var result = await SendAsync(client, HttpMethod.Post, BailianMediaProvider.SynthesisPath, SpeechBody);
        Assert.Equal(HttpStatusCode.NotFound, result.StatusCode);
        Assert.Empty(fake.Calls);
    }

    [Fact]
    public async Task Two_enabled_local_keys_can_use_native_models_without_grants_even_with_malformed_legacy_json()
    {
        var fake = new FakeTransport(SpeechReply);
        await using var app = await StartAsync(fake, BailianNativeModelCatalog.Synthesis);
        using var client = Client(app);
        var store = app.Services.GetRequiredService<IStoredGatewayConfigurationRepository>();
        Assert.Null(await store.GetAppSettingAsync(LegacyGrantSetting));
        using var first = await SendAsync(client, HttpMethod.Post, BailianMediaProvider.SynthesisPath, SpeechBody);
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        await store.SetAppSettingAsync(LegacyGrantSetting, "{invalid");
        using var other = await SendAsync(client, HttpMethod.Post, BailianMediaProvider.SynthesisPath, SpeechBody, key: SecondKey);
        Assert.Equal(HttpStatusCode.OK, other.StatusCode);
        Assert.Equal("{invalid", await store.GetAppSettingAsync(LegacyGrantSetting));
        Assert.Equal(2, fake.Calls.Count);
        Assert.All(fake.Calls, sent => Assert.Equal(VendorKey, sent.Bearer));
    }

    [Theory]
    [InlineData("duplicate")]
    [InlineData("provider-disabled")]
    [InlineData("key-disabled")]
    public async Task Native_routes_and_key_are_rechecked_during_dispatch_before_any_upstream_send(string change)
    {
        var fake = new FakeTransport(SpeechReply);
        WebApplication? started = null;
        var validator = new CallbackValidator(async () =>
        {
            var store = started!.Services.GetRequiredService<IStoredGatewayConfigurationRepository>();
            var current = await store.LoadAsync();
            if (change == "duplicate")
                await AddDuplicateAsync(started!, BailianNativeModelCatalog.Synthesis);
            if (change == "provider-disabled")
                await store.UpsertProviderAsync(Assert.Single(current.Providers, row => row.Id == "plan") with { Enabled = false });
            if (change == "key-disabled")
                await store.UpsertLocalApiKeyAsync(Assert.Single(current.LocalApiKeys, row => row.Id == "key-a") with { Enabled = false });
        });
        await using var app = await StartAsync(fake, BailianNativeModelCatalog.Synthesis, customize:
            services => services.AddSingleton<IProviderCredentialDispatchValidator>(validator));
        started = app;
        using var client = Client(app);
        using var result = await SendAsync(client, HttpMethod.Post, BailianMediaProvider.SynthesisPath, SpeechBody);
        Assert.Equal(HttpStatusCode.NotFound, result.StatusCode);
        Assert.Empty(fake.Calls);
    }

    [Fact]
    public async Task Ambiguous_native_model_denies_new_submissions_but_owned_video_polls_stay_pinned()
    {
        var fake = new FakeTransport(VideoReply, VideoReply.Replace("PENDING", "RUNNING"));
        await using var app = await StartAsync(fake, BailianNativeModelCatalog.VideoGeneration);
        using var client = Client(app);
        using var initial = await SendAsync(client, HttpMethod.Post, BailianMediaProvider.VideoGenerationPath, VideoBody, async: true);
        Assert.Equal(HttpStatusCode.OK, initial.StatusCode);

        await AddDuplicateAsync(app, BailianNativeModelCatalog.VideoGeneration);
        await app.Services.GetRequiredService<GatewayRuntimeConfiguration>().ReloadAsync();
        using var duplicate = await SendAsync(client, HttpMethod.Post, BailianMediaProvider.VideoGenerationPath, VideoBody, key: SecondKey, async: true);
        Assert.Equal(HttpStatusCode.NotFound, duplicate.StatusCode);
        var path = BailianMediaProvider.VideoTaskPath + "native-task-fixture-01";
        using var wrongOwner = await SendAsync(client, HttpMethod.Get, path, key: SecondKey);
        Assert.Equal(HttpStatusCode.NotFound, wrongOwner.StatusCode);
        using var own = await SendAsync(client, HttpMethod.Get, path);
        Assert.Equal(HttpStatusCode.OK, own.StatusCode);
        Assert.Equal(2, fake.Calls.Count);
        Assert.Equal(VendorKey, fake.Calls[1].Bearer);
    }

    private static async Task AddDuplicateAsync(WebApplication app, BailianNativeModel native)
    {
        var store = app.Services.GetRequiredService<IStoredGatewayConfigurationRepository>();
        var protector = app.Services.GetRequiredService<IReversibleSecretProtector>();
        const string duplicate = "another-plan";
        await store.UpsertProviderAsync(new(duplicate, "Other Plan", BailianMediaProvider.TokenPlanBaseUrl,
            protector.Protect("sk-sp-other-test-credential"), true, 1, Kind: ProviderKind.BailianTokenPlan));
        await store.UpsertProviderModelAsync(new(native.GetProviderModelId(duplicate), duplicate, native.UpstreamModelId,
            native.DisplayName, "{}", true, 0, PrimaryModelType: native.ModelType));
    }

    private sealed class CallbackValidator(Func<Task> callback) : IProviderCredentialDispatchValidator
    {
        public async ValueTask<string?> ValidateAsync(ProviderKind kind, string providerId, string? credentialId,
            string apiKey, string baseUrl, UpstreamProtocol protocol, int? expectedCredentialRevision,
            CancellationToken cancellationToken = default)
        {
            await callback();
            return null;
        }
    }

    private static string Wave()
    {
        var bytes = new byte[44 + 320];
        "RIFF"u8.CopyTo(bytes);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(4), bytes.Length - 8);
        "WAVEfmt "u8.CopyTo(bytes.AsSpan(8));
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(16), 16);
        BinaryPrimitives.WriteInt16LittleEndian(bytes.AsSpan(20), 1);
        BinaryPrimitives.WriteInt16LittleEndian(bytes.AsSpan(22), 1);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(24), 16000);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(28), 32000);
        BinaryPrimitives.WriteInt16LittleEndian(bytes.AsSpan(32), 2);
        BinaryPrimitives.WriteInt16LittleEndian(bytes.AsSpan(34), 16);
        "data"u8.CopyTo(bytes.AsSpan(36));
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(40), 320);
        return Convert.ToBase64String(bytes);
    }

    [Fact]
    public async Task Native_video_task_id_is_bound_to_its_enabled_key_even_when_other_keys_can_submit()
    {
        var fake = new FakeTransport(VideoReply);
        await using var app = await StartAsync(fake, BailianNativeModelCatalog.VideoGeneration);
        using var client = Client(app);
        using var missingAsync = await SendAsync(client, HttpMethod.Post, BailianMediaProvider.VideoGenerationPath, VideoBody);
        Assert.Equal(HttpStatusCode.BadRequest, missingAsync.StatusCode);
        using var submitted = await SendAsync(client, HttpMethod.Post, BailianMediaProvider.VideoGenerationPath, VideoBody, async: true);
        Assert.Equal(HttpStatusCode.OK, submitted.StatusCode);
        Assert.Equal(VideoReply, await submitted.Content.ReadAsStringAsync());
        var task = BailianMediaProvider.VideoTaskPath + "native-task-fixture-01";
        using var other = await SendAsync(client, HttpMethod.Get, task, key: SecondKey);
        Assert.Equal(HttpStatusCode.NotFound, other.StatusCode);
        using var arbitrary = await SendAsync(client, HttpMethod.Get, BailianMediaProvider.VideoTaskPath + "not-owned");
        Assert.Equal(HttpStatusCode.NotFound, arbitrary.StatusCode);
        var store = app.Services.GetRequiredService<IStoredGatewayConfigurationRepository>();
        await store.SetAppSettingAsync(LegacyGrantSetting, "{invalid");
        using var own = await SendAsync(client, HttpMethod.Get, task);
        Assert.Equal(HttpStatusCode.OK, own.StatusCode);
        await store.DeleteLocalApiKeyAsync("key-a");
        await app.Services.GetRequiredService<GatewayRuntimeConfiguration>().ReloadAsync();
        using var revoked = await SendAsync(client, HttpMethod.Get, task);
        Assert.Equal(HttpStatusCode.Unauthorized, revoked.StatusCode);
        Assert.Equal(2, fake.Calls.Count);
        var sent = fake.Calls[0];
        Assert.Equal("enable", sent.Async);
        Assert.Equal(VideoBody, sent.Body);
    }

    [Fact]
    public async Task Native_video_rejects_ambiguous_success_before_registering_any_task()
    {
        const string ambiguous = """
            {"output":{"task_id":"native-task-fixture-01","task_id":"native-task-fixture-02","task_status":"PENDING"}}
            """;
        var fake = new FakeTransport(ambiguous);
        await using var app = await StartAsync(fake, BailianNativeModelCatalog.VideoGeneration);
        using var client = Client(app);
        using var submitted = await SendAsync(client, HttpMethod.Post, BailianMediaProvider.VideoGenerationPath, VideoBody, async: true);
        Assert.Equal(HttpStatusCode.BadGateway, submitted.StatusCode);
        foreach (var id in new[] { "native-task-fixture-01", "native-task-fixture-02" })
        {
            using var poll = await SendAsync(client, HttpMethod.Get, BailianMediaProvider.VideoTaskPath + id);
            Assert.Equal(HttpStatusCode.NotFound, poll.StatusCode);
        }
        Assert.Single(fake.Calls);
    }

    [Fact]
    public async Task Native_video_owner_gets_original_status_shape_and_poll_is_throttled()
    {
        var fake = new FakeTransport(VideoReply, VideoReply.Replace("PENDING", "RUNNING"));
        await using var app = await StartAsync(fake, BailianNativeModelCatalog.VideoGeneration);
        using var client = Client(app);
        using var submit = await SendAsync(client, HttpMethod.Post, BailianMediaProvider.VideoGenerationPath, VideoBody, async: true);
        submit.EnsureSuccessStatusCode();
        var task = BailianMediaProvider.VideoTaskPath + "native-task-fixture-01";
        using var poll = await SendAsync(client, HttpMethod.Get, task);
        Assert.Equal(HttpStatusCode.OK, poll.StatusCode);
        Assert.Equal(VideoReply.Replace("PENDING", "RUNNING"), await poll.Content.ReadAsStringAsync());
        using var tooSoon = await SendAsync(client, HttpMethod.Get, task);
        Assert.Equal(HttpStatusCode.TooManyRequests, tooSoon.StatusCode);
        Assert.Equal(2, fake.Calls.Count);
        Assert.Equal(BailianMediaProvider.TokenPlanBaseUrl + task, fake.Calls[1].Endpoint);
        Assert.Equal(HttpMethod.Get, fake.Calls[1].Method);
        Assert.Null(fake.Calls[1].Async);
    }

    [Theory]
    [InlineData(HttpStatusCode.BadRequest, HttpStatusCode.BadRequest, "InvalidParameter")]
    [InlineData(HttpStatusCode.TooManyRequests, HttpStatusCode.TooManyRequests, "Throttling")]
    [InlineData(HttpStatusCode.Unauthorized, HttpStatusCode.BadGateway, "ServiceUnavailable")]
    [InlineData(HttpStatusCode.ServiceUnavailable, HttpStatusCode.ServiceUnavailable, "ServiceUnavailable")]
    public async Task Native_non_success_is_local_and_does_not_echo_vendor_details(HttpStatusCode sourceStatus,
        HttpStatusCode expectedStatus, string expectedCode)
    {
        const string vendorDetail = "raw-fixture-internal-provider-diagnostic";
        var fake = new FakeTransport(JsonSerializer.Serialize(new
        {
            code = "UntrustedVendorCode",
            message = vendorDetail,
            credential = VendorKey
        })) { Code = sourceStatus };
        await using var app = await StartAsync(fake, BailianNativeModelCatalog.Synthesis);
        using var client = Client(app);
        using var response = await SendAsync(client, HttpMethod.Post, BailianMediaProvider.SynthesisPath, SpeechBody);
        var result = await response.Content.ReadAsStringAsync();
        Assert.Equal(expectedStatus, response.StatusCode);
        Assert.DoesNotContain(vendorDetail, result);
        Assert.DoesNotContain(VendorKey, result);
        Assert.DoesNotContain("UntrustedVendorCode", result);
        using var doc = JsonDocument.Parse(result);
        Assert.Equal(expectedCode, doc.RootElement.GetProperty("code").GetString());
        Assert.Equal(2, doc.RootElement.EnumerateObject().Count());
        Assert.Single(fake.Calls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Native_success_does_not_return_a_decoded_fixture_credential(bool propertyName)
    {
        var encodedFixture = "\\u0073" + VendorKey[1..];
        var diagnostic = propertyName
            ? "{\"" + encodedFixture + "\":\"fixture\"}"
            : "{\"fixture\":[\"" + encodedFixture + "\"]}";
        var raw = "{\"output\":" + diagnostic + "}";
        Assert.DoesNotContain(VendorKey, raw);
        var fake = new FakeTransport(raw);
        await using var app = await StartAsync(fake, BailianNativeModelCatalog.Synthesis);
        using var client = Client(app);
        using var response = await SendAsync(client, HttpMethod.Post, BailianMediaProvider.SynthesisPath, SpeechBody);
        var result = await response.Content.ReadAsStringAsync();
        Assert.Equal(HttpStatusCode.BadGateway, response.StatusCode);
        Assert.DoesNotContain("fixture", result);
        Assert.DoesNotContain(VendorKey, result);
        Assert.Single(fake.Calls);
    }

    [Fact]
    public async Task Native_redirect_is_not_followed_or_forwarded()
    {
        var fake = new FakeTransport(SpeechReply) { Code = HttpStatusCode.Redirect };
        await using var app = await StartAsync(fake, BailianNativeModelCatalog.Synthesis);
        using var client = Client(app);
        using var response = await SendAsync(client, HttpMethod.Post, BailianMediaProvider.SynthesisPath, SpeechBody);
        Assert.Equal(HttpStatusCode.BadGateway, response.StatusCode);
        Assert.Null(response.Headers.Location);
        Assert.Single(fake.Calls);
    }

    [Fact]
    public async Task Wire_body_limits_are_enforced_without_a_content_length()
    {
        using var stream = new MemoryStream(new byte[65]);
        await Assert.ThrowsAsync<NativeMediaSizeException>(() => BailianNativeMediaProtocol.ReadBoundedAsync(
            stream, length: null, maximum: 64, CancellationToken.None));
    }

    [Fact]
    public void Native_input_schema_does_not_accept_url_or_callback_fields()
    {
        using var asr = JsonDocument.Parse("""
            {"model":"qwen-audio-3.0-asr-flash","input":{"messages":[{"role":"user","content":[
                {"type":"input_audio","input_audio":{"data":"https://example.test/audio.wav"}}]}]},"parameters":{"format":"wav"}}
            """);
        Assert.False(BailianNativeMediaSchema.Accepts(asr.RootElement, ModelType.SpeechRecognition));
        using var video = JsonDocument.Parse(VideoBody);
        Assert.True(BailianNativeMediaSchema.Accepts(video.RootElement, ModelType.VideoGeneration));
    }

    private static async Task<WebApplication> StartAsync(FakeTransport fake, BailianNativeModel native,
        bool explicitModel = true, Action<IServiceCollection>? customize = null)
    {
        var root = Path.Combine(Path.GetTempPath(), "gateway-native-media-tests-" + Guid.NewGuid().ToString("N"));
        var app = GatewayHost.CreateHost("http://127.0.0.1:0", new LocalAppDataDirectoryProvider(dataDirectory: root),
            null, services =>
            {
                services.AddBailianNativeMediaProtocol();
                services.AddHttpClient(BailianNativeMediaProtocol.HttpClientName)
                    .ConfigurePrimaryHttpMessageHandler(() => fake);
                services.AddSingleton<IUsageLedger, InMemoryUsageLedger>();
                customize?.Invoke(services);
            });
        // Standalone branch exercises the entry point too; when integrated the production host maps it.
        if (!((IEndpointRouteBuilder)app).DataSources.SelectMany(static source => source.Endpoints)
            .OfType<RouteEndpoint>().Any(endpoint => endpoint.RoutePattern.RawText == BailianMediaProvider.SynthesisPath))
            app.MapBailianNativeMediaProtocol();
        var store = app.Services.GetRequiredService<IStoredGatewayConfigurationRepository>();
        var protector = app.Services.GetRequiredService<IReversibleSecretProtector>();
        await store.InitializeAsync();
        await store.UpsertLocalApiKeyAsync(new("key-a", "Caller A", LocalApiKey.ComputeSecretHash(LocalKey), true, DateTime.UtcNow, null));
        await store.UpsertLocalApiKeyAsync(new("key-b", "Caller B", LocalApiKey.ComputeSecretHash(SecondKey), true, DateTime.UtcNow, null));
        await store.UpsertProviderAsync(new("plan", "Mock Plan", BailianMediaProvider.TokenPlanBaseUrl,
            protector.Protect(VendorKey), true, 0, Kind: ProviderKind.BailianTokenPlan));
        var providerModelId = native.GetProviderModelId("plan");
        if (explicitModel) await store.UpsertProviderModelAsync(new(providerModelId, "plan", native.UpstreamModelId,
            native.DisplayName, "{}", true, 0, PrimaryModelType: native.ModelType));
        await app.StartAsync();
        return app;
    }

    private static HttpClient Client(WebApplication app) => new() { BaseAddress = new Uri(app.Urls.First()) };

    private static async Task<HttpResponseMessage> SendAsync(HttpClient client, HttpMethod method, string path,
        string? body = null, string? key = LocalKey, bool consent = true, bool async = false)
    {
        using var request = new HttpRequestMessage(method, path);
        if (key is not null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
        request.Headers.Add("X-DashScope-WorkSpace", "untrusted");
        if (consent) request.Headers.Add(BailianNativeMediaSchema.ConsentHeader, "true");
        if (async) request.Headers.Add(BailianNativeMediaProtocol.AsyncHeader, "enable");
        if (body is not null) request.Content = new StringContent(body, Encoding.UTF8, "application/json");
        return await client.SendAsync(request);
    }

    private sealed record WireCall(HttpMethod Method, string? Endpoint, string? Bearer, string? Body, string? Async,
        string? Consent, string? Forbidden);

    private sealed class FakeTransport(params string[] replies) : HttpMessageHandler
    {
        internal List<WireCall> Calls { get; } = [];
        internal HttpStatusCode Code { get; init; } = HttpStatusCode.OK;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            string? Get(string name) => request.Headers.TryGetValues(name, out var values) ? string.Join(",", values) : null;
            var result = replies[Math.Min(Calls.Count, replies.Length - 1)];
            Calls.Add(new(request.Method, request.RequestUri?.AbsoluteUri, request.Headers.Authorization?.Parameter,
                request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken),
                Get(BailianNativeMediaProtocol.AsyncHeader), Get(BailianNativeMediaSchema.ConsentHeader), Get("X-DashScope-WorkSpace")));
            var response = new HttpResponseMessage(Code) { Content = new StringContent(result, Encoding.UTF8, "application/json") };
            if (Code == HttpStatusCode.Redirect) response.Headers.Location = new Uri("https://unsafe.example.test");
            return response;
        }
    }
}
