using LLMGateway.Core;
using LLMGateway.Server.Testing;
using System.Text.Json;

namespace LLMGateway.Tests;

public sealed class OpenCodeModelTestErrorTests
{
    private static readonly Provider Go = new("go", "OpenCode Go", "https://example.test/v1", ProviderKind.OpenCodeGoApiKey);
    private static readonly Provider Zen = new("zen", "OpenCode Zen", "https://example.test/v1", ProviderKind.OpenCodeZenApiKey);
    private static readonly Provider Other = new("other", "Other", "https://example.test/v1", ProviderKind.OpenAiCompatibleApiKey);

    [Theory]
    [InlineData(403, "type", "FreeTierError")]
    [InlineData(403, "code", "FreeTierError")]
    [InlineData(429, "type", "FreeTierError")]
    [InlineData(429, "code", "FreeTierError")]
    public void FreeTierError_IsNotMisreportedAsInvalidApiKey(int statusCode, string identifierName, string identifier)
    {
        var body = JsonSerializer.Serialize(new Dictionary<string, object>
        {
            [identifierName] = identifier,
            ["message"] = "private upstream details"
        });

        var detail = ModelTestService.OpenCodeAuthenticationFailure(Go, statusCode, body);

        Assert.Contains("免费层", detail, StringComparison.Ordinal);
        Assert.DoesNotContain("拒绝了 API Key", detail, StringComparison.Ordinal);
        Assert.DoesNotContain("private upstream details", detail, StringComparison.Ordinal);
    }

    [Fact]
    public void FreeUsageLimitError_PreservesRateLimitClassification()
    {
        var result = ModelTestService.RateLimitedTest(Go, TestCapabilityKeys.Text,
            """{"type":"FreeUsageLimitError","message":"private account details"}""", 10);

        Assert.Equal(TestStatus.Inconclusive, result.Status);
        Assert.Contains("OpenCode 免费模型用量或请求配额", result.Detail, StringComparison.Ordinal);
        Assert.DoesNotContain("private account details", result.Detail, StringComparison.Ordinal);
        Assert.Contains("\"httpStatus\":429", result.MetricJson, StringComparison.Ordinal);
    }

    [Fact]
    public void RateLimitTest_DoesNotAttributeOtherProvidersFreeUsageErrorsToOpenCode()
    {
        var result = ModelTestService.RateLimitedTest(Other, TestCapabilityKeys.Text,
            """{"type":"FreeUsageLimitError"}""", 10);

        Assert.Equal(TestStatus.Inconclusive, result.Status);
        Assert.DoesNotContain("OpenCode", result.Detail, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(ProviderKind.OpenCodeGoApiKey)]
    [InlineData(ProviderKind.OpenCodeZenApiKey)]
    public void UpgradeRequired_HasCompatibilityGuidance(ProviderKind kind)
    {
        var provider = new Provider("provider", "OpenCode", "https://example.test/v1", kind);
        var detail = ModelTestService.OpenCodeAuthenticationFailure(provider, 426, "{}");

        Assert.Contains("兼容性检查", detail, StringComparison.Ordinal);
        Assert.DoesNotContain("API Key", detail, StringComparison.Ordinal);
    }

    [Fact]
    public void UnrecognizedOpenCodeAuthenticationFailure_KeepsApiKeyGuidance()
    {
        var detail = ModelTestService.OpenCodeAuthenticationFailure(Go, 401, "{}");

        Assert.Contains("拒绝了 API Key", detail, StringComparison.Ordinal);
    }

    [Fact]
    public void NonOpenCodeProvidersKeepGenericErrorHandling()
    {
        Assert.Null(ModelTestService.OpenCodeAuthenticationFailure(Other, 403,
            """{"error":{"type":"FreeTierError"}}"""));
    }
}
