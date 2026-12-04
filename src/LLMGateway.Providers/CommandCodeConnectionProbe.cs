using LLMGateway.Core;

namespace LLMGateway.Providers;

public sealed record CommandCodeConnectionProbeResult(int? HttpStatus, bool HasValidCatalog, int? ModelCount, string Detail, ProviderTransportDiagnostic? Diagnostic = null);

/// <summary>Checks public transport/catalog access without sending credentials or inference.</summary>
public sealed class CommandCodeConnectionProbe(IProviderHttpClientResolver resolver)
{
    public async Task<CommandCodeConnectionProbeResult> CheckAsync(Uri baseUri, ProviderNetworkOptions options, CancellationToken cancellationToken = default)
    {
        var endpoint = CommandCodeModelCatalogClient.BuildModelsEndpoint(baseUri);
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, endpoint);
            using var clientLease = resolver.AcquireClient(options, ProviderHttpPurpose.Catalog);
            using var response = await clientLease.Client.SendAsync(request, cancellationToken).ConfigureAwait(false);
            var status = (int)response.StatusCode;
            if (!response.IsSuccessStatusCode)
                return new(status, false, null, $"连接已建立，收到 HTTP {status}；未取得有效模型目录。");
            var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            if (!CommandCodeModelCatalogClient.TryParseCatalog(body, out var entries))
            {
                return new(status, false, null, "连接已建立，但响应不是有效的模型目录。", new("protocol_parse", status, "模型目录格式无法识别。"));
            }

            return new(status, true, entries.Count, $"连接正常，取得有效模型目录（{entries.Count} 个模型）。");
        }
        catch (Exception exception) when (exception is HttpRequestException or IOException or OperationCanceledException)
        {
            var diagnostic = ProviderTransportFailureClassifier.Classify(exception, cancellationToken);
            return new(null, false, null, diagnostic.Detail, diagnostic);
        }
    }
}
