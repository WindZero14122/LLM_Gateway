using LLMGateway.Core;

namespace LLMGateway.Tests;

public sealed class VendorModelProtocolsTests
{
    [Theory]
    [InlineData(UpstreamProtocol.BailianImages, ModelType.ImageGeneration, VendorModelProtocols.MultimodalPath)]
    [InlineData(UpstreamProtocol.BailianSpeech, ModelType.SpeechSynthesis, VendorModelProtocols.MultimodalPath)]
    [InlineData(UpstreamProtocol.BailianAudio3Speech, ModelType.SpeechSynthesis, VendorModelProtocols.SpeechSynthesizerPath)]
    [InlineData(UpstreamProtocol.BailianAudio4Speech, ModelType.SpeechSynthesis, VendorModelProtocols.SpeechSynthesizerPath)]
    [InlineData(UpstreamProtocol.BailianTranscriptions, ModelType.SpeechRecognition, VendorModelProtocols.MultimodalPath)]
    [InlineData(UpstreamProtocol.BailianAudio3Transcriptions, ModelType.SpeechRecognition, VendorModelProtocols.MultimodalPath)]
    [InlineData(UpstreamProtocol.BailianAudio4Transcriptions, ModelType.SpeechRecognition, VendorModelProtocols.MultimodalPath)]
    [InlineData(UpstreamProtocol.BailianVideos, ModelType.VideoGeneration, VendorModelProtocols.VideoPath)]
    [InlineData(UpstreamProtocol.BailianTextEmbedding, ModelType.Embedding, VendorModelProtocols.TextEmbeddingPath)]
    [InlineData(UpstreamProtocol.BailianMultimodalEmbedding, ModelType.Embedding, VendorModelProtocols.MultimodalEmbeddingPath)]
    [InlineData(UpstreamProtocol.BailianRerank, ModelType.Rerank, VendorModelProtocols.RerankPath)]
    [InlineData(UpstreamProtocol.BailianCompatibleImages, ModelType.ImageGeneration, "/compatible-mode/v1/images/generations")]
    public void Bailian_choices_are_bound_to_the_selected_workspace_origin(UpstreamProtocol protocol, ModelType type, string path)
    {
        const string origin = "https://fixture.cn-beijing.maas.aliyuncs.com";
        var descriptor = Assert.IsType<VendorModelProtocol>(VendorModelProtocols.Find(protocol));
        Assert.True(VendorModelProtocols.TryResolve(descriptor, origin + "/compatible-mode/v1", out var endpoint));
        Assert.Equal(origin + path, endpoint!.AbsoluteUri);
        Assert.True(VendorModelProtocols.TryResolve(descriptor, "https://relay.example:8443/proxy/compatible-mode/v1", out var relay));
        Assert.Equal("https://relay.example:8443/proxy" + path, relay!.AbsoluteUri);
        Assert.False(VendorModelProtocols.TryResolve(descriptor, origin + "/api/v1?api_key=fixture", out _));
        var context = new ModelEditorProtocolContext(ProviderKind.OpenAiCompatibleApiKey, UpstreamProtocol.Responses, origin + "/compatible-mode/v1");
        Assert.Contains(protocol, ModelEditorProtocolLabels.SpecialProtocolChoices(type, context));
        Assert.Equal(descriptor.GatewayPath, ModelEditorProtocolLabels.SpecialRequestPath(type, context, protocol));
    }

    [Theory]
    [InlineData(UpstreamProtocol.MiMoSpeech, ModelType.SpeechSynthesis)]
    [InlineData(UpstreamProtocol.MiMoTranscriptions, ModelType.SpeechRecognition)]
    public void MiMo_speech_uses_official_chat_wire_without_enabling_chat_routing(UpstreamProtocol protocol, ModelType type)
    {
        var descriptor = Assert.IsType<VendorModelProtocol>(VendorModelProtocols.Find(protocol));
        Assert.True(VendorModelProtocols.TryResolve(descriptor, "https://api.xiaomimimo.com/v1", out var endpoint));
        Assert.Equal("https://api.xiaomimimo.com/v1/chat/completions", endpoint!.AbsoluteUri);
        Assert.True(CompatibleModelProtocolPolicy.IsDedicated(protocol));
        Assert.True(VendorModelProtocols.TryResolve(descriptor, "https://relay.example:8443/api/v1", out var relay));
        Assert.Equal("https://relay.example:8443/api/v1/chat/completions", relay!.AbsoluteUri);
        var context = new ModelEditorProtocolContext(ProviderKind.OpenAiCompatibleApiKey, UpstreamProtocol.ChatCompletions, "https://api.xiaomimimo.com/v1");
        Assert.Contains(protocol, ModelEditorProtocolLabels.SpecialProtocolChoices(type, context));
        Assert.Contains(protocol, ModelEditorProtocolLabels.SpecialProtocolChoices(type, context with { ProviderKind = ProviderKind.CodexOAuth, BaseUrl = null }));
    }

