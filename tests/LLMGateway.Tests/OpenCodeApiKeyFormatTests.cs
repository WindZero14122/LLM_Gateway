using LLMGateway.Core;
using LLMGateway.Server.Testing;

namespace LLMGateway.Tests;

public sealed class OpenCodeApiKeyFormatTests
{
    [Fact]
    public async Task ModelTestsRejectPastedTextBeforeSendingAnOpenCodeRequest()
    {
        var provider = new Provider("zen", "OpenCode Zen", "http://127.0.0.1:1/v1", ProviderKind.OpenCodeZenApiKey);
        var model = new ProviderModel("model", provider.Id, "deepseek-v4.1-flash");
        var service = new ModelTestService(new TestConcurrencyGate(), new FixedCredentialResolver("not an API key"));

        var results = await service.RunAsync(provider, model,
            [TestCapabilityKeys.Text, TestCapabilityKeys.ToolCalling], CancellationToken.None);

        Assert.All(results.Values, result =>
        {
            Assert.Equal(TestStatus.Failed, result.Status);
            Assert.Contains("不是单个密钥", result.Detail);
        });
    }

    [Fact]
    public void SingleOpaqueTokenCanContainPunctuation()
    {
        Assert.True(OpenCodeApiKeyFormat.IsSingleToken("key-._~+/=123"));
        Assert.False(OpenCodeApiKeyFormat.IsSingleToken("key with spaces"));
    }

    private sealed class FixedCredentialResolver(string key) : IProviderCredentialResolver
    {
        public string GetProviderApiKey(string providerId) => key;
    }
}
