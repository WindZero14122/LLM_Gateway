using LLMGateway.Core;

namespace LLMGateway.Tests;

public sealed class CustomModelProtocolPolicyTests
{
    [Theory]
    [InlineData(ModelType.TextGeneration, UpstreamProtocol.GoogleGemini)]
    [InlineData(ModelType.ImageGeneration, UpstreamProtocol.BailianImages)]
    [InlineData(ModelType.VideoGeneration, UpstreamProtocol.BailianVideos)]
    [InlineData(ModelType.SpeechSynthesis, UpstreamProtocol.MiMoSpeech)]
    [InlineData(ModelType.SpeechRecognition, UpstreamProtocol.MiMoTranscriptions)]
    [InlineData(ModelType.Embedding, UpstreamProtocol.BailianMultimodalEmbedding)]
    [InlineData(ModelType.Rerank, UpstreamProtocol.CompatibleRerank)]
    [InlineData(ModelType.Decision, UpstreamProtocol.CompatibleSystemOne)]
    public void CustomChoicesDoNotDependOnTheOriginalProvider(ModelType type, UpstreamProtocol protocol)
    {
        const string address = "https://relay.example:8443/tenant";
        Assert.True(CustomModelProtocolPolicy.TryValidate(type, protocol, address, out var endpoint));
        Assert.Equal(address, endpoint!.AbsoluteUri);
    }

    [Theory]
    [InlineData("http://remote.example/v1")]
    [InlineData("https://user:pass@relay.example/v1")]
    [InlineData("https://relay.example/v1?token=embedded")]
    [InlineData("https://relay.example/v1#fragment")]
    [InlineData("file:///config")]
    public void RejectsInsecureOrAmbiguousEndpoints(string address)
    {
        Assert.False(CustomModelProtocolPolicy.TryValidate(ModelType.Embedding, UpstreamProtocol.OpenAiEmbeddings, address, out var endpoint));
        Assert.Null(endpoint);
    }

    [Fact]
    public void AllowsLoopbackButRejectsMismatchedProtocol()
    {
        const string address = "http://127.0.0.1:1234/v1";
        Assert.True(CustomModelProtocolPolicy.TryValidate(ModelType.Embedding, UpstreamProtocol.OpenAiEmbeddings, address, out _));
        Assert.False(CustomModelProtocolPolicy.TryValidate(ModelType.Embedding, UpstreamProtocol.MiMoSpeech, address, out _));
    }
}
