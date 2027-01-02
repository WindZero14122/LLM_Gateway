using System.Buffers.Binary;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using LLMGateway.Core;
using LLMGateway.Infrastructure;
using LLMGateway.Infrastructure.Persistence;
using LLMGateway.Providers;
using LLMGateway.Server;
using LLMGateway.Server.Media;
using Microsoft.Extensions.DependencyInjection;

namespace LLMGateway.Tests;

public sealed class VendorNativeEndpointsTests
{
    private const string PublicId = "Fixture/Model";
    private const string LocalKey = "fixture-vendor-local-key";
    private const string UpstreamKey = "fixture-vendor-upstream-key";

    [Theory]
    [InlineData(UpstreamProtocol.BailianImages)]
    [InlineData(UpstreamProtocol.BailianSpeech)]
    [InlineData(UpstreamProtocol.BailianAudio3Speech)]
    [InlineData(UpstreamProtocol.BailianAudio4Speech)]
    [InlineData(UpstreamProtocol.BailianTranscriptions)]
    [InlineData(UpstreamProtocol.BailianAudio3Transcriptions)]
    [InlineData(UpstreamProtocol.BailianAudio4Transcriptions)]
    [InlineData(UpstreamProtocol.BailianVideos)]
    [InlineData(UpstreamProtocol.BailianTextEmbedding)]
    [InlineData(UpstreamProtocol.BailianMultimodalEmbedding)]
    [InlineData(UpstreamProtocol.BailianRerank)]
    [InlineData(UpstreamProtocol.MiMoSpeech)]
    [InlineData(UpstreamProtocol.MiMoTranscriptions)]
    [InlineData(UpstreamProtocol.BailianCompatibleImages)]
    public async Task Explicit_model_protocol_reaches_exact_vendor_address_and_preserves_native_shape(UpstreamProtocol protocol)
    {
        var descriptor = VendorModelProtocols.Find(protocol)!;
        var origin = protocol is UpstreamProtocol.MiMoSpeech or UpstreamProtocol.MiMoTranscriptions
            ? "https://relay.example:9443/mimo" : "https://workspace.cn-beijing.maas.aliyuncs.com";
        var (request, response) = Wire(protocol);
        using var upstream = new Upstream(origin + descriptor.UpstreamPath, response, protocol == UpstreamProtocol.BailianVideos);
        await using var app = GatewayHost.CreateHost("http://127.0.0.1:0", new LocalAppDataDirectoryProvider("LLMGateway",
            Path.Combine(Path.GetTempPath(), "vendor-protocol-fixtures", Guid.NewGuid().ToString("N"))), null,
            services => services.AddSingleton<IProviderHttpClientResolver>(upstream));
        var store = app.Services.GetRequiredService<IStoredGatewayConfigurationRepository>();
        var protector = app.Services.GetRequiredService<IReversibleSecretProtector>();
        await store.InitializeAsync();
        await store.UpsertLocalApiKeyAsync(new("key", "Fixture", LocalApiKey.ComputeSecretHash(LocalKey), true, DateTime.UtcNow, null));
        await store.UpsertLocalApiKeyAsync(new("other", "Other", LocalApiKey.ComputeSecretHash(LocalKey + "-other"), true, DateTime.UtcNow, null));
        await store.UpsertProviderAsync(new("fixture", "Fixture", origin + (origin.Contains("relay.example") ? "/v1" : "/compatible-mode/v1"),
            protector.Protect(UpstreamKey), true, 0, Kind: ProviderKind.OpenCodeZenApiKey, Protocol: UpstreamProtocol.AnthropicMessages));
        await store.UpsertProviderModelAsync(new("model", "fixture", "vendor-model", "Model", "{}", true, 0, Protocol: protocol,
            ModelTypesJson: GatewayConfigurationJson.SerializeModelTypes([descriptor.Type]), PrimaryModelType: descriptor.Type));
        await app.StartAsync();
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
        using var unauthorized = await PostAsync(null, request);
        Assert.Equal(HttpStatusCode.Unauthorized, unauthorized.StatusCode);

        using var result = await PostAsync(LocalKey, request);
        Assert.Equal(HttpStatusCode.OK, result.StatusCode);
        var received = await result.Content.ReadAsStringAsync();
        if (protocol == UpstreamProtocol.BailianVideos)
        {
            using var job = JsonDocument.Parse(received);
            var id = job.RootElement.GetProperty("output").GetProperty("task_id").GetString();
            Assert.NotEqual("vendor_task", id);
            using var wrong = new HttpRequestMessage(HttpMethod.Get, descriptor.GatewayPath + "/" + id);
            wrong.Headers.Authorization = new("Bearer", LocalKey + "-other");
            using var denied = await client.SendAsync(wrong);
            Assert.Equal(HttpStatusCode.NotFound, denied.StatusCode);
            using var right = new HttpRequestMessage(HttpMethod.Get, descriptor.GatewayPath + "/" + id);
            right.Headers.Authorization = new("Bearer", LocalKey);
            using var completed = await client.SendAsync(right);
            Assert.Equal(HttpStatusCode.OK, completed.StatusCode);
            Assert.Contains("SUCCEEDED", await completed.Content.ReadAsStringAsync());
            Assert.Equal(2, upstream.Sends);
        }
        else
        {
            Assert.Equal(response, received);
            Assert.Equal(1, upstream.Sends);
        }

        async Task<HttpResponseMessage> PostAsync(string? key, string body)
        {
            using var outgoing = new HttpRequestMessage(HttpMethod.Post, descriptor.GatewayPath)
            { Content = new StringContent(body, Encoding.UTF8, "application/json") };
            if (key is not null) outgoing.Headers.Authorization = new("Bearer", key);
            outgoing.Headers.Add("X-LLMGateway-Allow-Cloud-Processing", "true");
            if (protocol == UpstreamProtocol.BailianVideos) outgoing.Headers.Add("X-DashScope-Async", "enable");
            return await client.SendAsync(outgoing);
        }
    }

