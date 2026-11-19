using System.Net;
using System.Text.Json;
using LLMGateway.Core;
using LLMGateway.Providers;
using LLMGateway.Server;

namespace LLMGateway.Tests;

public sealed class AlibabaTokenPlanResponsesUpstreamTests
{
    private const string BaseUrl = "https://token-plan.maas.qianwenaiapi.com/compatible-mode/v1";
    private const string PageItems = """
        {"type":"function_call_output","id":"fco_open","name":"codex_apps_open_page","namespace":"agent",
         "output":"open page fixture","internal_chat_message_metadata_passthrough":{"turn_id":"fixture","create_time":0}},
        {"type":"function_call_output","name":"codex_apps_selected_page_part_2_of_3","namespace":"agent","output":"selected page fixture"}
        """;

    [Fact]
    public async Task PreparedCodexHistory_PreservesPageTextAndOrderedRealToolResults()
    {
        var rawJson = $$"""
            {"model":"deepseek-v4.1-flash-1017","stream":true,"input":[
             {{PageItems}},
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
            Request(prepared.UpstreamRequestJson, BaseUrl, UpstreamProtocol.Responses));

        Assert.Equal(200, response.StatusCode);
        using var after = JsonDocument.Parse(Assert.Single(handler.Bodies));
        var input = after.RootElement.GetProperty("input");
        Assert.Equal(beforeInput.GetArrayLength(), input.GetArrayLength());
        AssertPage(input[0], "open page fixture");
        AssertPage(input[1], "selected page fixture");
        for (var i = 2; i < input.GetArrayLength(); i++)
            Assert.True(JsonElement.DeepEquals(beforeInput[i], input[i]));
    }

    [Theory]
    [InlineData("https://token-plan.maas.qianwenaiapi.com.example.test/v1", UpstreamProtocol.Responses)]
    [InlineData("http://token-plan.maas.qianwenaiapi.com/v1", UpstreamProtocol.Responses)]
    [InlineData(BaseUrl, UpstreamProtocol.ChatCompletions)]
    public async Task OutsideTokenPlanHttpsResponses_RequestBodyIsUntouched(string baseUrl, UpstreamProtocol protocol)
    {
        var rawJson = $$"""{"input":[{{PageItems}}]}""";
        using var handler = new StrictResponsesHandler();
        using var http = new HttpClient(handler);
        using var response = await new OpenAiCompatibleUpstreamClient(http).SendAsync(Request(rawJson, baseUrl, protocol));

        Assert.Equal(rawJson, Assert.Single(handler.Bodies));
    }

    [Theory]
    [InlineData("""{"type":"function_call_output","id":"fco_other","name":"another_tool","namespace":"agent","output":"result"}""")]
    [InlineData("""{"type":"function_call_output","id":"fco_opaque","name":"codex_apps_open_page","namespace":"agent","output":"result","encrypted_content":"opaque"}""")]
    public async Task UnrecognizedOrOpaqueOutput_DoesNotInventACallId(string item)
    {
        var rawJson = $$"""{"input":[{{item}}]}""";
        using var handler = new StrictResponsesHandler();
        using var http = new HttpClient(handler);
        using var response = await new OpenAiCompatibleUpstreamClient(http).SendAsync(Request(rawJson, BaseUrl, UpstreamProtocol.Responses));

        Assert.Equal(400, response.StatusCode);
        Assert.Equal(rawJson, Assert.Single(handler.Bodies));
    }

    private static void AssertPage(JsonElement item, string text)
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

    private static UpstreamRequest Request(string body, string baseUrl, UpstreamProtocol protocol) => new(
        new Uri(baseUrl + (protocol == UpstreamProtocol.Responses ? "/responses" : "/chat/completions")),
        "test-api-key", body, IsStreaming: true,
        ExecutionContext: new UpstreamExecutionContext(ProviderKind.OpenAiCompatibleApiKey, baseUrl, Protocol: protocol));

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
            return new HttpResponseMessage(missingCallId ? HttpStatusCode.BadRequest : HttpStatusCode.OK);
        }
    }
}