    [Theory]
    [InlineData(UpstreamProtocol.BailianSpeech, "百炼原生语音合成（Qwen3-TTS 系列）")]
    [InlineData(UpstreamProtocol.BailianAudio3Speech, "百炼原生语音合成（Qwen-Audio-3.0-TTS 系列）")]
    [InlineData(UpstreamProtocol.BailianAudio4Speech, "百炼原生语音合成（Qwen-Audio-4-TTS 系列）")]
    [InlineData(UpstreamProtocol.BailianTranscriptions, "百炼原生语音识别（Qwen3-ASR 系列）")]
    [InlineData(UpstreamProtocol.BailianAudio3Transcriptions, "百炼原生语音识别（Qwen-Audio-3.0-ASR 系列）")]
    [InlineData(UpstreamProtocol.BailianAudio4Transcriptions, "百炼原生语音识别（Qwen-Audio-4-ASR 系列）")]
    public void Bailian_audio_protocol_labels_name_supported_model_series(UpstreamProtocol protocol, string expectedLabel)
    {
        var descriptor = Assert.IsType<VendorModelProtocol>(VendorModelProtocols.Find(protocol));
        Assert.Equal(expectedLabel, descriptor.Label);
    }

    [Fact]
    public void Default_parameters_validate_per_protocol_and_reject_invalid_values()
    {
        var audio4Tts = new VendorProtocolDefaultParameters(
            Voice: " longanhuan_v4 ",
            Format: "wav",
            SampleRate: 24000,
            SpeechMode: "prosody",
            EnableSsml: true,
            Language: "ignored-for-tts");
        var serialized = VendorProtocolDefaultParameters.SerializeForProtocol(UpstreamProtocol.BailianAudio4Speech, audio4Tts);
        Assert.NotNull(serialized);
        Assert.DoesNotContain("ignored-for-tts", serialized, StringComparison.Ordinal);

        var parsed = VendorProtocolDefaultParameters.Read(serialized);
        Assert.NotNull(parsed);
        Assert.Equal("longanhuan_v4", parsed!.Voice);
        Assert.Equal(24000, parsed.SampleRate);
        Assert.Equal("prosody", parsed.SpeechMode);
        Assert.True(parsed.EnableSsml);
        Assert.Null(parsed.Language);

        Assert.False(VendorProtocolDefaultParameters.TryValidateForProtocol(
            UpstreamProtocol.BailianAudio3Speech,
            new VendorProtocolDefaultParameters(SampleRate: 24000),
            out _,
            out _));
        Assert.False(VendorProtocolDefaultParameters.TryValidateForProtocol(
            UpstreamProtocol.BailianAudio4Transcriptions,
            new VendorProtocolDefaultParameters(LanguageHints: ["a", "b", "c", "d", "e"]),
            out _,
            out _));
        Assert.False(VendorProtocolDefaultParameters.TryValidateForProtocol(
            UpstreamProtocol.BailianAudio4Transcriptions,
            new VendorProtocolDefaultParameters(LanguageHints: ["invalid_1"]),
            out _,
            out _));
        Assert.False(VendorProtocolDefaultParameters.TryReadRaw("""{"unknownField":1}""", out _));
        Assert.Null(VendorProtocolDefaultParameters.SerializeForProtocol(
            UpstreamProtocol.MiMoTranscriptions,
            new VendorProtocolDefaultParameters(Voice: "not-applicable")));
    }
}
