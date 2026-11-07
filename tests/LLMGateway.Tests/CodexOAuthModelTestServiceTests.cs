using System.Net;
using System.Text;
using System.Text.Json;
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
        Assert.Contains("\"model\":\"gpt-test\"", results[TestCapabilityKeys.Text].RawRequest, StringComparison.Ordinal);
        Assert.Contains("output_text", results[TestCapabilityKeys.Text].RawResponse, StringComparison.Ordinal);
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
    public async Task Vision_probe_uses_responses_input_image_and_preserves_oauth_account_scope()
    {
        var executor = new FakeExecutor(_ => "{\"output_text\":\"BLUE_CIRCLE_RED_TRIANGLE\"}");
        var service = new CodexOAuthModelTestService(executor, new TestConcurrencyGate());
        var provider = new Provider("oauth", "GPT OAuth", string.Empty, ProviderKind.CodexOAuth);
        var model = new ProviderModel("model", provider.Id, "gpt-test", useFastMode: true);

        var results = await service.RunAsync(provider, model, "account-123", [TestCapabilityKeys.Vision]);

        Assert.Equal(TestStatus.Passed, results[TestCapabilityKeys.Vision].Status);
        Assert.Single(executor.Payloads);
        Assert.Equal(["account-123"], executor.AccountIds);
        Assert.Equal([true], executor.StreamingFlags);

        using var payload = JsonDocument.Parse(executor.Payloads[0]);
        var root = payload.RootElement;
        Assert.Equal("gpt-test", root.GetProperty("model").GetString());
        Assert.False(root.GetProperty("store").GetBoolean());
        Assert.True(root.GetProperty("stream").GetBoolean());
        Assert.Equal("priority", root.GetProperty("service_tier").GetString());
        var content = root.GetProperty("input")[0].GetProperty("content");
        Assert.Equal("input_text", content[0].GetProperty("type").GetString());
        Assert.Contains("不要根据文字猜测", content[0].GetProperty("text").GetString(), StringComparison.Ordinal);
        Assert.Equal("input_image", content[1].GetProperty("type").GetString());
        var imageUrl = content[1].GetProperty("image_url").GetString();
        Assert.StartsWith("data:image/png;base64,", imageUrl, StringComparison.Ordinal);
        Assert.Equal("data:image/png;base64," + VisionTestImage.BlueCircleRedTriangle(), imageUrl);
        Assert.Equal("text", root.GetProperty("text").GetProperty("format").GetProperty("type").GetString());
        Assert.DoesNotContain("messages", root.EnumerateObject().Select(static property => property.Name));
    }

    [Theory]
    [InlineData("\"BLUE_CIRCLE_RED_TRIANGLE\"", TestStatus.Passed)]
    [InlineData("\"蓝色圆形，红色三角形\"", TestStatus.Passed)]
    [InlineData("\"blue circle and red triangle\"", TestStatus.Passed)]
    [InlineData("\"IMAGE_UNREADABLE\"", TestStatus.Inconclusive)]
    [InlineData("\"无法读取图片\"", TestStatus.Inconclusive)]
    [InlineData("\"I cannot read the image.\"", TestStatus.Inconclusive)]
    [InlineData("\"The image contains a yellow square.\"", TestStatus.Inconclusive)]
    [InlineData("\"I see a blue circle and green triangle.\"", TestStatus.Inconclusive)]
    [InlineData("\"I see a blue triangle and red circle.\"", TestStatus.Inconclusive)]
    [InlineData("\"I cannot determine the colors.\"", TestStatus.Inconclusive)]
    [InlineData("\"\"", TestStatus.Inconclusive)]
    public async Task Vision_probe_classifies_recognized_unreadable_and_indeterminate_answers(
        string answerJson,
        TestStatus expectedStatus)
    {
        var executor = new FakeExecutor(_ => "{\"output\":[{\"type\":\"message\",\"content\":[{\"type\":\"output_text\",\"text\":" + answerJson + "}]}]}");
        var service = new CodexOAuthModelTestService(executor, new TestConcurrencyGate());
        var provider = new Provider("oauth", "GPT OAuth", string.Empty, ProviderKind.CodexOAuth);
        var model = new ProviderModel("model", provider.Id, "gpt-test");

        var results = await service.RunAsync(provider, model, "account", [TestCapabilityKeys.Vision]);

        Assert.Equal(expectedStatus, results[TestCapabilityKeys.Vision].Status);
        Assert.Single(executor.Payloads);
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
        public List<string> AccountIds { get; } = [];
        public List<bool> StreamingFlags { get; } = [];

        public Task<UpstreamResponse> ExecuteAsync(
            Provider provider,
            string accountId,
            string rawJson,
            bool streaming,
            CancellationToken cancellationToken = default)
        {
            Payloads.Add(rawJson);
            AccountIds.Add(accountId);
            StreamingFlags.Add(streaming);
            var message = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(responseFactory(rawJson), Encoding.UTF8, "application/json")
            };
            return Task.FromResult(new UpstreamResponse(message));
        }
    }
}
