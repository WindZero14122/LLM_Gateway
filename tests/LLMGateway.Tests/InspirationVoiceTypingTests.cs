using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using LLMGateway.App;
using LLMGateway.Core;
using LLMGateway.Core.Usage;
using LLMGateway.Infrastructure;
using LLMGateway.Infrastructure.Persistence;
using LLMGateway.Providers;
using LLMGateway.Server;
using LLMGateway.Server.Media;
using Microsoft.Extensions.DependencyInjection;

namespace LLMGateway.Tests;

public sealed class InspirationVoiceTypingTests
{
    private const string FixtureKey = "sk-fixture-secret-should-not-leak";

    [Fact]
    public void BuildWaveBytesCreatesValid16KhzMonoPcmWaveAcceptedByBailianWaveInput()
    {
        var pcm = new byte[WindowsAudioRecorder.BytesPerSecond]; // 1 second of 16kHz 16-bit mono PCM
        var wave = WindowsAudioRecorder.BuildWaveBytes(pcm);

        Assert.Equal(44 + pcm.Length, wave.Length);
        Assert.Equal(1000, BailianWaveInput.ReadDurationMilliseconds(wave));
    }

    [Fact]
    public void BuildWaveBytesAlignsOddPcmByteLengthTo16BitSampleBoundary()
    {
        var pcm = new byte[3201];
        var wave = WindowsAudioRecorder.BuildWaveBytes(pcm);

        Assert.Equal(44 + 3200, wave.Length);
        Assert.Equal(100, BailianWaveInput.ReadDurationMilliseconds(wave));
    }

    [Fact]
    public void TryExtractTranscriptTextParsesOpenAiJsonAndPlainText()
    {
        Assert.True(InternalVoiceTranscriptionService.TryExtractTranscriptText(
            UpstreamProtocol.OpenAiTranscriptions,
            "application/json",
            """{"text":"  你好，世界  "}""",
            out var jsonText));
        Assert.Equal("你好，世界", jsonText);

        Assert.True(InternalVoiceTranscriptionService.TryExtractTranscriptText(
            UpstreamProtocol.OpenAiTranscriptions,
            "text/plain",
            "  hello world \n",
            out var plainText));
        Assert.Equal("hello world", plainText);
    }

    [Fact]
    public void TryExtractTranscriptTextParsesBailianMultimodalAndLegacyOutput()
    {
        var multimodal = """
        {
          "output": {
            "choices": [
              {
                "finish_reason": "stop",
                "message": {
                  "role": "assistant",
                  "content": [
                    { "text": "第一句，" },
                    { "text": "第二句。" }
                  ]
                }
              }
            ]
          }
        }
        """;
        Assert.True(InternalVoiceTranscriptionService.TryExtractTranscriptText(
            UpstreamProtocol.BailianTranscriptions,
            "application/json",
            multimodal,
            out var text));
        Assert.Equal("第一句，第二句。", text);

        var legacy = """{"output":{"text":" 兼容文本输出 "}}""";
        Assert.True(InternalVoiceTranscriptionService.TryExtractTranscriptText(
            UpstreamProtocol.BailianTranscriptions,
            "application/json",
            legacy,
            out var legacyText));
        Assert.Equal("兼容文本输出", legacyText);

        Assert.True(InternalVoiceTranscriptionService.TryExtractTranscriptText(
            UpstreamProtocol.BailianAudio3Transcriptions,
            "application/json",
            legacy,
            out var audio3Text));
        Assert.Equal("兼容文本输出", audio3Text);
    }

    [Fact]
    public void TryExtractTranscriptTextParsesMiMoResponse()
    {
        var mimo = """
        {
          "choices": [
            {
              "finish_reason": "stop",
              "message": {
                "role": "assistant",
                "content": "  小米语音识别结果  "
              }
            }
          ]
        }
        """;
        Assert.True(InternalVoiceTranscriptionService.TryExtractTranscriptText(
            UpstreamProtocol.MiMoTranscriptions,
            "application/json",
            mimo,
            out var text));
        Assert.Equal("小米语音识别结果", text);
    }

