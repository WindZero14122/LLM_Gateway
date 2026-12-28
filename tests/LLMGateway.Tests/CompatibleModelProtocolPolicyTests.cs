using LLMGateway.Core;

namespace LLMGateway.Tests;

public sealed class CompatibleModelProtocolPolicyTests
{
    [Theory]
    [InlineData(ModelType.ImageGeneration, UpstreamProtocol.OpenAiImages, "/v1/images/generations")]
    [InlineData(ModelType.VideoGeneration, UpstreamProtocol.OpenAiVideos, "/v1/videos")]
    [InlineData(ModelType.SpeechSynthesis, UpstreamProtocol.OpenAiSpeech, "/v1/audio/speech")]
    [InlineData(ModelType.SpeechRecognition, UpstreamProtocol.OpenAiTranscriptions, "/v1/audio/transcriptions")]
    [InlineData(ModelType.Embedding, UpstreamProtocol.OpenAiEmbeddings, "/v1/embeddings")]
    [InlineData(ModelType.Rerank, UpstreamProtocol.CompatibleRerank, "/v1/rerank")]
    public void Model_editor_and_upstream_resolver_agree_on_dedicated_protocol(ModelType type, UpstreamProtocol protocol, string path)
    {
        const string origin = "https://ordinary.example/api";
        var context = new ModelEditorProtocolContext(ProviderKind.OpenAiCompatibleApiKey,
            UpstreamProtocol.Responses, origin + "/v1/", UpstreamModelId: "fixture");

        Assert.Equal(protocol, ModelEditorProtocolLabels.SpecialProtocolChoice(type, context));
        Assert.Equal(path, ModelEditorProtocolLabels.SpecialRequestPath(type, context));
        Assert.DoesNotContain(ModelEditorProtocolLabels.NoCallingProtocol, ModelEditorProtocolLabels.ModelTypeLabel(type, context, protocol));
        Assert.Equal(protocol, CompatibleModelProtocolPolicy.ProtocolFor(type));
        Assert.True(CompatibleModelProtocolPolicy.TryResolve(type, context.BaseUrl, out var endpoint));
        Assert.Equal(origin + path, endpoint!.AbsoluteUri);
        Assert.True(CompatibleModelProtocolPolicy.TryResolve(type, origin + path, out var full));
        Assert.Equal(endpoint, full);
        Assert.Equal(protocol, ModelEditorProtocolLabels.SpecialProtocolChoice(type, context with { ProviderKind = ProviderKind.CodexOAuth }));
        Assert.Equal(protocol, ModelEditorProtocolLabels.SpecialProtocolChoice(type, context with { ProviderProtocol = UpstreamProtocol.AnthropicMessages }));
    }

    [Theory]
    [InlineData("http://ordinary.example/v1")]
    [InlineData("https://user@ordinary.example/v1")]
    [InlineData("https://ordinary.example/v1?key=fixture")]
    [InlineData("https://ordinary.example/v1#fragment")]
    public void Images_reject_wrong_or_unbound_endpoints(string url)
        => Assert.False(CompatibleModelProtocolPolicy.TryResolve(ModelType.ImageGeneration, url, out _));

    [Theory]
    [InlineData("https://relay.example:9443/custom", "https://relay.example:9443/custom/v1/images/generations")]
    [InlineData("https://relay.example/custom/v1/audio/speech", "https://relay.example/custom/v1/images/generations")]
    [InlineData("http://127.0.0.1:8080", "http://127.0.0.1:8080/v1/images/generations")]
    public void Explicit_protocol_uses_any_safe_origin_and_preserves_proxy_prefix(string url, string expected)
    {
        Assert.True(CompatibleModelProtocolPolicy.TryResolve(ModelType.ImageGeneration, url, out var endpoint));
        Assert.Equal(expected, endpoint!.AbsoluteUri);
    }
}