    [Fact]
    public void Vendor_validation_rejects_wrong_shape_remote_audio_duplicate_model_and_key_echo()
    {
        foreach (var raw in new[] {
            """{"model":"Fixture/Model","input":"hello","voice":"fixture"}""",
            """{"model":"Fixture/Model","model":"duplicate","messages":[{"role":"user","content":[{"type":"input_audio","input_audio":{"data":"https://example.test/sample.wav"}}]}]}""",
            """{"model":"Fixture/Model","messages":[{"role":"user","content":[{"type":"input_audio","input_audio":{"data":"https://example.test/sample.wav"}}]}]}""" })
        {
            using var input = JsonDocument.Parse(raw);
            Assert.False(VendorNativeEndpoints.TryValidateRequest(UpstreamProtocol.MiMoTranscriptions, input.RootElement, out _));
        }
        using var response = JsonDocument.Parse("""{"choices":[{"finish_reason":"stop","message":{"content":"fixture-vendor-upstream-key"}}]}""");
        Assert.False(VendorNativeEndpoints.IsValidResponse(UpstreamProtocol.MiMoTranscriptions, response.RootElement, UpstreamKey));
    }

    [Fact]
    public void Bailian_asr_protocol_variants_reject_each_others_request_shape()
    {
        var qwen3Payload = Wire(UpstreamProtocol.BailianTranscriptions).Request;
        var audio3Payload = Wire(UpstreamProtocol.BailianAudio3Transcriptions).Request;

        using var qwen3Json = JsonDocument.Parse(qwen3Payload);
        using var audio3Json = JsonDocument.Parse(audio3Payload);

        Assert.True(VendorNativeEndpoints.TryValidateRequest(UpstreamProtocol.BailianTranscriptions, qwen3Json.RootElement, out _));
        Assert.False(VendorNativeEndpoints.TryValidateRequest(UpstreamProtocol.BailianTranscriptions, audio3Json.RootElement, out _));
        Assert.True(VendorNativeEndpoints.TryValidateRequest(UpstreamProtocol.BailianAudio3Transcriptions, audio3Json.RootElement, out _));
        Assert.False(VendorNativeEndpoints.TryValidateRequest(UpstreamProtocol.BailianAudio3Transcriptions, qwen3Json.RootElement, out _));
    }

