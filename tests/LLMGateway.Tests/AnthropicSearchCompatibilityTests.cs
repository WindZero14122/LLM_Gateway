using System.Text.Json;
using LLMGateway.Core.Search;

namespace LLMGateway.Tests;

public sealed class AnthropicSearchCompatibilityTests
{
    [Fact]
    public void ParseRequest_ExtractsQueryFromAnthropicTextArrayAndMaxUses()
    {
        using var document = JsonDocument.Parse("""
            {
              "model": "deepseek-v4-flash",
              "messages": [{
                "role": "user",
                "content": [{"type":"text","text":"Perform a web search for the query: DeepSeek V4 release news"}]
              }],
              "tools": [{"type":"web_search_20250305","name":"web_search","max_uses":7}]
            }
            """);

        var query = AnthropicSearchCompatibility.ParseRequest(document.RootElement);

        Assert.Equal("DeepSeek V4 release news", query.Query);
        Assert.Equal(5, query.MaxResults);
        Assert.Equal(7, query.MaxProviderAttempts);
        Assert.Equal("basic", query.SearchDepth);
    }

    [Fact]
    public void ParseRequest_SupportsStringContentAndClampsMaxUses()
    {
        using var document = JsonDocument.Parse("""
            {
              "messages": [{"role":"user","content":"Perform a web search for the query:   latest AI news  "}],
              "tools": [{"name":"web_search","max_uses":999}]
            }
            """);

        var query = AnthropicSearchCompatibility.ParseRequest(document.RootElement);

        Assert.Equal("latest AI news", query.Query);
        Assert.Equal(5, query.MaxResults);
        Assert.Equal(50, query.MaxProviderAttempts);
    }

    [Fact]
    public void ParseRequest_RejectsMissingQuery()
    {
        using var document = JsonDocument.Parse("{\"messages\":[]}");

        Assert.Throws<ArgumentException>(() => AnthropicSearchCompatibility.ParseRequest(document.RootElement));
    }

    [Fact]
    public void CreateResponse_EmitsSearchBlocksAndDeduplicatesUrls()
    {
        var response = new SearchResponse(
            "test",
            new[]
            {
                new SearchResultItem("A", "https://example.com/a", "snippet A"),
                new SearchResultItem("A duplicate", "HTTPS://EXAMPLE.COM/a", "snippet duplicate"),
                new SearchResultItem("B", "https://example.com/b", "snippet B")
            },
            Summary: "Search summary");

        var converted = AnthropicSearchCompatibility.CreateResponse(response, "deepseek-v4-flash");
        var json = JsonSerializer.Serialize(converted);

        Assert.Contains("web_search_tool_result", json);
        Assert.Contains("web_search_result", json);
        Assert.Contains("https://example.com/a", json);
        Assert.Contains("https://example.com/b", json);
        Assert.Contains("snippet A", json);
        Assert.DoesNotContain("snippet duplicate", json);
        Assert.Equal(2, converted.Content.OfType<AnthropicWebSearchToolResultBlock>().Single().Content.Count);
    }

    [Fact]
    public void CreateResponse_WithNoResultsStillEmitsRecognizableEmptyToolResult()
    {
        var converted = AnthropicSearchCompatibility.CreateResponse(new SearchResponse("empty", Array.Empty<SearchResultItem>()));
        var toolResult = converted.Content.OfType<AnthropicWebSearchToolResultBlock>().Single();

        Assert.Empty(toolResult.Content);
        Assert.Contains("No search results", converted.Content.OfType<AnthropicTextBlock>().Single().Text);
    }
}
