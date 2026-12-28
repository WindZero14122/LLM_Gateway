using System.Reflection;
using System.Text.Json;
using LLMGateway.Core;
using LLMGateway.Server.Compatibility;
using Microsoft.AspNetCore.Http;

namespace LLMGateway.Server;

/// <summary>Builds provider-specific endpoint and metadata without leaking these rules into generic clients.</summary>
internal static class ProviderUpstreamRequestFactory
{
    private const string OpenCodeClientName = "llm-gateway";
    private const string OpenCodeProjectId = "llm-gateway";
    private const string OpenCodeGoFreeUserAgent = "opencode/1.19.5";
    private static readonly System.Text.RegularExpressions.Regex OpenCodeUserAgentVersion = new(
        @"^opencode/(?:latest/)?(?<version>\d+\.\d+\.\d+)(?:\s|/|$)",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant |
        System.Text.RegularExpressions.RegexOptions.Compiled);

    public static Uri ChatCompletionsEndpoint(Provider provider)
    {
        ArgumentNullException.ThrowIfNull(provider);
        var builder = new UriBuilder(provider.EndpointUri);
        var path = builder.Path.TrimEnd('/');
        if (CustomModelProtocolPolicy.IsRouteId(provider.Id) && !path.EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase))
            return SpecialModelEndpointPolicy.ResolveOperation(provider.EndpointUri, "/v1/chat/completions");
        if (provider.Kind == ProviderKind.SenseNovaLegacyApiKey)
        {
            builder.Path = path.EndsWith("/chat-completions", StringComparison.OrdinalIgnoreCase)
                ? path
                : path + "/chat-completions";
            return builder.Uri;
        }

