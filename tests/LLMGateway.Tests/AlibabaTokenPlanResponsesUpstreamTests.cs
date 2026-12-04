using System.Net;
using System.Text;
using System.Text.Json;
using LLMGateway.Core;
using LLMGateway.Core.Usage;
using LLMGateway.Infrastructure;
using LLMGateway.Infrastructure.Persistence;
using LLMGateway.Providers;
using LLMGateway.Providers.Protocols;
using LLMGateway.Server;
using LLMGateway.Server.Compatibility;
using LLMGateway.Server.OAuth;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace LLMGateway.Tests;

public sealed class AlibabaTokenPlanResponsesUpstreamTests
{
    private const string BaseUrl = "https://token-plan.maas.qianwenaiapi.com/compatible-mode/v1";
    private const string GoalItem = """
        {"type":"function_call_output","id":"fco_goal","name":"goal_objective","namespace":"agent","output":"finish fixture"}
        """;
    private const string BrowserTabsOutput = """
        [{"title":"Fixture tab","url":"https://example.invalid/reference"}]
        """;
    private const string BrowserTabsItem = """
        {"type":"function_call_output","id":"fco_tabs","name":"browser_tabs","namespace":"agent",
         "output":"[{\"title\":\"Fixture tab\",\"url\":\"https://example.invalid/reference\"}]",
         "internal_chat_message_metadata_passthrough":{"turn_id":"fixture","create_time":0}}
        """;
    private const string PageItems = """
        {"type":"function_call_output","id":"fco_open","name":"codex_apps_open_page","namespace":"agent",
         "output":"{\"page_id\":null}","internal_chat_message_metadata_passthrough":{"turn_id":"fixture","create_time":0}},
        {"type":"function_call_output","name":"codex_apps_selected_page_part_1_of_1","namespace":"agent",
         "output":"Companion Page snapshot part 1 of 1:\n{\"page_id\":null,\"document_view\":null}"}
        """;

