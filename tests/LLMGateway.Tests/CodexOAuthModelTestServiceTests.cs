using System.Net;
using System.Text;
using LLMGateway.Core;
using LLMGateway.Providers;
using LLMGateway.Server.OAuth;
using LLMGateway.Server.Testing;

namespace LLMGateway.Tests;

public sealed class CodexOAuthModelTestServiceTests
{
    [Fact]
    public async Task Basic_suite_uses_responses_payload_and_returns_results()
    {
        var executor = new FakeExecutor(payload =>
        {
            if (payload.Contains("\"reasoning\"", StringComparison.Ordinal))
            {
                return "{\"output\":[{\"type\":\"reasoning\",\"summary\":[]},{\"type\":\"message\",\"content\":[{\"type\":\"output_text\",\"text\":\"6\"}]}]}";
            }

            if (payload.Contains("\"tools\"", StringComparison.Ordinal))
            {
                return "{\"output\":[{\"type\":\"function_call\",\"name\":\"lookup_test_value\"}]}";
            }

            if (payload.Contains("\"stream\":true", StringComparison.Ordinal))
            {
                return "data: {\"type\":\"response.output_text.delta\",\"delta\":\"4\"}\n\ndata: [DONE]\n";
            }

            return "{\"output_text\":\"2\"}";
        });
        var service = new CodexOAuthModelTestService(executor, new TestConcurrencyGate());
        var provider = new Provider("oauth", "GPT OAuth", string.Empty, ProviderKind.CodexOAuth);
        var model = new ProviderModel("model", provider.Id, "gpt-test", useFastMode: true);

        var results = await service.RunAsync(
            provider,
            model,
            "account",
            [TestCapabilityKeys.Text, TestCapabilityKeys.Streaming, TestCapabilityKeys.Reasoning, TestCapabilityKeys.ToolCalling]);

        Assert.Equal(TestStatus.Passed, results[TestCapabilityKeys.Text].Status);
        Assert.Equal(TestStatus.Passed, results[TestCapabilityKeys.Streaming].Status);
        Assert.Equal(TestStatus.Passed, results[TestCapabilityKeys.Reasoning].Status);
        Assert.Equal(TestStatus.Passed, results[TestCapabilityKeys.ToolCalling].Status);
        Assert.All(executor.Payloads, payload => Assert.Contains("\"model\":\"gpt-test\"", payload, StringComparison.Ordinal));
        Assert.All(executor.Payloads, payload => Assert.Contains("\"type\":\"input_text\"", payload, StringComparison.Ordinal));
        Assert.All(executor.Payloads, payload => Assert.Contains("\"store\":false", payload, StringComparison.Ordinal));
        Assert.All(executor.Payloads, payload => Assert.Contains("\"stream\":true", payload, StringComparison.Ordinal));
        Assert.All(executor.Payloads, payload => Assert.Contains("\"service_tier\":\"priority\"", payload, StringComparison.Ordinal));
        Assert.All(executor.Payloads, payload => Assert.DoesNotContain("max_output_tokens", payload, StringComparison.Ordinal));
        Assert.Contains(executor.Payloads, payload => payload.Contains("\"input\"", StringComparison.Ordinal));
        Assert.DoesNotContain(executor.Payloads, payload => payload.Contains("\"messages\"", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Advanced_probe_returns_inconclusive_without_calling_upstream()
    {
        var executor = new FakeExecutor(_ => "{}");
        var service = new CodexOAuthModelTestService(executor, new TestConcurrencyGate());
        var provider = new Provider("oauth", "GPT OAuth", string.Empty, ProviderKind.CodexOAuth);
        var model = new ProviderModel("model", provider.Id, "gpt-test");

        var results = await service.RunAsync(provider, model, "account", [TestCapabilityKeys.Vision]);

        Assert.Equal(TestStatus.Inconclusive, results[TestCapabilityKeys.Vision].Status);
        Assert.Empty(executor.Payloads);
    }

    [Fact]
    public async Task Rejects_unknown_keys_and_models_from_other_providers()
    {
        var service = new CodexOAuthModelTestService(new FakeExecutor(_ => "{}"), new TestConcurrencyGate());
        var provider = new Provider("oauth", "GPT OAuth", string.Empty, ProviderKind.CodexOAuth);
        var model = new ProviderModel("model", provider.Id, "gpt-test");
        var otherProviderModel = new ProviderModel("model", "other", "gpt-test");

        await Assert.ThrowsAsync<ArgumentException>(() => service.RunAsync(provider, model, "account", ["Unknown"]));
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.RunAsync(provider, otherProviderModel, "account", [TestCapabilityKeys.Text]));
    }

    private sealed class FakeExecutor(Func<string, string> responseFactory) : ICodexResponsesExecutor
    {
        public List<string> Payloads { get; } = [];

        public Task<UpstreamResponse> ExecuteAsync(
            Provider provider,
            string accountId,
            string rawJson,
            bool streaming,
            CancellationToken cancellationToken = default)
        {
            Payloads.Add(rawJson);
            var message = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(responseFactory(rawJson), Encoding.UTF8, "application/json")
            };
            return Task.FromResult(new UpstreamResponse(message));
        }
    }
}
