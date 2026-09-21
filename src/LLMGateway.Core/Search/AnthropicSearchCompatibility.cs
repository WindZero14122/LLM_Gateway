using System.Text.Json;
using System.Text.Json.Serialization;

namespace LLMGateway.Core.Search;

/// <summary>
/// DSH 内置 web-search-deepseek 使用的 Anthropic Messages 兼容协议转换器。
/// 该类只负责纯数据转换，不执行网络请求、不处理密钥。
/// </summary>
public static class AnthropicSearchCompatibility
{
    private const string QueryPrefix = "Perform a web search for the query:";

    /// <summary>
    /// 从 Anthropic Messages 请求提取统一搜索请求。
    /// </summary>
    public static SearchQuery ParseRequest(JsonElement request)
    {
        if (request.ValueKind != JsonValueKind.Object)
        {
            throw new InvalidDataException("The request body must be a JSON object.");
        }

        var query = ExtractQuery(request);
        if (string.IsNullOrWhiteSpace(query))
        {
            throw new ArgumentException("Unable to extract a non-empty search query.", nameof(request));
        }

        var maxProviderAttempts = ExtractMaxUses(request);
        var searchDepth = ExtractSearchDepth(request);
        return new SearchQuery(
            Query: query,
            MaxResults: 5,
            SearchDepth: searchDepth,
            MaxProviderAttempts: maxProviderAttempts);
    }

    /// <summary>
    /// 将统一搜索结果转换为 DSH 可识别的 Anthropic web_search_tool_result 响应。
    /// </summary>
    public static AnthropicSearchResponse CreateResponse(SearchResponse response, string? model = null)
    {
        ArgumentNullException.ThrowIfNull(response);

        var seenUrls = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var searchResults = new List<AnthropicWebSearchResult>();
        var citations = new List<AnthropicCitation>();

        foreach (var item in response.Results)
        {
            if (string.IsNullOrWhiteSpace(item.Url) || !seenUrls.Add(item.Url.Trim()))
            {
                continue;
            }

            var url = item.Url.Trim();
            searchResults.Add(new AnthropicWebSearchResult(
                "web_search_result",
                url,
                string.IsNullOrWhiteSpace(item.Title) ? url : item.Title,
                ToPageAge(item.PublishedDate)));

            if (!string.IsNullOrWhiteSpace(item.Snippet))
            {
                citations.Add(new AnthropicCitation(url, item.Snippet));
            }
        }

        var text = string.IsNullOrWhiteSpace(response.Summary)
            ? (searchResults.Count == 0 ? "No search results were found." : $"Found {searchResults.Count} search result(s).")
            : response.Summary.Trim();

        var content = new List<AnthropicContentBlock>
        {
            new AnthropicWebSearchToolResultBlock(searchResults),
            new AnthropicTextBlock(text, citations)
        };

        return new AnthropicSearchResponse(
            Id: "msg_gateway_" + Guid.NewGuid().ToString("N"),
            Type: "message",
            Role: "assistant",
            Content: content,
            Model: string.IsNullOrWhiteSpace(model) ? "llm-gateway-search" : model,
            StopReason: "end_turn",
            StopSequence: null,
            Usage: new AnthropicUsage(0, 0));
    }

