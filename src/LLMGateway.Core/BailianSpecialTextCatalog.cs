namespace LLMGateway.Core;

/// <summary>Verified synchronous text routes only; separate from Token Plan media and private memory.</summary>
public static class BailianSpecialTextCatalog
{
    public const string BeijingWorkspaceSuffix = ".cn-beijing.maas.aliyuncs.com";

    public static IReadOnlyList<BailianSpecialTextModel> Models { get; } = Array.AsReadOnly<BailianSpecialTextModel>(
    [
        new("text-embedding-v4", ModelType.Embedding, "/compatible-mode/v1/embeddings"),
        new("qwen3-rerank", ModelType.Rerank, "/compatible-api/v1/reranks"),
        new("qwen3.7-text-rerank", ModelType.Rerank, "/compatible-api/v1/reranks")
    ]);

    public static bool IsBailianHost(Uri uri)
    {
        var host = uri.IdnHost;
        return host.EndsWith(".aliyuncs.com", StringComparison.OrdinalIgnoreCase) &&
            (host.StartsWith("dashscope", StringComparison.OrdinalIgnoreCase) ||
             host.Contains(".maas.", StringComparison.OrdinalIgnoreCase));
    }

    public static bool IsGenericEmbeddingEndpoint(Uri uri)
    {
        if (uri.Host.Length == 0 || IsBailianHost(uri) ||
            (uri.Scheme != Uri.UriSchemeHttps && !(uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback)) ||
            uri.UserInfo.Length != 0 || uri.Query.Length != 0 || uri.Fragment.Length != 0)
            return false;
        var path = uri.AbsolutePath.TrimEnd('/');
        return path.EndsWith("/v1", StringComparison.Ordinal) ||
            path.EndsWith("/v1/embeddings", StringComparison.Ordinal);
    }

    public static bool TryResolve(string baseUrl, string upstreamModelId, ModelType type,
        out BailianSpecialTextModel? model, out Uri? endpoint)
    {
        endpoint = null;
        model = Models.FirstOrDefault(item => item.ModelType == type &&
            string.Equals(item.UpstreamModelId, upstreamModelId, StringComparison.Ordinal));
        if (model is null || !Uri.TryCreate(baseUrl, UriKind.Absolute, out var uri) ||
            uri.Scheme != Uri.UriSchemeHttps || !uri.IsDefaultPort || uri.UserInfo.Length != 0 ||
            uri.Query.Length != 0 || uri.Fragment.Length != 0 ||
            !uri.IdnHost.EndsWith(BeijingWorkspaceSuffix, StringComparison.OrdinalIgnoreCase))
            return false;

        var workspace = uri.IdnHost[..^BeijingWorkspaceSuffix.Length];
        var path = uri.AbsolutePath.TrimEnd('/');
        var basePath = model.EndpointPath[..model.EndpointPath.LastIndexOf('/')];
        if (workspace.Length is < 1 or > 63 || string.Equals(workspace, "token-plan", StringComparison.OrdinalIgnoreCase) ||
            !char.IsAsciiLetterOrDigit(workspace[0]) ||
            !char.IsAsciiLetterOrDigit(workspace[^1]) || workspace.Any(static c => !char.IsAsciiLetterOrDigit(c) && c != '-') ||
            (!string.Equals(path, basePath, StringComparison.Ordinal) &&
             !string.Equals(path, model.EndpointPath, StringComparison.Ordinal)))
            return false;

        endpoint = new UriBuilder(uri) { Path = model.EndpointPath }.Uri;
        return true;
    }
}

public sealed record BailianSpecialTextModel(string UpstreamModelId, ModelType ModelType, string EndpointPath)
{
    public string ProtocolDisplayName => ModelType == ModelType.Embedding ? "OpenAI Embeddings" : "百炼兼容 Rerank";
}