    [Theory]
    [InlineData(UpstreamProtocol.BailianAudio3Transcriptions, "qwen-audio-3.0-asr-flash", "https://dashscope.aliyuncs.com/compatible-mode/v1", "https://dashscope.aliyuncs.com/api/v1/services/aigc/multimodal-generation/generation", """{"output":{"text":"百炼3.0识别"}}""", "百炼3.0识别")]
    [InlineData(UpstreamProtocol.BailianAudio4Transcriptions, "qwen-audio-4-asr", "https://dashscope.aliyuncs.com/compatible-mode/v1", "https://dashscope.aliyuncs.com/api/v1/services/aigc/multimodal-generation/generation", """{"output":{"text":"百炼4识别"}}""", "百炼4识别")]
    [InlineData(UpstreamProtocol.BailianTranscriptions, "qwen3-asr-flash", "https://dashscope.aliyuncs.com/compatible-mode/v1", "https://dashscope.aliyuncs.com/api/v1/services/aigc/multimodal-generation/generation", """{"output":{"choices":[{"finish_reason":"stop","message":{"content":[{"text":"百炼3识别"}]}}]}}""", "百炼3识别")]
    [InlineData(UpstreamProtocol.MiMoTranscriptions, "mimo-v2.5-asr", "https://api.xiaomimimo.com/v1", "https://api.xiaomimimo.com/v1/chat/completions", """{"choices":[{"finish_reason":"stop","message":{"content":"小米识别"}}]}""", "小米识别")]
    public async Task TranscribeAsyncSendsFixedLengthProtocolMatchedJsonPayload(
        UpstreamProtocol protocol,
        string upstreamModelId,
        string baseUrl,
        string expectedEndpoint,
        string responseJson,
        string expectedText)
    {
        var wave = WindowsAudioRecorder.BuildWaveBytes(new byte[320]);
        var expectedDataUrl = "data:audio/wav;base64," + Convert.ToBase64String(wave);
        using var upstream = new StubUpstream(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(responseJson, Encoding.UTF8, "application/json")
        });
        var ledger = new InMemoryUsageLedger();
        await using var host = await CreateHostAsync(protocol, upstreamModelId, baseUrl, upstream, ledger);
        var service = host.Services.GetRequiredService<InternalVoiceTranscriptionService>();

        var result = await service.TranscribeAsync("Fixture/Asr", wave, CancellationToken.None);

        Assert.True(result.Succeeded);
        Assert.Equal(expectedText, result.Text);
        Assert.Equal(expectedEndpoint, upstream.LastUri!.AbsoluteUri);
        Assert.Equal("application/json", upstream.LastContentType);
        Assert.NotNull(upstream.LastContentLength);
        Assert.Equal(upstream.LastBody!.Length, upstream.LastContentLength);
        Assert.Equal(new AuthenticationHeaderValue("Bearer", FixtureKey), upstream.LastAuthorization);

        using var json = JsonDocument.Parse(upstream.LastBody);
        var root = json.RootElement;
        Assert.Equal(upstreamModelId, root.GetProperty("model").GetString());
        if (protocol is UpstreamProtocol.BailianAudio3Transcriptions or UpstreamProtocol.BailianAudio4Transcriptions)
        {
            var part = root.GetProperty("input").GetProperty("messages")[0].GetProperty("content")[0];
            Assert.Equal("input_audio", part.GetProperty("type").GetString());
            Assert.Equal(expectedDataUrl, part.GetProperty("input_audio").GetProperty("data").GetString());
            Assert.Equal("wav", root.GetProperty("parameters").GetProperty("format").GetString());
            Assert.Equal(16000, root.GetProperty("parameters").GetProperty("sample_rate").GetInt32());
        }
        else if (protocol == UpstreamProtocol.BailianTranscriptions)
        {
            var part = root.GetProperty("input").GetProperty("messages")[0].GetProperty("content")[0];
            Assert.Equal(expectedDataUrl, part.GetProperty("audio").GetString());
            Assert.True(root.GetProperty("parameters").GetProperty("asr_options").GetProperty("enable_itn").GetBoolean());
        }
        else
        {
            Assert.False(root.GetProperty("stream").GetBoolean());
            var part = root.GetProperty("messages")[0].GetProperty("content")[0];
            Assert.Equal("input_audio", part.GetProperty("type").GetString());
            var inputAudio = part.GetProperty("input_audio");
            Assert.Equal(expectedDataUrl, inputAudio.GetProperty("data").GetString());
            Assert.False(inputAudio.TryGetProperty("format", out _));
        }

