using LLMGateway.Core;
using LLMGateway.Infrastructure.Persistence;

namespace LLMGateway.Tests;

public sealed class ModelTestPayloadPersistenceTests
{
    [Fact]
    public void SerializeTestResults_does_not_persist_raw_request_or_response_bodies()
    {
        var results = new Dictionary<string, ModelTestResult>(StringComparer.Ordinal)
        {
            [TestCapabilityKeys.Text] = new(
                TestCapabilityKeys.Text,
                TestStatus.Passed,
                "文本生成正常。",
                TestSource.AutoTest,
                DateTimeOffset.UtcNow,
                MetricJson: "{\"answerLength\":2}",
                RawRequest: "private request body",
                RawResponse: "private response body")
        };

        var json = GatewayConfigurationJson.SerializeTestResults(results);

        Assert.NotNull(json);
        Assert.DoesNotContain("rawRequest", json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("rawResponse", json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("private request body", json, StringComparison.Ordinal);
        Assert.DoesNotContain("private response body", json, StringComparison.Ordinal);

        var restored = GatewayConfigurationJson.DeserializeTestResults(json);
        Assert.Equal("文本生成正常。", restored[TestCapabilityKeys.Text].Detail);
        Assert.Null(restored[TestCapabilityKeys.Text].RawRequest);
        Assert.Null(restored[TestCapabilityKeys.Text].RawResponse);
    }
}
