using System.Diagnostics;
using System.Text;
using System.Text.Json;
using LLMGateway.Core;
using LLMGateway.Core.ProjectContext;
using LLMGateway.Core.Usage;
using LLMGateway.Providers;

namespace LLMGateway.Server.ProjectContext;

public interface IProjectContextEmbedder
{
    Task<(float[]? Embedding, string? ModelKey, string? Warning)> GenerateAsync(string text, CancellationToken cancellationToken = default);
}

public sealed class ProjectContextEmbeddingService(
    GatewayCatalog catalog,
    GatewayRuntimeConfiguration configuration,
    IUpstreamClient upstreamClient,
    IUsageLedger usageLedger) : IProjectContextEmbedder
{
    private const int DefaultTimeoutSeconds = 60;
    private readonly GatewayCatalog _catalog = catalog ?? throw new ArgumentNullException(nameof(catalog));
    private readonly GatewayRuntimeConfiguration _configuration = configuration ?? throw new ArgumentNullException(nameof(configuration));
    private readonly IUpstreamClient _upstreamClient = upstreamClient ?? throw new ArgumentNullException(nameof(upstreamClient));
    private readonly IUsageLedger _usageLedger = usageLedger ?? throw new ArgumentNullException(nameof(usageLedger));

    public async Task<(float[]? Embedding, string? ModelKey, string? Warning)> GenerateAsync(
        string text,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(text);
        if (Encoding.UTF8.GetByteCount(text) > ProjectContextConstants.MaxMemoryContentBytes)
            return (null, null, "memory_text_too_large");

        var (exposed, model, provider) = ResolveModel();
        if (exposed is null || model is null || provider is null)
            return (null, null, "embedding_model_unavailable");

        var upstreamModelId = exposed.DirectMapping!.ResolveModelId(model);
        var modelKey = BuildModelKey(provider, model, upstreamModelId);
        var payload = JsonSerializer.Serialize(new { model = upstreamModelId, input = text });
        var requestId = "memory-" + Guid.NewGuid().ToString("N");
        var stopwatch = Stopwatch.StartNew();
        var statusCode = 0;
        var tokens = UsageTokens.Unknown;
        float[]? embedding = null;
        string? error = null;

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(
            Math.Clamp(UpstreamRequestTimeoutPolicy.ResolveSeconds(provider) ?? DefaultTimeoutSeconds, 1, 300)));
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);
        try
        {
            var request = new UpstreamRequest(
                ProviderUpstreamRequestFactory.EmbeddingsEndpoint(provider),
                _configuration.GetProviderApiKey(provider.Id),
                payload,
                IsStreaming: false,
                ExecutionContext: new UpstreamExecutionContext(
                    provider.Kind,
                    provider.BaseUrl,
                    upstreamModelId,
                    model.ProtocolOverride ?? provider.Protocol,
                    AllowRetry: false));

            await using var response = await _upstreamClient.SendAsync(request, linked.Token).ConfigureAwait(false);
            statusCode = response.StatusCode;
            var body = await UpstreamResponseReader.ReadUtf8StringAsync(response.Content, linked.Token).ConfigureAwait(false);
            tokens = OpenAiUsageParser.Parse(body);
            if (!response.IsSuccessStatusCode)
            {
                error = "embedding_upstream_http_error";
            }
            else if (!TryReadEmbedding(body, out embedding))
            {
                error = "embedding_response_invalid";
            }
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            statusCode = 504;
            error = "embedding_timeout";
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            statusCode = 499;
            error = "request_cancelled";
            throw;
        }
        catch (Exception exception) when (exception is HttpRequestException or InvalidOperationException or UpstreamResponseTooLargeException or JsonException or ArgumentException or System.Security.Cryptography.CryptographicException)
        {
            statusCode = statusCode == 0 ? 502 : statusCode;
            error = "embedding_request_failed";
        }
        finally
        {
            stopwatch.Stop();
            var cost = CostCalculator.Calculate(tokens, model.Pricing);
            var pricing = model.Pricing is null ? null : new UsagePriceSnapshot(
                model.Pricing.InputPerMillionTokens,
                model.Pricing.CachedReadPerMillionTokens,
                model.Pricing.CacheWritePerMillionTokens,
                model.Pricing.OutputPerMillionTokens,
                model.Pricing.Currency);
            try
            {
                await _usageLedger.RecordAsync(new UsageRecord(
                    requestId,
                    DateTimeOffset.UtcNow,
                    exposed.PublicModelId,
                    IsStreaming: false,
                    statusCode,
                    stopwatch.ElapsedMilliseconds,
                    new[]
                    {
                        new UsageAttempt(
                            provider.Id,
                            model.Id,
                            upstreamModelId,
                            statusCode,
                            IsWinner: error is null,
                            WasCancelled: cancellationToken.IsCancellationRequested,
                            tokens,
                            TimeToFirstMeaningfulOutputMilliseconds: null,
                            stopwatch.ElapsedMilliseconds,
                            cost?.CalculatedCost,
                            pricing,
                            cost?.CostSource,
                            FailureReason: error)
                    },
                    error is null ? LogicalRequestStatus.Succeeded : LogicalRequestStatus.Failed),
                    CancellationToken.None).ConfigureAwait(false);
            }
            catch
            {
                // Usage accounting is best effort and must not prevent memory fallback.
            }
        }

        return embedding is null
            ? (null, modelKey, error ?? "embedding_response_invalid")
            : (embedding, modelKey, null);
    }

    private (ExposedModel? Exposed, ProviderModel? Model, Provider? Provider) ResolveModel()
    {
        var configured = _configuration.ProjectMemoryEmbeddingModelPublicId;
        var candidates = _catalog.GetInternalModels()
            .OrderBy(static candidate => candidate.PublicModelId, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (!string.IsNullOrWhiteSpace(configured))
        {
            var selected = candidates.FirstOrDefault(candidate =>
                string.Equals(candidate.PublicModelId, configured, StringComparison.OrdinalIgnoreCase));
            return TryResolve(selected, out var model, out var provider)
                ? (selected, model, provider)
                : (null, null, null);
        }

        foreach (var candidate in candidates)
        {
            if (TryResolve(candidate, out var model, out var provider))
                return (candidate, model, provider);
        }

        return (null, null, null);
    }

    private bool TryResolve(ExposedModel? exposed, out ProviderModel? model, out Provider? provider)
    {
        model = null;
        provider = null;
        if (exposed?.DirectMapping is not { } mapping)
            return false;
        model = _catalog.FindById(mapping.ProviderModelId);
        if (model is null)
            return false;
        provider = _catalog.FindProviderById(model.ProviderId);
        if (provider is null || !ProjectContextPolicies.CanGenerateEmbeddings(exposed, model, provider))
            return false;
        return true;
    }

    private static string BuildModelKey(Provider provider, ProviderModel model, string upstreamModelId)
        => string.Join('/', provider.Id, model.Id, upstreamModelId);

    private static bool TryReadEmbedding(string body, out float[]? embedding)
    {
        embedding = null;
        using var document = JsonDocument.Parse(body);
        if (!document.RootElement.TryGetProperty("data", out var data) ||
            data.ValueKind != JsonValueKind.Array || data.GetArrayLength() == 0)
            return false;

        var first = data[0];
        if (!first.TryGetProperty("embedding", out var vector) || vector.ValueKind != JsonValueKind.Array ||
            vector.GetArrayLength() is < 1 or > ProjectContextConstants.MaxMemoryEmbeddingDimensions)
            return false;

        var values = new float[vector.GetArrayLength()];
        var index = 0;
        foreach (var item in vector.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Number || !item.TryGetSingle(out var value) || !float.IsFinite(value))
                return false;
            values[index++] = value;
        }

        embedding = values;
        return true;
    }
}