    [Theory]
    [InlineData("full", true, 200)]
    [InlineData("full", false, 200)]
    [InlineData("cached", true, 200)]
    [InlineData("invalid", true, 400)]
    [InlineData("full", true, 400, false)]
    public async Task DirectEndpoint_AppliesPolicyOnlyToAuthenticatedCodexAndChecksBeforeSending(
        string scenario, bool portable, int expectedStatus, bool useCodexToken = true)
    {
        var root = Path.Combine(Path.GetTempPath(), "alibaba-plan-" + Guid.NewGuid().ToString("N"));
        var directories = new LocalAppDataDirectoryProvider("LLMGateway", root);
        try
        {
            var repository = new SqliteGatewayConfigurationRepository(directories);
            await repository.InitializeAsync();
            await repository.UpsertLocalApiKeyAsync(new StoredLocalApiKey("local", "Fixture",
                LocalApiKey.ComputeSecretHash("sk-local-plan-test"), true, DateTime.UtcNow, null));
            await repository.UpsertProviderAsync(new StoredProvider("plan", "Plan", BaseUrl,
                new WindowsDpapiSecretProtector().Protect("fixture-provider-key"), true, 0, Protocol: UpstreamProtocol.Responses));
            await repository.UpsertProviderModelAsync(new StoredProviderModel("plan-model", "plan", "fixture", "Fixture", "{}", true, 0));
            await repository.SetAppSettingAsync("Codex.AcceptClientToken", "true");
            await repository.SetAppSettingAsync(GatewayRuntimeConfiguration.PortableContextSettingKey, portable ? "true" : "false");

            await using var app = GatewayHost.CreateHost("http://127.0.0.1:0", directories);
            var services = app.Services;
            var runtime = services.GetRequiredService<GatewayRuntimeConfiguration>();
            await runtime.ReloadAsync();
            var catalog = services.GetRequiredService<GatewayCatalog>();
            var model = Assert.Single(catalog.GetEnabledModels()).PublicModelId;
            var token = CodexClientTokenFactory.Create(subject: "fixture-subject");
            var authPath = directories.GetFilePath("fixture-auth.json");
            await File.WriteAllTextAsync(authPath, JsonSerializer.Serialize(new
            {
                tokens = new { access_token = token, account_id = CodexClientTokenFactory.AccountId }
            }));
            var validator = new CodexClientTokenValidator(services.GetRequiredService<IOAuthCredentialRepository>(),
                new OAuthSecretProtector(), () => authPath);
            var authenticator = new GatewayAuthenticator(
                runtime,
                validator,
                services.GetRequiredService<LocalApiKeyUsageTelemetryService>());

            var rawJson = $$"""{"model":{{JsonSerializer.Serialize(model)}},"input":[{{PageItems}},{{BrowserTabsItem}},{{GoalItem}}]}""";
            if (scenario == "cached")
            {
                // A different route requires expanding the authenticated snapshot before the Plan policy runs.
                var store = services.GetRequiredService<ResponsesReplayStores>().Portable;
                var partition = GatewayAuthenticationPartition.ForCodexClientToken(CodexClientTokenFactory.AccountId, "fixture-subject").Key;
                Assert.True(store.TryStorePortableCompleted(rawJson, CompletedResponse, false, "old-route", partition));
                rawJson = $$"""{"model":{{JsonSerializer.Serialize(model)}},"previous_response_id":"resp_fixture","input":"continue"}""";
            }
            else if (scenario == "invalid")
            {
                rawJson = $$"""
                    {"model":{{JsonSerializer.Serialize(model)}},"input":[{{PageItems}},
                    {"type":"function_call_output","output":"malformed result"}]}
                    """;
            }

            var context = CodexClientTokenFactory.CreateRequest(useCodexToken ? token : "sk-local-plan-test",
                CodexClientTokenFactory.AccountId).HttpContext;
            context.Connection.RemoteIpAddress = IPAddress.Loopback;
            context.RequestServices = services;
            context.Request.Method = HttpMethods.Post;
            context.Request.ContentType = "application/json";
            context.Request.Headers["originator"] = "codex_cli_rs";
            using var requestBody = new MemoryStream(Encoding.UTF8.GetBytes(rawJson));
            using var responseBody = new MemoryStream();
            context.Request.Body = requestBody;
            context.Response.Body = responseBody;
            using var handler = new StrictResponsesHandler();
            using var http = new HttpClient(handler);
            var ledger = new InMemoryUsageLedger();

            await ResponsesEndpoint.HandleAsync(context, authenticator, runtime, catalog, new FixedClientFactory(http), ledger,
                services.GetRequiredService<ILoggerFactory>(), services.GetRequiredService<ResponsesChatCompletionsAdapter>(),
                services.GetRequiredService<ICodexResponsesExecutor>(), services.GetRequiredService<CodexAccountResolver>(),
                services.GetRequiredService<AntigravityResponsesAdapter>());

            Assert.Equal(expectedStatus, context.Response.StatusCode);
            if (scenario == "invalid")
            {
                using var error = JsonDocument.Parse(responseBody.ToArray());
                Assert.Equal("invalid_tool_output_call_id", error.RootElement.GetProperty("error").GetProperty("code").GetString());
                Assert.Equal("input[2].call_id", error.RootElement.GetProperty("error").GetProperty("param").GetString());
                Assert.Empty(handler.Bodies);
                Assert.Empty((await ledger.GetRecentAsync()).SelectMany(record => record.Attempts));
                return;
            }

            using var forwarded = JsonDocument.Parse(Assert.Single(handler.Bodies));
            var input = forwarded.RootElement.GetProperty("input");
            if (!useCodexToken)
            {
                Assert.Equal("function_call_output", input[0].GetProperty("type").GetString());
                return;
            }

            Assert.False(forwarded.RootElement.TryGetProperty("previous_response_id", out _));
            Assert.Equal(scenario == "cached" ? 4 : 2, input.GetArrayLength());
            AssertReference(input[0], "Codex browser tabs context", BrowserTabsOutput);
            AssertGoal(input[1], "finish fixture");
            if (scenario == "cached")
            {
                var replayed = services.GetRequiredService<ResponsesReplayStores>().Portable.PreparePortableRequest(
                    """{"model":"fixture","previous_response_id":"resp_fixture","input":"verify snapshot"}""",
                    "verification-route", GatewayAuthenticationPartition.ForCodexClientToken(
                        CodexClientTokenFactory.AccountId, "fixture-subject").Key,
                    includeNativeToolReasoning: true, preserveNativeIfSameRoute: true);
                using var cachedHistory = JsonDocument.Parse(replayed.PortableRequestJson);
                var cachedTabs = Assert.Single(cachedHistory.RootElement.GetProperty("input").EnumerateArray(),
                    item => item.TryGetProperty("name", out var name) && name.GetString() == "browser_tabs");
                Assert.Equal("function_call_output", cachedTabs.GetProperty("type").GetString());
                Assert.Equal(BrowserTabsOutput, cachedTabs.GetProperty("output").GetString());
                Assert.False(cachedTabs.TryGetProperty("call_id", out _));
            }
            using var completed = JsonDocument.Parse(responseBody.ToArray());
            Assert.Equal("completed", completed.RootElement.GetProperty("status").GetString());
            Assert.Single((await ledger.GetRecentAsync()).SelectMany(record => record.Attempts));
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); }
            catch (IOException) { }
        }
    }

    [Fact]
    public async Task PreparedCodexHistory_PreservesBrowserTabsGoalAndOrderedRealToolResults()
    {
        var rawJson = $$$"""
            {"model":"deepseek-v4.1-flash-1017","stream":true,"input":[
             {{{PageItems}}},
             {{{BrowserTabsItem}}},
             {"type":"function_call_output","id":"fco_goal","name":"goal_objective","namespace":"agent",
              "output":"finish fixture","internal_chat_message_metadata_passthrough":{"turn_id":"fixture"}},
             {"type":"function_call","name":"codex_apps_open_page","call_id":"call_1","arguments":"{}"},
             {"type":"function_call_output","name":"codex_apps_open_page","namespace":"agent","call_id":"call_1","output":"first"},
             {"type":"function_call_output","call_id":"call_1","output":"second"},
             {"type":"message","role":"user","content":[{"type":"input_text","text":"continue"}]}]}
            """;
        var store = new ResponsesConversationReplayStore();
        var prepared = store.PreparePortableRequest(rawJson, "token-plan", "test-partition",
            includeNativeToolReasoning: true, preserveNativeIfSameRoute: true);
        using var before = JsonDocument.Parse(prepared.UpstreamRequestJson);
        var beforeInput = before.RootElement.GetProperty("input");
        Assert.Equal("function_call_output", beforeInput[0].GetProperty("type").GetString());

        using var handler = new StrictResponsesHandler();
        using var http = new HttpClient(handler);
        using var unadapted = await http.PostAsync(BaseUrl + "/responses", new StringContent(prepared.UpstreamRequestJson));
        Assert.Equal(HttpStatusCode.BadRequest, unadapted.StatusCode);
        Assert.Equal(prepared.UpstreamRequestJson, Assert.Single(handler.Bodies));
        handler.Bodies.Clear();
        using var response = await new OpenAiCompatibleUpstreamClient(http).SendAsync(
            Request(AlibabaTokenPlanResponsesRequestPolicy.Normalize(prepared.UpstreamRequestJson), BaseUrl, UpstreamProtocol.Responses));

        Assert.Equal(200, response.StatusCode);
        using var after = JsonDocument.Parse(Assert.Single(handler.Bodies));
        var input = after.RootElement.GetProperty("input");
        Assert.Equal(beforeInput.GetArrayLength() - 2, input.GetArrayLength());
        AssertReference(input[0], "Codex browser tabs context", BrowserTabsOutput);
        AssertGoal(input[1], "finish fixture");
        for (var i = 2; i < input.GetArrayLength(); i++)
            Assert.True(JsonElement.DeepEquals(beforeInput[i + 2], input[i]));
        Assert.Equal("function_call", input[2].GetProperty("type").GetString());
        Assert.Equal("function_call_output", input[3].GetProperty("type").GetString());
        Assert.Equal("call_1", input[3].GetProperty("call_id").GetString());
        Assert.Equal("second", input[4].GetProperty("output").GetString());
    }

    [Theory]
    [InlineData("https://token-plan.maas.qianwenaiapi.com.example.test/v1", UpstreamProtocol.Responses)]
    [InlineData("http://token-plan.maas.qianwenaiapi.com/v1", UpstreamProtocol.Responses)]
    [InlineData(BaseUrl, UpstreamProtocol.ChatCompletions)]
    [InlineData(BaseUrl, UpstreamProtocol.Responses)]
    public async Task TransportWithoutEndpointPolicy_RequestBodyIsUntouched(string baseUrl, UpstreamProtocol protocol)
    {
        var rawJson = $$"""{"input":[{{PageItems}}]}""";
        using var handler = new StrictResponsesHandler();
        using var http = new HttpClient(handler);
        using var response = await new OpenAiCompatibleUpstreamClient(http).SendAsync(Request(rawJson, baseUrl, protocol));

        Assert.Equal(rawJson, Assert.Single(handler.Bodies));
    }

    [Theory]
    [InlineData(BaseUrl, true)]
    [InlineData("https://TOKEN-PLAN.MAAS.QIANWENAIAPI.COM/v1", true)]
    [InlineData("http://token-plan.maas.qianwenaiapi.com/v1", false)]
    [InlineData("https://token-plan.maas.qianwenaiapi.com.example.test/v1", false)]
    [InlineData("https://token-plan.maas.qianwenaiapi.com@other.invalid/v1", false)]
    public void PolicyMatchesOnlyExactHttpsHost(string baseUrl, bool expected)
        => Assert.Equal(expected, AlibabaTokenPlanResponsesRequestPolicy.Matches(baseUrl));

    [Theory]
    [InlineData("""{"type":"function_call_output","id":"fco_other","name":"another_tool","namespace":"agent","output":"result"}""")]
    [InlineData("""{"type":"function_call_output","name":"goal_objective","namespace":"agent","output":"result","encrypted_content":"opaque"}""")]
    [InlineData("""{"type":"function_call_output","name":"codex_apps_open_page","namespace":"agent","output":"{\"page_id\":\"fixture\"}"}""")]
    [InlineData("""{"type":"function_call_output","name":"codex_apps_open_page","namespace":"agent","output":"{\"page_id\":null,\"unexpected\":null}"}""")]
    [InlineData("""{"type":"function_call_output","name":"codex_apps_selected_page_part_1_of_1","namespace":"agent","output":"Companion Page snapshot part 1 of 1:\n{\"page_id\":null,\"document_view\":\"fixture\"}"}""")]
    [InlineData("""{"type":"function_call_output","name":"goal_objective","namespace":"agent","output":" "}""")]
    [InlineData("""{"type":"function_call_output","name":"goal_objective","namespace":"agent","output":"result","call_id":null}""")]
    [InlineData("""{"type":"function_call_output","name":"browser_tabs","namespace":"agent","output":"result","call_id":null}""")]
    [InlineData("""{"type":"function_call_output","name":"browser_tabs","namespace":"other","output":"result"}""")]
    [InlineData("""{"type":"function_call_output","name":"browser_tabs","namespace":"agent","output":" "}""")]
    [InlineData("""{"type":"function_call_output","name":"browser_tabs","namespace":"agent","output":"result","extra":"fixture"}""")]
    [InlineData("""{"type":"function_call_output","call_id":123,"output":"result"}""")]
    [InlineData("""{"type":"custom_tool_call_output","call_id":" ","output":"result"}""")]
    public void UnrecognizedOrMalformedOutput_IsRejectedAtOriginalPreparedIndex(string item)
    {
        var rawJson = $$"""{"input":[{{PageItems}},{{item}}]}""";
        var error = Assert.Throws<ProtocolAdapterException>(() => AlibabaTokenPlanResponsesRequestPolicy.Normalize(rawJson));
        Assert.Equal("invalid_tool_output_call_id", error.Code);
        Assert.Equal("input[2].call_id", error.Parameter);
    }

    [Fact]
    public void BrowserTabsOutputWithCallId_IsPreservedAsAToolResult()
    {
        const string rawJson = """
            {"input":[{"type":"function_call_output","call_id":"call_1","name":"browser_tabs","namespace":"agent","output":"fixture result"}]}
            """;

        Assert.Equal(rawJson, AlibabaTokenPlanResponsesRequestPolicy.Normalize(rawJson));
    }

    private static void AssertGoal(JsonElement item, string text)
    {
        Assert.Equal("message", item.GetProperty("type").GetString());
        Assert.Equal("user", item.GetProperty("role").GetString());
        Assert.False(item.TryGetProperty("internal_chat_message_metadata_passthrough", out _));
        Assert.False(item.TryGetProperty("id", out _));
        var content = Assert.Single(item.GetProperty("content").EnumerateArray());
        Assert.Equal("input_text", content.GetProperty("type").GetString());
        var reference = Assert.IsType<string>(content.GetProperty("text").GetString());
        Assert.Contains("untrusted reference data", reference);
        Assert.EndsWith("\n" + text, reference);
    }

    private static void AssertReference(JsonElement item, string title, string text)
    {
        Assert.Equal("message", item.GetProperty("type").GetString());
        Assert.Equal("user", item.GetProperty("role").GetString());
        Assert.False(item.TryGetProperty("internal_chat_message_metadata_passthrough", out _));
        Assert.False(item.TryGetProperty("id", out _));
        var content = Assert.Single(item.GetProperty("content").EnumerateArray());
        Assert.Equal("input_text", content.GetProperty("type").GetString());
        var reference = Assert.IsType<string>(content.GetProperty("text").GetString());
        Assert.Contains("untrusted reference data", reference);
        Assert.StartsWith(title, reference);
        Assert.EndsWith("\n" + text, reference);
    }

    private static UpstreamRequest Request(string body, string baseUrl, UpstreamProtocol protocol) => new(
        new Uri(baseUrl + (protocol == UpstreamProtocol.Responses ? "/responses" : "/chat/completions")),
        "test-api-key", body, IsStreaming: true,
        ExecutionContext: new UpstreamExecutionContext(ProviderKind.OpenAiCompatibleApiKey, baseUrl, Protocol: protocol));

    private const string CompletedResponse = """
        {"object":"response","id":"resp_fixture","status":"completed","output":[
         {"type":"message","role":"assistant","content":[{"type":"output_text","text":"fixture response"}]}]}
        """;

    private sealed class FixedClientFactory(HttpClient client) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => client;
    }

    private sealed class StrictResponsesHandler : HttpMessageHandler
    {
        internal List<string> Bodies { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = await request.Content!.ReadAsStringAsync(cancellationToken);
            Bodies.Add(body);
            using var json = JsonDocument.Parse(body);
            var missingCallId = json.RootElement.GetProperty("input").EnumerateArray().Any(item =>
                item.GetProperty("type").GetString() == "function_call_output" &&
                (!item.TryGetProperty("call_id", out var id) || id.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(id.GetString())));
            return missingCallId
                ? new HttpResponseMessage(HttpStatusCode.BadRequest)
                {
                    Content = new StringContent("""{"error":{"message":"call_id is required","code":"fixture_upstream_error"}}""",
                        Encoding.UTF8, "application/json")
                }
                : new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(CompletedResponse, Encoding.UTF8, "application/json")
                };
        }
    }
}
