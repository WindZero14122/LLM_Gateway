using LLMGateway.Core.Search;

namespace LLMGateway.Providers.Search;

/// <summary>
/// 搜索上游适配器工厂。
/// </summary>
public static class SearchAdapterFactory
{
    public static ISearchUpstreamAdapter Create(
        SearchProviderConfig config,
        string? apiKey,
        HttpClient httpClient)
    {
        return config.Kind switch
        {
            SearchProviderKind.Tavily => new TavilySearchAdapter(config.Id, apiKey, config.EndpointUrl, httpClient),
            SearchProviderKind.Bailian => new BailianSearchAdapter(config.Id, apiKey, config.EndpointUrl, httpClient),
            SearchProviderKind.Metaso => new MetasoSearchAdapter(config.Id, apiKey, config.EndpointUrl, httpClient),
            SearchProviderKind.Serper => new SerperSearchAdapter(config.Id, apiKey, config.EndpointUrl, httpClient),
            SearchProviderKind.Brave => new BraveSearchAdapter(config.Id, apiKey, config.EndpointUrl, httpClient),
            SearchProviderKind.SearXNG => new SearXngSearchAdapter(config.Id, apiKey, config.EndpointUrl, httpClient),
            SearchProviderKind.Yuanbao => new YuanbaoSearchAdapter(config.Id, apiKey, config.EndpointUrl, httpClient),
            SearchProviderKind.CustomHttp => new CustomHttpSearchAdapter(config.Id, apiKey, config.EndpointUrl, config.CustomJsonConfig, httpClient),
            SearchProviderKind.Mcp => new McpSearchUpstreamAdapter(config.Id, apiKey, config.EndpointUrl, config.CustomJsonConfig, httpClient),
            _ => throw new NotSupportedException($"Search provider kind '{config.Kind}' is not supported yet.")
        };
    }
}