    [Fact]
    public void Default_parameters_fill_missing_fields_without_overwriting_downstream_and_fail_closed_when_required_voice_missing()
    {
        using var ttsMinimal = JsonDocument.Parse("""{"model":"Fixture/Model","input":{"text":"hello"}}""");
        Assert.True(VendorNativeEndpoints.TryValidateRequest(UpstreamProtocol.BailianAudio4Speech, ttsMinimal.RootElement, out _));

        // Missing voice and speaker_timbre without defaults must fail closed before upstream send.
        Assert.False(VendorNativeEndpoints.TryBuildUpstreamBody(
            UpstreamProtocol.BailianAudio4Speech, ttsMinimal.RootElement, "qwen-audio-4-tts", null, out _));

        var ttsDefaults = new VendorProtocolDefaultParameters(
            Voice: "longanhuan_v4", Format: "wav", SampleRate: 24000, SpeechMode: "prosody", EnableSsml: true);
        Assert.True(VendorNativeEndpoints.TryBuildUpstreamBody(
            UpstreamProtocol.BailianAudio4Speech, ttsMinimal.RootElement, "qwen-audio-4-tts", ttsDefaults, out var ttsBytes));
        using (var merged = JsonDocument.Parse(ttsBytes))
        {
            var input = merged.RootElement.GetProperty("input");
            Assert.Equal("qwen-audio-4-tts", merged.RootElement.GetProperty("model").GetString());
            Assert.Equal("longanhuan_v4", input.GetProperty("voice").GetString());
            Assert.Equal("wav", input.GetProperty("format").GetString());
            Assert.Equal(24000, input.GetProperty("sample_rate").GetInt32());
            Assert.Equal("prosody", input.GetProperty("speech_mode").GetString());
            Assert.True(input.GetProperty("enable_ssml").GetBoolean());
        }

        // Downstream-supplied values must never be overwritten by model defaults.
        using var ttsOverride = JsonDocument.Parse("""{"model":"Fixture/Model","input":{"text":"hello","voice":"custom_voice","sample_rate":16000}}""");
        Assert.True(VendorNativeEndpoints.TryBuildUpstreamBody(
            UpstreamProtocol.BailianAudio4Speech, ttsOverride.RootElement, "qwen-audio-4-tts", ttsDefaults, out var overrideBytes));
        using (var merged = JsonDocument.Parse(overrideBytes))
        {
            var input = merged.RootElement.GetProperty("input");
            Assert.Equal("custom_voice", input.GetProperty("voice").GetString());
            Assert.Equal(16000, input.GetProperty("sample_rate").GetInt32());
            Assert.Equal("wav", input.GetProperty("format").GetString());
        }

        // ASR Audio4 fills missing parameters without overwriting caller values.
        using var asrJson = JsonDocument.Parse("""{"model":"Fixture/Model","input":{"messages":[{"role":"user","content":[{"type":"input_audio","input_audio":{"data":"DATA"}}]}]},"parameters":{"language":"en"}}""".Replace("DATA", Wave()));
        var asrDefaults = new VendorProtocolDefaultParameters(
            Format: "wav", SampleRate: 16000, Language: "zh", EnableItn: true, EnableDiarization: true);
        Assert.True(VendorNativeEndpoints.TryBuildUpstreamBody(
            UpstreamProtocol.BailianAudio4Transcriptions, asrJson.RootElement, "qwen-audio-4-asr", asrDefaults, out var asrBytes));
        using (var merged = JsonDocument.Parse(asrBytes))
        {
            var parameters = merged.RootElement.GetProperty("parameters");
            Assert.Equal("en", parameters.GetProperty("language").GetString());
            Assert.Equal("wav", parameters.GetProperty("format").GetString());
            Assert.Equal(16000, parameters.GetProperty("sample_rate").GetInt32());
            Assert.True(parameters.GetProperty("enable_itn").GetBoolean());
            Assert.True(parameters.GetProperty("enable_diarization").GetBoolean());
        }
    }