        var record = Assert.Single(await ledger.GetRecentAsync());
        Assert.Equal(200, record.FinalStatusCode);
        Assert.Equal(LogicalRequestStatus.Succeeded, record.FinalStatus);
        var attempt = Assert.Single(record.Attempts);
        Assert.Null(attempt.FailureReason);
        Assert.True(attempt.IsWinner);
    }

    [Theory]
    [InlineData(HttpStatusCode.PaymentRequired, "asr_insufficient_balance", "余额不足")]
    [InlineData(HttpStatusCode.BadRequest, "asr_upstream_rejected", "HTTP 400")]
    [InlineData(HttpStatusCode.NotFound, "asr_upstream_rejected", "HTTP 404")]
    [InlineData(HttpStatusCode.UnprocessableEntity, "asr_upstream_rejected", "HTTP 422")]
    public async Task TranscribeAsyncMapsUpstreamErrorsWithoutLeakingSecretsOrBody(
        HttpStatusCode statusCode,
        string expectedFailureReason,
        string expectedMessageFragment)
    {
        var wave = WindowsAudioRecorder.BuildWaveBytes(new byte[320]);
        var leakedBody = "{\"error\":\"sensitive-upstream-detail " + FixtureKey + "\"}";
        using var upstream = new StubUpstream(_ => new HttpResponseMessage(statusCode)
        {
            Content = new StringContent(leakedBody, Encoding.UTF8, "application/json")
        });
        var ledger = new InMemoryUsageLedger();
        await using var host = await CreateHostAsync(
            UpstreamProtocol.BailianAudio3Transcriptions,
            "qwen-audio-3.0-asr-flash",
            "https://dashscope.aliyuncs.com/compatible-mode/v1",
            upstream,
            ledger);
        var service = host.Services.GetRequiredService<InternalVoiceTranscriptionService>();

        var result = await service.TranscribeAsync("Fixture/Asr", wave, CancellationToken.None);

        Assert.False(result.Succeeded);
        Assert.NotNull(result.ErrorMessage);
        Assert.Contains(expectedMessageFragment, result.ErrorMessage);
        Assert.DoesNotContain(FixtureKey, result.ErrorMessage);
        Assert.DoesNotContain("sensitive-upstream-detail", result.ErrorMessage);
        if (statusCode == HttpStatusCode.UnprocessableEntity)
            Assert.DoesNotContain("重新选择", result.ErrorMessage);

        var record = Assert.Single(await ledger.GetRecentAsync());
        Assert.Equal((int)statusCode, record.FinalStatusCode);
        Assert.Equal(LogicalRequestStatus.Failed, record.FinalStatus);
        var attempt = Assert.Single(record.Attempts);
        Assert.Equal(expectedFailureReason, attempt.FailureReason);
        Assert.False(attempt.IsWinner);
    }

    [Fact]
    public async Task TranscribeAsyncRejectsCompressedSuccessResponse()
    {
        var wave = WindowsAudioRecorder.BuildWaveBytes(new byte[320]);
        using var upstream = new StubUpstream(_ =>
        {
            var content = new ByteArrayContent([0x1f, 0x8b, 0x08, 0x00]);
            content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
            content.Headers.ContentEncoding.Add("gzip");
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
        });
        var ledger = new InMemoryUsageLedger();
        await using var host = await CreateHostAsync(
            UpstreamProtocol.BailianAudio3Transcriptions,
            "qwen-audio-3.0-asr-flash",
            "https://dashscope.aliyuncs.com/compatible-mode/v1",
            upstream,
            ledger);
        var service = host.Services.GetRequiredService<InternalVoiceTranscriptionService>();

        var result = await service.TranscribeAsync("Fixture/Asr", wave, CancellationToken.None);

        Assert.False(result.Succeeded);
        Assert.Contains("无法解析", result.ErrorMessage);
        var record = Assert.Single(await ledger.GetRecentAsync());
        Assert.Equal(502, record.FinalStatusCode);
        Assert.Equal("asr_invalid_response", Assert.Single(record.Attempts).FailureReason);
    }

    [Fact]
    public async Task TranscribeAsyncAppliesConfiguredDefaultParametersForAudio4AndMiMo()
    {
        var wave = WindowsAudioRecorder.BuildWaveBytes(new byte[320]);
        var audio4Defaults = VendorProtocolDefaultParameters.SerializeForProtocol(
            UpstreamProtocol.BailianAudio4Transcriptions,
            new VendorProtocolDefaultParameters(
                Language: "zh",
                LanguageHints: ["zh", "en"],
                EnableItn: true,
                EnableDiarization: true));
        using var audio4Upstream = new StubUpstream(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("""{"output":{"text":"百炼4默认参数识别"}}""", Encoding.UTF8, "application/json")
        });
        await using (var host = await CreateHostAsync(
            UpstreamProtocol.BailianAudio4Transcriptions,
            "qwen-audio-4-asr",
            "https://dashscope.aliyuncs.com/compatible-mode/v1",
            audio4Upstream,
            new InMemoryUsageLedger(),
            audio4Defaults))
        {
            var result = await host.Services.GetRequiredService<InternalVoiceTranscriptionService>()
                .TranscribeAsync("Fixture/Asr", wave, CancellationToken.None);
            Assert.True(result.Succeeded);
            using var json = JsonDocument.Parse(audio4Upstream.LastBody!);
            var parameters = json.RootElement.GetProperty("parameters");
            Assert.Equal("wav", parameters.GetProperty("format").GetString());
            Assert.Equal(16000, parameters.GetProperty("sample_rate").GetInt32());
            Assert.Equal("zh", parameters.GetProperty("language").GetString());
            Assert.Equal(["zh", "en"], parameters.GetProperty("language_hints").EnumerateArray().Select(e => e.GetString()!).ToArray());
            Assert.True(parameters.GetProperty("enable_itn").GetBoolean());
            Assert.True(parameters.GetProperty("enable_diarization").GetBoolean());
        }

        var mimoDefaults = VendorProtocolDefaultParameters.SerializeForProtocol(
            UpstreamProtocol.MiMoTranscriptions,
            new VendorProtocolDefaultParameters(Language: "auto"));
        using var mimoUpstream = new StubUpstream(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("""{"choices":[{"finish_reason":"stop","message":{"content":"小米默认参数识别"}}]}""", Encoding.UTF8, "application/json")
        });
        await using (var host = await CreateHostAsync(
            UpstreamProtocol.MiMoTranscriptions,
            "mimo-v2.5-asr",
            "https://api.xiaomimimo.com/v1",
            mimoUpstream,
            new InMemoryUsageLedger(),
            mimoDefaults))
        {
            var result = await host.Services.GetRequiredService<InternalVoiceTranscriptionService>()
                .TranscribeAsync("Fixture/Asr", wave, CancellationToken.None);
            Assert.True(result.Succeeded);
            using var json = JsonDocument.Parse(mimoUpstream.LastBody!);
            Assert.Equal("auto", json.RootElement.GetProperty("asr_options").GetProperty("language").GetString());
        }
    }

    private static async Task<Microsoft.AspNetCore.Builder.WebApplication> CreateHostAsync(
        UpstreamProtocol protocol,
        string upstreamModelId,
        string baseUrl,
        IProviderHttpClientResolver resolver,
        IUsageLedger ledger,
        string? defaultParametersJson = null)
    {
        var directories = new LocalAppDataDirectoryProvider(
            "LLMGateway",
            Path.Combine(Path.GetTempPath(), "voice-asr-fixtures", Guid.NewGuid().ToString("N")));
        var app = GatewayHost.CreateHost("http://127.0.0.1:0", directories, null, services =>
        {
            services.AddSingleton(resolver);
            services.AddSingleton(ledger);
        });
        var store = app.Services.GetRequiredService<IStoredGatewayConfigurationRepository>();
        var protector = app.Services.GetRequiredService<IReversibleSecretProtector>();
        await store.InitializeAsync();
        await store.UpsertProviderAsync(new StoredProvider(
            "fixture", "Fixture", baseUrl, protector.Protect(FixtureKey), true, 0,
            Kind: ProviderKind.OpenAiCompatibleApiKey, Protocol: UpstreamProtocol.ChatCompletions));
        await store.UpsertProviderModelAsync(new StoredProviderModel(
            "model", "fixture", upstreamModelId, "Asr", "{}", true, 0, Protocol: protocol,
            ModelTypesJson: GatewayConfigurationJson.SerializeModelTypes([ModelType.SpeechRecognition]),
            PrimaryModelType: ModelType.SpeechRecognition,
            DefaultParametersJson: defaultParametersJson));
        await app.Services.GetRequiredService<GatewayRuntimeConfiguration>().InitializeAsync();
        return app;
    }

    private sealed class StubUpstream(Func<HttpRequestMessage, HttpResponseMessage> responder)
        : HttpMessageHandler, IProviderHttpClientResolver
    {
        private HttpClient? _client;
        internal Uri? LastUri { get; private set; }
        internal string? LastContentType { get; private set; }
        internal long? LastContentLength { get; private set; }
        internal byte[]? LastBody { get; private set; }
        internal AuthenticationHeaderValue? LastAuthorization { get; private set; }

        public ProviderHttpClientLease AcquireClient(ProviderNetworkOptions options, ProviderHttpPurpose purpose)
            => new(_client ??= new HttpClient(this, disposeHandler: false));

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            LastUri = request.RequestUri;
            LastAuthorization = request.Headers.Authorization;
            LastContentType = request.Content?.Headers.ContentType?.MediaType;
            LastContentLength = request.Content?.Headers.ContentLength;
            LastBody = request.Content is null ? null : await request.Content.ReadAsByteArrayAsync(cancellationToken);
            return responder(request);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) _client?.Dispose();
            base.Dispose(disposing);
        }
    }

    [Fact]
    public void Inspiration_save_state_policy_flags_text_or_pending_images_as_unsaved()
    {
        Assert.False(InspirationSaveStatePolicy.HasUnsavedCreateDraft(null, 0));
        Assert.False(InspirationSaveStatePolicy.HasUnsavedCreateDraft(string.Empty, 0));
        Assert.False(InspirationSaveStatePolicy.HasUnsavedCreateDraft("   \r\n\t ", 0));
        Assert.True(InspirationSaveStatePolicy.HasUnsavedCreateDraft("idea", 0));
        Assert.True(InspirationSaveStatePolicy.HasUnsavedCreateDraft(string.Empty, 1));
        Assert.True(InspirationSaveStatePolicy.HasUnsavedCreateDraft("   ", 2));
    }

    [Fact]
    public void Inspiration_page_removes_edit_voice_button_and_moves_create_save_indicator_to_focus_underline()
    {
        var repoRoot = FindRepositoryRoot();
        var xamlPath = Path.Combine(repoRoot, "src", "LLMGateway.App", "InspirationPage.xaml");
        var csPath = Path.Combine(repoRoot, "src", "LLMGateway.App", "InspirationPage.xaml.cs");

        var xaml = File.ReadAllText(xamlPath);
        var cs = File.ReadAllText(csPath);

        Assert.DoesNotContain("EditVoiceButton", xaml, StringComparison.Ordinal);
        Assert.DoesNotContain("EditVoiceIcon", xaml, StringComparison.Ordinal);
        Assert.DoesNotContain("EditVoiceError", xaml, StringComparison.Ordinal);
        Assert.DoesNotContain("EditVoiceButton", cs, StringComparison.Ordinal);
        Assert.DoesNotContain("EditVoiceIcon", cs, StringComparison.Ordinal);
        Assert.DoesNotContain("EditVoiceError", cs, StringComparison.Ordinal);
        Assert.DoesNotContain("_voiceTargetIsEdit", cs, StringComparison.Ordinal);

        Assert.Contains("CreateVoiceButton", xaml, StringComparison.Ordinal);
        Assert.Contains("CreateSaveButton", xaml, StringComparison.Ordinal);
        Assert.Contains("PlaceholderText=\"首行标题，后续正文 · Ctrl+S 保存\"", xaml, StringComparison.Ordinal);

        var createGridStart = xaml.IndexOf("x:Name=\"ContentBox\"", StringComparison.Ordinal);
        var createErrorStart = xaml.IndexOf("x:Name=\"CreateVoiceError\"", createGridStart, StringComparison.Ordinal);
        Assert.True(createGridStart >= 0 && createErrorStart > createGridStart);
        var createInputBlock = xaml[createGridStart..createErrorStart];
        Assert.DoesNotContain("InspirationSaveStateSavedBrush", createInputBlock, StringComparison.Ordinal);
        Assert.DoesNotContain("EditContentStatusBar", xaml, StringComparison.Ordinal);
        Assert.DoesNotContain("EditContentStatusBar", cs, StringComparison.Ordinal);

        Assert.Contains("TextControlBorderBrushFocused", cs, StringComparison.Ordinal);
        Assert.Contains("EditContentBox.Resources[\"TextControlBorderBrushFocused\"]", cs, StringComparison.Ordinal);
        Assert.Contains("InspirationSaveStatePolicy.HasUnsavedCreateDraft", cs, StringComparison.Ordinal);
    }

    private static string FindRepositoryRoot()
    {
        for (var current = AppContext.BaseDirectory; !string.IsNullOrEmpty(current); current = Directory.GetParent(current)?.FullName)
        {
            if (File.Exists(Path.Combine(current, "LLMGateway.slnx")))
                return current;
        }
        throw new DirectoryNotFoundException("Could not locate the LLM Gateway repository root.");
    }
}