    private static string? ExtractQuery(JsonElement request)
    {
        if (!request.TryGetProperty("messages", out var messages) || messages.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        foreach (var message in messages.EnumerateArray().Reverse())
        {
            if (!message.TryGetProperty("role", out var role) ||
                !string.Equals(role.GetString(), "user", StringComparison.OrdinalIgnoreCase) ||
                !message.TryGetProperty("content", out var content))
            {
                continue;
            }

            foreach (var text in ExtractTextValues(content).Reverse())
            {
                var normalized = text.Trim();
                if (normalized.Length == 0)
                {
                    continue;
                }

                var prefixIndex = normalized.IndexOf(QueryPrefix, StringComparison.OrdinalIgnoreCase);
                if (prefixIndex >= 0)
                {
                    return normalized[(prefixIndex + QueryPrefix.Length)..].Trim().Trim('"', '\'', '`');
                }

                // 兼容未来 provider 直接传入搜索词，而不是固定前缀。
                return normalized;
            }
        }

        return null;
    }

    private static IEnumerable<string> ExtractTextValues(JsonElement content)
    {
        if (content.ValueKind == JsonValueKind.String)
        {
            var value = content.GetString();
            if (!string.IsNullOrWhiteSpace(value))
            {
                yield return value;
            }

            yield break;
        }

        if (content.ValueKind != JsonValueKind.Array)
        {
            yield break;
        }

        foreach (var block in content.EnumerateArray())
        {
            if (block.ValueKind == JsonValueKind.String)
            {
                var value = block.GetString();
                if (!string.IsNullOrWhiteSpace(value)) yield return value;
            }
            else if (block.ValueKind == JsonValueKind.Object &&
                     block.TryGetProperty("type", out var type) &&
                     string.Equals(type.GetString(), "text", StringComparison.OrdinalIgnoreCase) &&
                     block.TryGetProperty("text", out var text) &&
                     text.ValueKind == JsonValueKind.String &&
                     !string.IsNullOrWhiteSpace(text.GetString()))
            {
                yield return text.GetString()!;
            }
        }
    }

    private static int ExtractMaxUses(JsonElement request)
    {
        if (!request.TryGetProperty("tools", out var tools) || tools.ValueKind != JsonValueKind.Array)
        {
            return 5;
        }

        foreach (var tool in tools.EnumerateArray())
        {
            if (!tool.TryGetProperty("name", out var name) ||
                !string.Equals(name.GetString(), "web_search", StringComparison.OrdinalIgnoreCase) ||
                !tool.TryGetProperty("max_uses", out var maxUses))
            {
                continue;
            }

            if (maxUses.ValueKind == JsonValueKind.Number && maxUses.TryGetInt32(out var value))
            {
                return Math.Clamp(value, 1, 50);
            }
        }

        return 5;
    }

    private static string ExtractSearchDepth(JsonElement request)
    {
        if (request.TryGetProperty("metadata", out var metadata) &&
            metadata.ValueKind == JsonValueKind.Object &&
            metadata.TryGetProperty("search_depth", out var depth) &&
            depth.ValueKind == JsonValueKind.String &&
            !string.IsNullOrWhiteSpace(depth.GetString()))
        {
            return depth.GetString()!;
        }

        return "basic";
    }

    private static string? ToPageAge(DateTimeOffset? publishedDate)
        => publishedDate?.ToString("O");
}

public sealed record AnthropicSearchResponse(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("type")] string Type,
    [property: JsonPropertyName("role")] string Role,
    [property: JsonPropertyName("content")] IReadOnlyList<AnthropicContentBlock> Content,
    [property: JsonPropertyName("model")] string Model,
    [property: JsonPropertyName("stop_reason")] string? StopReason,
    [property: JsonPropertyName("stop_sequence")] string? StopSequence,
    [property: JsonPropertyName("usage")] AnthropicUsage Usage);

[JsonPolymorphic(TypeDiscriminatorPropertyName = "type")]
[JsonDerivedType(typeof(AnthropicWebSearchToolResultBlock), "web_search_tool_result")]
[JsonDerivedType(typeof(AnthropicTextBlock), "text")]
public abstract record AnthropicContentBlock;

public sealed record AnthropicWebSearchToolResultBlock(
    [property: JsonPropertyName("content")] IReadOnlyList<AnthropicWebSearchResult> Content)
    : AnthropicContentBlock;

public sealed record AnthropicWebSearchResult(
    [property: JsonPropertyName("type")] string Type,
    [property: JsonPropertyName("url")] string Url,
    [property: JsonPropertyName("title")] string Title,
    [property: JsonPropertyName("page_age")] string? PageAge);

public sealed record AnthropicTextBlock(
    [property: JsonPropertyName("text")] string Text,
    [property: JsonPropertyName("citations")] IReadOnlyList<AnthropicCitation> Citations)
    : AnthropicContentBlock;

public sealed record AnthropicCitation(
    [property: JsonPropertyName("url")] string Url,
    [property: JsonPropertyName("cited_text")] string CitedText);

public sealed record AnthropicUsage(
    [property: JsonPropertyName("input_tokens")] long InputTokens,
    [property: JsonPropertyName("output_tokens")] long OutputTokens);