    [Fact]
    public async Task Provider_model_default_parameters_persist_and_bump_configuration_revision()
    {
        var data = new LocalAppDataDirectoryProvider("LLMGateway",
            Path.Combine(Path.GetTempPath(), "default-params-migration", Guid.NewGuid().ToString("N")));
        await using var app = GatewayHost.CreateHost("http://127.0.0.1:0", data);
        var store = app.Services.GetRequiredService<IStoredGatewayConfigurationRepository>();
        var protector = app.Services.GetRequiredService<IReversibleSecretProtector>();
        await store.InitializeAsync();
        await store.UpsertProviderAsync(new("fixture", "Fixture", "https://dashscope.aliyuncs.com/compatible-mode/v1",
            protector.Protect(UpstreamKey), true, 0, Kind: ProviderKind.OpenAiCompatibleApiKey, Protocol: UpstreamProtocol.ChatCompletions));
        var initialModel = new StoredProviderModel("model", "fixture", "qwen-audio-4-tts", "TTS", "{}", true, 0,
            Protocol: UpstreamProtocol.BailianAudio4Speech,
            ModelTypesJson: GatewayConfigurationJson.SerializeModelTypes([ModelType.SpeechSynthesis]),
            PrimaryModelType: ModelType.SpeechSynthesis);
        await store.UpsertProviderModelAsync(initialModel);
        var revisionBefore = await store.GetConfigurationRevisionAsync();

        var defaultsJson = VendorProtocolDefaultParameters.SerializeForProtocol(
            UpstreamProtocol.BailianAudio4Speech,
            new VendorProtocolDefaultParameters(Voice: "longanhuan_v4", Format: "wav", SampleRate: 24000));
        await store.UpsertProviderModelAsync(initialModel with { DefaultParametersJson = defaultsJson });
        var revisionAfter = await store.GetConfigurationRevisionAsync();
        Assert.True(revisionAfter > revisionBefore);

        var reloaded = Assert.Single((await store.LoadAsync()).ProviderModels);
        Assert.Equal(defaultsJson, reloaded.DefaultParametersJson);
    }

