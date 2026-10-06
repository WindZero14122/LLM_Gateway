using System.Net;
using System.Net.Http.Headers;
using System.Text;
using LLMGateway.Providers;

namespace LLMGateway.Tests;

public sealed class CommandCodeModelCatalogClientTests
{
    [Theory]
    [InlineData("https://api.commandcode.ai/provider", "https://api.commandcode.ai/provider/v1/models")]
    [InlineData("https://api.commandcode.ai/provider/v1", "https://api.commandcode.ai/provider/v1/models")]
    public async Task FetchCatalogAsync_RequestsModelsWithBearerAndParsesMetadata(string baseUrl, string expectedUrl)
    {
        var handler = new Handler(request =>
        {
            Assert.Equal(expectedUrl, request.RequestUri?.AbsoluteUri);
            Assert.Equal(new AuthenticationHeaderValue("Bearer", "command-code-key"), request.Headers.Authorization);
            return Respond("""
                {"data":[
                  {"id":"deepseek/deepseek-v4.1-flash","name":"DeepSeek V4.1 Flash","supported_endpoints":["/v1/chat/completions","/v1/responses"],"context_length":1000000,"extra":true},
                  {"id":"text-only","supported_endpoints":"unexpected","context_length":-1},
                  {"id":42},
                  {"name":"missing-id"},
                  null]}
                """);
        });
        using var httpClient = new HttpClient(handler);
        var sut = new CommandCodeModelCatalogClient(httpClient);

        var entries = await sut.FetchCatalogAsync(new Uri(baseUrl), "command-code-key");

        Assert.Equal(2, entries.Count);
        Assert.Equal("deepseek/deepseek-v4.1-flash", entries[0].Id);
        Assert.Equal("DeepSeek V4.1 Flash", entries[0].Name);
        Assert.Equal(["/v1/chat/completions", "/v1/responses"], entries[0].SupportedEndpoints);
        Assert.Equal(1000000, entries[0].ContextLength);
        Assert.Equal("text-only", entries[1].Id);
        Assert.Empty(entries[1].SupportedEndpoints);
        Assert.Null(entries[1].ContextLength);
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("{\"data\":{\"id\":\"wrong-shape\"}}")]
    [InlineData("{\"data\":[{\"id\":{},\"name\":[]},{\"id\":\"partial\",\"name\":[],\"supported_endpoints\":[1,null],\"context_length\":1.5}]}")]
    public void ParseCatalog_ToleratesMalformedAndPartialJson(string json)
    {
        var entries = CommandCodeModelCatalogClient.ParseCatalog(json);
        if (json.Contains("\"id\":{}", StringComparison.Ordinal))
        {
            var entry = Assert.Single(entries);
            Assert.Equal("partial", entry.Id);
            Assert.Empty(entry.SupportedEndpoints);
            Assert.Null(entry.Name);
            Assert.Null(entry.ContextLength);
        }
        else
        {
            Assert.Empty(entries);
        }
    }

    private static HttpResponseMessage Respond(string body)
        => new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(responder(request));
    }
}
