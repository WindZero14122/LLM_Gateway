using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using LLMGateway.Core.Search;
using LLMGateway.Providers.Search;
using Xunit;

namespace LLMGateway.Tests;

public sealed class McpSearchRelayTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Uses_initialized_session_and_decodes_both_response_formats(bool useSse)
    {
        using var handler = new ProtocolHandler(useSse, new
        {
            content = new[] { new { type = "text", text = """[{"title":"a","link":"https://example.test/a"},null]""" } }
        });
        using var client = new HttpClient(handler);
        var response = await CreateAdapter(client).SearchAsync(new SearchQuery("synthetic"));
        Assert.Equal("https://example.test/a", Assert.Single(response.Results).Url);
        Assert.Equal(new[] { "server/discover", "initialize", "notifications/initialized", "tools/call" }, handler.Methods);
        Assert.Equal("test-session", handler.ToolSession);
    }

    [Fact]
    public async Task Negotiates_current_stateless_protocol_without_initializing_a_session()
    {
        using var handler = new ProtocolHandler(false, new
        {
            resultType = "complete",
            content = new[] { new { type = "text", text = "Stateless search result" } }
        }, stateless: true);
        using var client = new HttpClient(handler);

        var response = await CreateAdapter(client).SearchAsync(new SearchQuery("synthetic"));

        Assert.Equal("Stateless search result", Assert.Single(response.Results).Snippet);
        Assert.Equal(new[] { "server/discover", "tools/call" }, handler.Methods);
        Assert.Null(handler.ToolSession);
    }

    [Fact]
    public async Task Tool_error_is_not_a_result()
    {
        using var handler = new ProtocolHandler(false, new
        {
            isError = true,
            content = new[] { new { type = "text", text = "upstream diagnostic" } }
        });
        using var client = new HttpClient(handler);
        var failure = await Assert.ThrowsAsync<InvalidOperationException>(
            () => CreateAdapter(client).SearchAsync(new SearchQuery("synthetic")));
        Assert.DoesNotContain("upstream diagnostic", failure.ToString());
    }

    [Fact]
    public async Task Plain_text_has_no_upstream_url()
    {
        using var handler = new ProtocolHandler(false, new
        {
            content = new[] { new { type = "text", text = "Plain search summary" } }
        });
        using var client = new HttpClient(handler);
        var response = await CreateAdapter(client).SearchAsync(new SearchQuery("synthetic"));
        Assert.Equal(string.Empty, Assert.Single(response.Results).Url);
    }

    private static McpSearchUpstreamAdapter CreateAdapter(HttpClient client)
        => new("test", null, "https://search.example.test/mcp", null, client);

    private sealed class ProtocolHandler(bool useSse, object toolResult, bool stateless = false) : HttpMessageHandler
    {
        public List<string> Methods { get; } = [];
        public string? ToolSession { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.Method == HttpMethod.Delete) return new HttpResponseMessage(HttpStatusCode.NoContent);
            using var doc = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
            var root = doc.RootElement;
            var method = root.GetProperty("method").GetString()!;
            Methods.Add(method);
            if (method == "server/discover")
            {
                if (stateless)
                {
                    var discover = new JsonObject
                    {
                        ["jsonrpc"] = "2.0", ["id"] = JsonNode.Parse(root.GetProperty("id").GetRawText()),
                        ["result"] = new JsonObject
                        {
                            ["resultType"] = "complete", ["supportedVersions"] = new JsonArray("2026-07-28"),
                            ["capabilities"] = new JsonObject { ["tools"] = new JsonObject() },
                            ["_meta"] = new JsonObject
                            {
                                ["io.modelcontextprotocol/serverInfo"] =
                                    new JsonObject { ["name"] = "fixture", ["version"] = "1.0" }
                            }
                        }
                    };
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent(discover.ToJsonString(), Encoding.UTF8, "application/json")
                    };
                }
                var error = new JsonObject
                {
                    ["jsonrpc"] = "2.0", ["id"] = JsonNode.Parse(root.GetProperty("id").GetRawText()),
                    ["error"] = new JsonObject { ["code"] = -32601, ["message"] = "Method not found" }
                };
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(error.ToJsonString(), Encoding.UTF8, "application/json")
                };
            }
            if (method == "tools/call" && request.Headers.TryGetValues("Mcp-Session-Id", out var session))
                ToolSession = session.SingleOrDefault();
            if (method == "notifications/initialized") return new HttpResponseMessage(HttpStatusCode.Accepted);
            var result = method == "initialize"
                ? new
                {
                    protocolVersion = "2025-11-25",
                    capabilities = new { tools = new { } },
                    serverInfo = new { name = "fake-search", version = "1.0" }
                }
                : toolResult;
            var message = new JsonObject
            {
                ["jsonrpc"] = "2.0", ["id"] = JsonNode.Parse(root.GetProperty("id").GetRawText()),
                ["result"] = JsonSerializer.SerializeToNode(result)
            };
            var response = new HttpResponseMessage(HttpStatusCode.OK);
            if (method == "initialize") response.Headers.Add("Mcp-Session-Id", "test-session");
            if (useSse && method == "tools/call")
                response.Content = new StringContent($"event: message\ndata: {message.ToJsonString()}\n\n", Encoding.UTF8, "text/event-stream");
            else
                response.Content = new StringContent(message.ToJsonString(), Encoding.UTF8, "application/json");
            return response;
        }
    }
}
