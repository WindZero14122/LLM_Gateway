using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using LLMGateway.Core;
using LLMGateway.Core.Usage;
using LLMGateway.Providers;
using LLMGateway.Server.Testing;

namespace LLMGateway.Server;

public sealed record SystemOneDecisionResult(int StatusCode, string? ErrorCode = null, string? Body = null)
{
    public bool IsSuccess => StatusCode is >= 200 and < 300 && ErrorCode is null && Body is not null;
}

public sealed class SystemOneDecisionService(
    GatewayCatalog catalog,
    ProviderCredentialSelector credentials,
    IProviderHttpClientResolver clients,
    TestConcurrencyGate gate,
    IUsageLedger ledger,
    ILogger<SystemOneDecisionService> logger)
{
    internal const int MaximumRequestBytes = 20 * 1024 * 1024;

    internal Task<SystemOneDecisionResult> ExecutePublicAsync(string json, string requestId, CancellationToken cancellationToken)
    {
        var publicId = BailianSystemOneProtocol.ReadModel(json);
        var exposed = catalog.FindEnabledByPublicModelId(publicId);
        if (exposed is null)
            return Task.FromResult(new SystemOneDecisionResult(404, "model_not_found"));
        var mapping = exposed.DirectMapping;
        if (mapping is not { IsEnabled: true } || catalog.FindById(mapping.ProviderModelId) is not { IsEnabled: true } model)
            return Task.FromResult(new SystemOneDecisionResult(422, "systemone_requires_direct_model"));
        return ExecuteModelAsync(model, mapping.ResolveModelId(model), exposed.PublicModelId, json, requestId, cancellationToken);
    }

    internal Task<SystemOneDecisionResult> ExecuteInternalAsync(string modelId, string json, string requestId, CancellationToken cancellationToken)
    {
        if (catalog.FindById(modelId) is not { IsEnabled: true } model)
            return Task.FromResult(new SystemOneDecisionResult(404, "model_not_found"));
        var publicId = catalog.GetInternalModels().FirstOrDefault(exposed =>
            exposed.DirectMapping is { IsEnabled: true } mapping && mapping.ProviderModelId == model.Id &&
            mapping.ResolveModelId(model) == model.ModelId)?.PublicModelId ?? model.Id;
        return ExecuteModelAsync(model, model.ModelId, publicId, json, requestId, cancellationToken);
    }

    public Task<SystemOneDecisionResult> ProbeAsync(string providerId, string upstreamModelId, string? credentialId, CancellationToken cancellationToken)
    {
        if (catalog.FindProviderById(providerId) is not { IsEnabled: true } provider)
            return Task.FromResult(new SystemOneDecisionResult(404, "provider_not_found"));
        var model = catalog.GetAll().FirstOrDefault(model => model.ProviderId == providerId && model.ModelId == upstreamModelId);
        if (model is null)
            return Task.FromResult(new SystemOneDecisionResult(404, "systemone_probe_model_not_configured"));
        var json = JsonSerializer.Serialize(new
        {
            model = upstreamModelId,
            state = new { value = "blue" },
            questions = new { color = new { type = "choice", instructions = "Choose the color in value.", criteria = new { blue = "Blue", red = "Red" } } }
        });
        return SendAsync(provider, model, upstreamModelId, model.Id, json,
            "systemone-probe-" + Guid.NewGuid().ToString("N"), credentialId, cancellationToken);
    }

    private Task<SystemOneDecisionResult> ExecuteModelAsync(ProviderModel model, string upstreamModelId,
        string publicId, string json, string requestId, CancellationToken cancellationToken)
    {
        if (catalog.FindProviderById(model.ProviderId) is not { IsEnabled: true } provider)
            return Task.FromResult(new SystemOneDecisionResult(404, "provider_not_found"));
        return SendAsync(provider, model, upstreamModelId, publicId, json, requestId, null, cancellationToken);
    }

    private async Task<SystemOneDecisionResult> SendAsync(Provider provider, ProviderModel model, string upstreamModelId,
        string publicId, string json, string requestId, string? requiredCredentialId, CancellationToken cancellationToken)
    {
        var startedAt = DateTimeOffset.UtcNow;
        var watch = Stopwatch.StartNew();
        var attempts = new List<UsageAttempt>(2);
        var result = new SystemOneDecisionResult(502, "systemone_upstream_failed");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(Math.Clamp(provider.TimeoutSeconds ?? 30, 1, 300)));
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token, cancellationToken);
        try
        {
            if (provider.Kind != ProviderKind.OpenAiCompatibleApiKey || provider.Protocol != UpstreamProtocol.SystemOne ||
                model.ProtocolOverride is not (null or UpstreamProtocol.SystemOne) || !BailianSystemOneProtocol.IsEndpoint(provider.BaseUrl))
                return result = new(422, "systemone_route_unsupported");

            var payload = BailianSystemOneProtocol.BuildRequest(json, upstreamModelId);
            if (Encoding.UTF8.GetByteCount(payload) > MaximumRequestBytes)
                return result = new(413, "request_body_too_large");

            var admission = gate.TryAcquireAsync(provider.Id, provider.TestConcurrency, 8, linked.Token);
            if (admission is null) return result = new(429, "provider_queue_full");
            using var lease = await admission.ConfigureAwait(false);
            var credential = credentials.Select(provider, requiredCredentialId);
            if (!ProviderCredentialEndpoint.Matches(provider.BaseUrl, credential.EndpointBinding))
                return result = new(503, "provider_credential_binding_mismatch");
            var client = clients.GetClient(provider.NetworkOptions, ProviderHttpPurpose.Inference);
            var first = await SendOnceAsync(client, credential.ApiKey, credential.CredentialId).ConfigureAwait(false);
            if (first.StatusCode == 401 && credential.AllowsAuthenticationFailover && !linked.IsCancellationRequested &&
                credentials.SelectAlternative(provider, new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                    { credential.CredentialId! }, credential.CredentialId) is { } alternative)
                result = await SendOnceAsync(client, alternative.ApiKey, alternative.CredentialId).ConfigureAwait(false);
            else
                result = first;
            return result;

            async Task<SystemOneDecisionResult> SendOnceAsync(HttpClient http, string key, string? credentialId)
            {
                using var request = new HttpRequestMessage(HttpMethod.Post, provider.EndpointUri)
                {
                    Content = new StringContent(payload, Encoding.UTF8, "application/json")
                };
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
                var began = Stopwatch.GetTimestamp();
                var tokens = UsageTokens.Unknown;
                var send = new SystemOneDecisionResult(502, "systemone_upstream_failed");
                linked.Token.ThrowIfCancellationRequested();
                try
                {
                    using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, linked.Token).ConfigureAwait(false);
                    if ((int)response.StatusCode is >= 300 and < 400)
                        return send = new(502, "systemone_redirect_rejected");
                    if (!response.IsSuccessStatusCode)
                    {
                        var code = response.StatusCode == HttpStatusCode.TooManyRequests ? "systemone_rate_limited" : "systemone_upstream_rejected";
                        return send = new((int)response.StatusCode, code);
                    }
                    var body = await UpstreamResponseReader.ReadUtf8StringAsync(response.Content, linked.Token).ConfigureAwait(false);
                    tokens = BailianSystemOneProtocol.ReadUsage(body);
                    return send = BailianSystemOneProtocol.IsValidResponse(payload, body)
                        ? new((int)response.StatusCode, Body: body) : new(502, "systemone_invalid_response");
                }
                catch (OperationCanceledException) when (linked.IsCancellationRequested)
                {
                    send = CancellationResult(cancellationToken);
                    throw;
                }
                catch (UpstreamResponseTooLargeException) { return send = new(502, "systemone_response_too_large"); }
                catch (Exception exception) when (exception is HttpRequestException or IOException)
                { return send; }
                finally
                {
                    var pricing = model.Pricing is { } entry ? new ProviderModelPricing(entry.InputPerMillionTokens, null, null, null, entry.Currency) : null;
                    var price = pricing is null ? null : new UsagePriceSnapshot(pricing.InputPerMillionTokens, null, null, null, pricing.Currency);
                    var cost = CostCalculator.Calculate(tokens, pricing);
                    attempts.Add(new UsageAttempt(provider.Id, model.Id, upstreamModelId, send.StatusCode,
                        send.IsSuccess, send.StatusCode == 499, tokens, null, (long)Stopwatch.GetElapsedTime(began).TotalMilliseconds,
                        cost?.CalculatedCost, price, cost?.CostSource, FailureReason: send.ErrorCode, ProviderCredentialId: credentialId));
                }
            }
        }
        catch (OperationCanceledException) when (linked.IsCancellationRequested) { return result = CancellationResult(cancellationToken); }
        catch (ProviderCredentialUnavailableException exception) { return result = new(503, exception.Code); }
        catch (CryptographicException) { return result = new(503, "provider_credential_unavailable"); }
        catch (Exception exception) when (exception is JsonException or ArgumentException)
        { return result = new(400, "systemone_invalid_request"); }
        finally
        {
            var status = result.IsSuccess ? LogicalRequestStatus.Succeeded : result.StatusCode == 499 ? LogicalRequestStatus.Cancelled :
                attempts.Count == 0 ? LogicalRequestStatus.Rejected : LogicalRequestStatus.Failed;
            try
            {
                await ledger.RecordAsync(new UsageRecord(requestId, startedAt, publicId, false, result.StatusCode,
                    watch.ElapsedMilliseconds, attempts, status, DateTimeOffset.UtcNow), CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                logger.LogWarning("System One usage recording failed ({ErrorType}).", exception.GetType().Name);
            }
        }
    }

    private static SystemOneDecisionResult CancellationResult(CancellationToken caller) => caller.IsCancellationRequested
        ? new(499, "request_cancelled") : new(504, "systemone_timeout");
}