        builder.Path = path.EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase)
            ? path
            : path + "/chat/completions";
        return builder.Uri;
    }

    public static Uri ResponsesEndpoint(Provider provider)
    {
        ArgumentNullException.ThrowIfNull(provider);
        var builder = new UriBuilder(provider.EndpointUri);
        var path = builder.Path.TrimEnd('/');
        if (CustomModelProtocolPolicy.IsRouteId(provider.Id) && !path.EndsWith("/responses", StringComparison.OrdinalIgnoreCase))
            return SpecialModelEndpointPolicy.ResolveOperation(provider.EndpointUri, "/v1/responses");
        builder.Path = path.EndsWith("/responses", StringComparison.OrdinalIgnoreCase)
            ? path
            : path + "/responses";
        return builder.Uri;
    }

    public static Uri DecisionsEndpoint(Provider provider)
    {
        ArgumentNullException.ThrowIfNull(provider);
        return SpecialModelEndpointPolicy.ResolveOperation(provider.EndpointUri, "/v1/decisions");
    }

    public static Uri EmbeddingsEndpoint(Provider provider)
    {
        ArgumentNullException.ThrowIfNull(provider);
        var builder = new UriBuilder(provider.EndpointUri);
        var path = builder.Path.TrimEnd('/');
        if (path.EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase))
        {
            builder.Path = path[..^"/chat/completions".Length] + "/embeddings";
        }
        else if (path.EndsWith("/embeddings", StringComparison.OrdinalIgnoreCase))
        {
            builder.Path = path;
        }
        else
        {
            builder.Path = path + "/embeddings";
        }
        return builder.Uri;
    }

    public static Uri AnthropicMessagesEndpoint(Provider provider)
    {
        ArgumentNullException.ThrowIfNull(provider);
        var builder = new UriBuilder(provider.EndpointUri);
        var path = builder.Path.TrimEnd('/');
        if (CustomModelProtocolPolicy.IsRouteId(provider.Id) && !path.EndsWith("/messages", StringComparison.OrdinalIgnoreCase))
            return SpecialModelEndpointPolicy.ResolveOperation(provider.EndpointUri, "/v1/messages");
        builder.Path = path.EndsWith("/messages", StringComparison.OrdinalIgnoreCase)
            ? path
            : string.IsNullOrEmpty(path) ? "/v1/messages" : path + "/messages";
        return builder.Uri;
    }

    public static IReadOnlyDictionary<string, string>? AnthropicHeaders(
        Provider provider,
        IHeaderDictionary? incomingHeaders,
        string? requestId = null,
        bool preserveDownstreamVersion = true,
        bool streaming = false)
    {
        ArgumentNullException.ThrowIfNull(provider);
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["anthropic-version"] = preserveDownstreamVersion
                ? FirstHeader(incomingHeaders, "anthropic-version") ?? "2023-06-01"
                : "2023-06-01",
            ["User-Agent"] = ProductUserAgent()
        };

        if (preserveDownstreamVersion)
        {
            var beta = FirstHeader(incomingHeaders, "anthropic-beta");
            if (beta is not null)
            {
                headers["anthropic-beta"] = beta;
            }
        }

        var safeRequestId = SafeHeaderValue(requestId);
        if (safeRequestId is not null)
        {
            headers["x-request-id"] = safeRequestId;
        }

        if (CommandCodeProviderIdentity.IsCommandCode(provider))
        {
            var zdr = FirstHeader(incomingHeaders, "x-cmd-zdr");
            if (zdr is not null)
            {
                headers["x-cmd-zdr"] = zdr;
            }
        }

        if (streaming)
        {
            headers["Accept"] = "text/event-stream";
        }

        return headers;
    }

    public static string AdaptChatRequest(Provider provider, string json)
        => provider.Kind == ProviderKind.SenseNovaLegacyApiKey
            ? SenseNovaLegacyChatAdapter.AdaptRequest(json)
            : json;

    public static string AdaptChatResponse(Provider provider, string json)
        => provider.Kind == ProviderKind.SenseNovaLegacyApiKey
            ? SenseNovaLegacyChatAdapter.AdaptResponse(json)
            : json;

    public static string AdaptChatStreamingData(Provider provider, string data)
        => provider.Kind == ProviderKind.SenseNovaLegacyApiKey
            ? SenseNovaLegacyChatAdapter.AdaptStreamingData(data)
            : data;

    public static IReadOnlyDictionary<string, string>? UpstreamHeaders(
        Provider provider,
        IHeaderDictionary? incomingHeaders,
        string? requestId,
        string? rawJson = null,
        string? sessionIdOverride = null,
        JsonElement? requestRoot = null,
        string? upstreamModelId = null)
    {
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var openCode = OpenCodeHeaders(provider, incomingHeaders, requestId, rawJson, sessionIdOverride,
            requestRoot, upstreamModelId);
        if (openCode is not null)
        {
            foreach (var pair in openCode)
            {
                headers[pair.Key] = pair.Value;
            }
        }

        if (CommandCodeProviderIdentity.IsCommandCode(provider))
        {
            var zdr = FirstHeader(incomingHeaders, "x-cmd-zdr");
            if (zdr is not null)
            {
                headers["x-cmd-zdr"] = zdr;
            }
        }

        return headers.Count > 0 ? headers : null;
    }

    public static IReadOnlyDictionary<string, string>? OpenCodeHeaders(
        Provider provider,
        IHeaderDictionary? incomingHeaders,
        string? requestId,
        string? rawJson = null,
        string? sessionIdOverride = null,
        JsonElement? requestRoot = null,
        string? upstreamModelId = null)
    {
        ArgumentNullException.ThrowIfNull(provider);
        if (provider.Kind is not (ProviderKind.OpenCodeZenApiKey or ProviderKind.OpenCodeGoApiKey))
        {
            return null;
        }

        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["x-opencode-client"] = FirstHeader(incomingHeaders, "x-opencode-client") ?? OpenCodeClientName,
            ["x-opencode-project"] = FirstHeader(incomingHeaders, "x-opencode-project", "x-project-id") ?? OpenCodeProjectId,
            ["x-opencode-request"] = FirstHeader(incomingHeaders, "x-opencode-request", "x-request-id", "openai-request-id")
                ?? SafeHeaderValue(requestId)
                ?? Guid.NewGuid().ToString("N"),
            ["User-Agent"] = ProductUserAgent()
        };

        // OpenCode sends x-session-affinity and X-Session-Id to custom providers;
        // preserve those as the stable OpenCode session key when using Zen or Go.
        var sessionId = SafeHeaderValue(sessionIdOverride)
            ?? FirstHeader(incomingHeaders, "x-opencode-session", "x-session-affinity", "x-session-id", "x-conversation-id")
            ?? (requestRoot is { } root
                ? CodexSessionAffinity.Resolve(root, name => incomingHeaders?[name].FirstOrDefault())
                : rawJson is null ? null : CodexSessionAffinity.Resolve(rawJson, name => incomingHeaders?[name].FirstOrDefault()));

        if (provider.Kind == ProviderKind.OpenCodeGoApiKey &&
            (upstreamModelId is not null ? IsGoFreeModelId(upstreamModelId) : IsGoFreeModel(rawJson)))
        {
            headers["User-Agent"] = OpenCodeFreeUserAgent(incomingHeaders);
            sessionId = OpenCodeGoFreeSessionIds.Get(provider.Id, provider.BaseUrl, sessionId, requestId);
        }

        if (sessionId is not null)
        {
            headers["x-opencode-session"] = sessionId;
        }

        return headers;
    }

    private static bool IsGoFreeModel(string? rawJson)
    {
        if (string.IsNullOrWhiteSpace(rawJson)) return false;
        try
        {
            using var document = JsonDocument.Parse(rawJson);
            if (document.RootElement.ValueKind != JsonValueKind.Object) return false;
            if (!document.RootElement.TryGetProperty("model", out var model) || model.ValueKind != JsonValueKind.String)
                return false;
            var id = model.GetString();
            return id is not null && IsGoFreeModelId(id);
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException)
        {
            return false;
        }
    }

    private static bool IsGoFreeModelId(string modelId)
        => modelId.EndsWith("-free", StringComparison.OrdinalIgnoreCase) ||
           string.Equals(modelId, "big-pickle", StringComparison.OrdinalIgnoreCase);

    private static string OpenCodeFreeUserAgent(IHeaderDictionary? incomingHeaders)
    {
        var userAgent = FirstHeader(incomingHeaders, "User-Agent");
        return IsCompatibleOpenCodeUserAgent(userAgent)
            ? userAgent!
            : OpenCodeGoFreeUserAgent;
    }

    private static bool IsCompatibleOpenCodeUserAgent(string? userAgent)
    {
        if (string.IsNullOrWhiteSpace(userAgent)) return false;
        var match = OpenCodeUserAgentVersion.Match(userAgent);
        return match.Success &&
            Version.TryParse(match.Groups["version"].Value, out var version) &&
            version >= new Version(1, 17, 0);
    }

    private static string ProductUserAgent()
    {
        var version = typeof(ProviderUpstreamRequestFactory).Assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        if (string.IsNullOrWhiteSpace(version))
        {
            version = typeof(ProviderUpstreamRequestFactory).Assembly.GetName().Version?.ToString(3);
        }

        var buildMetadata = version?.IndexOf('+', StringComparison.Ordinal) ?? -1;
        if (buildMetadata >= 0)
        {
            version = version![..buildMetadata];
        }

        return $"LLMGateway/{(string.IsNullOrWhiteSpace(version) ? "unknown" : version)}";
    }

    private static string? FirstHeader(IHeaderDictionary? headers, params string[] names)
    {
        if (headers is null)
        {
            return null;
        }

        foreach (var name in names)
        {
            if (headers.TryGetValue(name, out var value) && value.Count > 0)
            {
                var sanitized = SafeHeaderValue(value[0]);
                if (sanitized is not null)
                {
                    return sanitized;
                }
            }
        }

        return null;
    }

    private static string? ReadSessionId(string? rawJson)
    {
        if (string.IsNullOrWhiteSpace(rawJson))
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(rawJson);
            var root = document.RootElement;
            foreach (var name in new[] { "session_id", "sessionId", "conversation_id", "conversationId" })
            {
                if (root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String)
                {
                    var sessionId = SafeHeaderValue(value.GetString());
                    if (sessionId is not null)
                    {
                        return sessionId;
                    }
                }
            }

            if (root.TryGetProperty("metadata", out var metadata) && metadata.ValueKind == JsonValueKind.Object)
            {
                foreach (var name in new[] { "session_id", "sessionId", "conversation_id", "conversationId" })
                {
                    if (metadata.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String)
                    {
                        var sessionId = SafeHeaderValue(value.GetString());
                        if (sessionId is not null)
                        {
                            return sessionId;
                        }
                    }
                }
            }
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException)
        {
            // Invalid request JSON is handled by the request endpoint itself.
        }

        return null;
    }

    private static string? SafeHeaderValue(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var trimmed = value.Trim();
        return trimmed.Any(char.IsControl) ? null : trimmed;
    }
}