    [Theory]
    [InlineData(ProviderKind.CodexOAuth)]
    [InlineData(ProviderKind.AcpAgent)]
    [InlineData(ProviderKind.BailianTokenPlan)]
    public async Task Custom_route_uses_its_own_key_and_refuses_a_revoked_connection_without_reload(ProviderKind kind)
    {
        const string origin = "https://relay.example:8443/mimo";
        var descriptor = VendorModelProtocols.Find(UpstreamProtocol.MiMoTranscriptions)!;
        var (request, response) = Wire(descriptor.Protocol);
        var tokenPlan = kind == ProviderKind.BailianTokenPlan;
        var modelId = tokenPlan ? BailianMediaProvider.TranscriptionModelId("fixture") : "fixture-custom-model";
        using var upstream = new Upstream(origin + descriptor.UpstreamPath, response, video: false,
            expectedModel: tokenPlan ? BailianMediaProvider.TranscriptionModel : "vendor-model");
        await using var app = GatewayHost.CreateHost("http://127.0.0.1:0", new LocalAppDataDirectoryProvider("LLMGateway",
            Path.Combine(Path.GetTempPath(), "custom-model-route-fixtures", Guid.NewGuid().ToString("N"))), null,
            services => services.AddSingleton<IProviderHttpClientResolver>(upstream));
        var store = app.Services.GetRequiredService<IStoredGatewayConfigurationRepository>();
        var protector = app.Services.GetRequiredService<IReversibleSecretProtector>();
        await store.InitializeAsync();
        await store.UpsertLocalApiKeyAsync(new("key", "Fixture", LocalApiKey.ComputeSecretHash(LocalKey), true, DateTime.UtcNow, null));
        var ownerEndpoint = tokenPlan ? BailianMediaProvider.TokenPlanBaseUrl : "";
        await store.UpsertProviderAsync(new("fixture", "Original", ownerEndpoint,
            tokenPlan ? protector.Protect("sk-sp-fixture-do-not-send") : "", true, 0, Kind: kind));
        if (!tokenPlan)
            await store.UpsertProviderModelAsync(new(modelId, "fixture", "vendor-model", "Model", "{}", true, 0,
                PrimaryModelType: descriptor.Type));
        var model = Assert.Single((await store.LoadAsync()).ProviderModels, candidate => candidate.Id == modelId);
        var connection = new StoredCustomModelConnection(model.ProviderId, model.Id, model.UpstreamModelId,
            descriptor.Type, descriptor.Protocol, origin, Guid.NewGuid().ToString("N"), protector.Protect(UpstreamKey));
        var custom = model with { CustomConnectionJson = connection.Serialize() };
        var revision = await store.GetConfigurationRevisionAsync();
        await store.SaveProviderModelConnectionAsync(model, custom);
        Assert.True(await store.GetConfigurationRevisionAsync() > revision);
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.SaveProviderModelConnectionAsync(model, model));
        var rebound = connection with { BaseUrl = "https://different.example/mimo", CredentialId = Guid.NewGuid().ToString("N") };
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.SaveProviderModelConnectionAsync(custom,
            custom with { CustomConnectionJson = rebound.Serialize() }));
        if (kind == ProviderKind.CodexOAuth)
            await store.UpsertExposedModelAsync(new("public-route", PublicId, "Model", "Direct", model.Id, null, true, 0));
        else
            request = request.Replace(PublicId, tokenPlan ? modelId : "Original/Model", StringComparison.Ordinal);
        await app.StartAsync();
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
        using var result = await SendAsync();
        Assert.Equal(HttpStatusCode.OK, result.StatusCode);
        Assert.Equal(response, await result.Content.ReadAsStringAsync());
        Assert.Equal(1, upstream.Sends);

        await store.SaveProviderModelConnectionAsync(custom, model);
        using var rejected = await SendAsync();
        Assert.False(rejected.IsSuccessStatusCode);
        Assert.Equal(1, upstream.Sends);

        async Task<HttpResponseMessage> SendAsync()
        {
            using var outgoing = new HttpRequestMessage(HttpMethod.Post, descriptor.GatewayPath)
            { Content = new StringContent(request, Encoding.UTF8, "application/json") };
            outgoing.Headers.Authorization = new("Bearer", LocalKey);
            outgoing.Headers.Add("X-LLMGateway-Allow-Cloud-Processing", "true");
            return await client.SendAsync(outgoing);
        }
    }

    private static (string Request, string Response) Wire(UpstreamProtocol protocol) => protocol switch
    {
        UpstreamProtocol.BailianImages => ("""{"model":"Fixture/Model","input":{"messages":[{"role":"user","content":[{"text":"cloud"}]}]}}""",
            """{"output":{"choices":[{"finish_reason":"stop","message":{"content":[{"image":"https://asset.example/image.png"}]}}]}}"""),
        UpstreamProtocol.BailianSpeech => ("""{"model":"Fixture/Model","input":{"text":"hello","voice":"Cherry"}}""",
            """{"output":{"audio":{"url":"https://asset.example/speech.wav"}}}"""),
        UpstreamProtocol.BailianAudio3Speech => ("""{"model":"Fixture/Model","input":{"text":"hello","voice":"Cherry","format":"wav","sample_rate":22050}}""",
            """{"output":{"audio":{"url":"https://asset.example/speech.wav"}}}"""),
        UpstreamProtocol.BailianAudio4Speech => ("""{"model":"Fixture/Model","input":{"text":"hello","voice":"longanhuan_v4","format":"wav","sample_rate":24000,"speech_mode":"prosody"}}""",
            """{"output":{"audio":{"url":"https://asset.example/speech.wav"}}}"""),
        UpstreamProtocol.BailianTranscriptions => ("""{"model":"Fixture/Model","input":{"messages":[{"role":"user","content":[{"audio":"DATA"}]}]}}""".Replace("DATA", Wave()),
            """{"output":{"choices":[{"finish_reason":"stop","message":{"content":[{"text":"hello"}]}}]}}"""),
        UpstreamProtocol.BailianAudio3Transcriptions => ("""{"model":"Fixture/Model","input":{"messages":[{"role":"user","content":[{"type":"input_audio","input_audio":{"data":"DATA"}}]}]},"parameters":{"format":"wav","sample_rate":16000}}""".Replace("DATA", Wave()),
            """{"output":{"text":"hello"}}"""),
        UpstreamProtocol.BailianAudio4Transcriptions => ("""{"model":"Fixture/Model","input":{"messages":[{"role":"user","content":[{"type":"input_audio","input_audio":{"data":"DATA"}}]}]},"parameters":{"format":"wav","sample_rate":16000,"enable_diarization":true}}""".Replace("DATA", Wave()),
            """{"output":{"text":"hello"}}"""),
        UpstreamProtocol.BailianVideos => ("""{"model":"Fixture/Model","input":{"prompt":"cloud"}}""", """{"output":{"task_id":"vendor_task","task_status":"PENDING"}}"""),
        UpstreamProtocol.BailianTextEmbedding => ("""{"model":"Fixture/Model","input":{"texts":["hello"]}}""", """{"output":{"embeddings":[{"text_index":0,"embedding":[0.4]}]}}"""),
        UpstreamProtocol.BailianMultimodalEmbedding => ("""{"model":"Fixture/Model","input":{"contents":[{"text":"hello"}]}}""", """{"output":{"embeddings":[{"embedding":[0.4]}]}}"""),
        UpstreamProtocol.BailianRerank => ("""{"model":"Fixture/Model","input":{"query":"hello","documents":["hello"]}}""", """{"output":{"results":[{"index":0,"relevance_score":0.9}]}}"""),
        UpstreamProtocol.MiMoSpeech => ("""{"model":"Fixture/Model","messages":[{"role":"assistant","content":"hello"}],"audio":{"format":"wav"}}""",
            """{"choices":[{"finish_reason":"stop","message":{"audio":{"data":"DATA"}}}]}""".Replace("DATA", Wave()["data:audio/wav;base64,".Length..])),
        UpstreamProtocol.MiMoTranscriptions => ("""{"model":"Fixture/Model","messages":[{"role":"user","content":[{"type":"input_audio","input_audio":{"data":"DATA"}}]}]}""".Replace("DATA", Wave()),
            """{"choices":[{"finish_reason":"stop","message":{"content":"hello"}}]}"""),
        _ => ("""{"model":"Fixture/Model","prompt":"cloud"}""", """{"data":[{"url":"https://asset.example/image.png"}]}""")
    };

    private static string Wave()
    {
        var bytes = new byte[364];
        "RIFF"u8.CopyTo(bytes);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(4), 356);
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
        return "data:audio/wav;base64," + Convert.ToBase64String(bytes);
    }

    private sealed class Upstream(string target, string response, bool video, string expectedModel = "vendor-model") : HttpMessageHandler, IProviderHttpClientResolver
    {
        private HttpClient? _client;
        internal int Sends { get; private set; }
        public ProviderHttpClientLease AcquireClient(ProviderNetworkOptions options, ProviderHttpPurpose purpose)
        {
            Assert.Equal(ProviderHttpPurpose.SpecialTextInference, purpose);
            return new(_client ??= new(this, disposeHandler: false));
        }
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Sends++;
            Assert.Equal(new AuthenticationHeaderValue("Bearer", UpstreamKey), request.Headers.Authorization);
            if (request.Method == HttpMethod.Get)
            {
                Assert.True(video);
                Assert.Equal(new Uri(target).GetLeftPart(UriPartial.Authority) + "/api/v1/tasks/vendor_task", request.RequestUri!.AbsoluteUri);
                return new(HttpStatusCode.OK) { Content = new StringContent("""{"output":{"task_id":"vendor_task","task_status":"SUCCEEDED","video_url":"https://asset.example/output.mp4"}}""", Encoding.UTF8, "application/json") };
            }
            Assert.Equal(target, request.RequestUri!.AbsoluteUri);
            using var json = JsonDocument.Parse(await request.Content!.ReadAsByteArrayAsync(cancellationToken));
            Assert.Equal(expectedModel, json.RootElement.GetProperty("model").GetString());
            if (video) Assert.Equal("enable", Assert.Single(request.Headers.GetValues("X-DashScope-Async")));
            return new(HttpStatusCode.OK) { Content = new StringContent(response, Encoding.UTF8, "application/json") };
        }
        protected override void Dispose(bool disposing)
        {
            if (disposing) _client?.Dispose();
            base.Dispose(disposing);
        }
    }
}
