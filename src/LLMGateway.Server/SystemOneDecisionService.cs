using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using LLMGateway.Core;
using LLMGateway.Core.Inspirations;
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
    ILogger<SystemOneDecisionService> logger,
    IProviderCredentialDispatchValidator? credentialDispatchValidator = null)
{
    internal const int MaximumRequestBytes = 20 * 1024 * 1024;
    private readonly IProviderCredentialDispatchValidator? _credentialDispatchValidator = credentialDispatchValidator;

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
        var protocol = model.ProtocolOverride ?? provider.Protocol;
        if (protocol == UpstreamProtocol.OpenAiDecisions)
        {
            var decisionJson = JsonSerializer.Serialize(new
            {
                model = upstreamModelId,
                state = new { value = "blue" },
                questions = new
                {
                    color = new
                    {
                        type = "choice",
                        instructions = "Choose the color in value.",
                        criteria = new { blue = "Blue", red = "Red" }
                    }
                }
            });
            return SendAsync(provider, model, upstreamModelId, model.Id, decisionJson,
                "systemone-probe-" + Guid.NewGuid().ToString("N"), credentialId, cancellationToken);
        }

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
            if (!SpecialModelEndpointPolicy.SupportsApiKeyDispatch(provider.Kind))
                return result = new(422, "systemone_route_unsupported");

            var protocol = model.ProtocolOverride ?? provider.Protocol;
            if (!DecisionModelProtocolPolicy.IsSupported(protocol))
                return result = new(422, "decision_protocol_unsupported");
            Uri? systemOneEndpoint = null;
            var isSystemOne = protocol is UpstreamProtocol.SystemOne or UpstreamProtocol.CompatibleSystemOne;
            if (isSystemOne &&
                (!DecisionModelProtocolPolicy.TryResolveSystemOneEndpoint(provider.BaseUrl,
                     allowVersionBase: model.ProtocolOverride == UpstreamProtocol.CompatibleSystemOne,
                     out systemOneEndpoint) ||
                 (!BailianSystemOneProtocol.IsEndpoint(provider.BaseUrl) &&
                  !DecisionModelProtocolPolicy.IsDecisionModel(model.ModelTypes, model.PrimaryModelType))))
                return result = new(422, "systemone_route_unsupported");
            if (protocol == UpstreamProtocol.OpenAiDecisions &&
                !SpecialModelEndpointPolicy.TryReadBaseUrl(provider.BaseUrl, out _))
                return result = new(422, "decision_endpoint_mismatch");

            string payload;
            if (isSystemOne)
            {
                try
                {
                    payload = BailianSystemOneProtocol.BuildRequest(json, upstreamModelId);
                }
                catch (ArgumentException exception) when (exception.ParamName == "questions")
                {
                    return result = new(422, "decision_question_type_unsupported");
                }
            }
            else
            {
                try
                {
                    var systemOneRequest = BailianSystemOneProtocol.BuildRequest(json, upstreamModelId);
                    payload = InspirationPriorityDecisionRequestBuilder.BuildOpenAiDecisionsJson(systemOneRequest, upstreamModelId);
                }
                catch (NotSupportedException)
                {
                    return result = new(422, "decision_question_type_unsupported");
                }
            }
            if (Encoding.UTF8.GetByteCount(payload) > MaximumRequestBytes)
                return result = new(413, "request_body_too_large");

            var admission = gate.TryAcquireAsync(provider.Id, provider.TestConcurrency, 8, linked.Token);
            if (admission is null) return result = new(429, "provider_queue_full");
            using var lease = await admission.ConfigureAwait(false);
            var credential = credentials.Select(provider, requiredCredentialId);
            if (!ProviderCredentialEndpoint.Matches(provider.BaseUrl, credential.EndpointBinding))
                return result = new(503, "provider_credential_binding_mismatch");
            if (isSystemOne && !BailianSystemOneProtocol.IsEndpoint(provider.BaseUrl) &&
                credential.ApiKey.StartsWith("sk-sp-", StringComparison.Ordinal))
                return result = new(503, "provider_credential_binding_mismatch");
            using var clientLease = clients.AcquireClient(provider.NetworkOptions, ProviderHttpPurpose.SpecialTextInference);
            var client = clientLease.Client;
            var endpoint = protocol == UpstreamProtocol.OpenAiDecisions
                ? ProviderUpstreamRequestFactory.DecisionsEndpoint(provider)
                : systemOneEndpoint!;
            var first = await SendOnceAsync(client, endpoint, credential.ApiKey, credential.CredentialId, credential.CredentialRevision).ConfigureAwait(false);
            if (first.StatusCode == 401 && credential.AllowsAuthenticationFailover && !linked.IsCancellationRequested &&
                credentials.SelectAlternative(provider, new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                    { credential.CredentialId! }, credential.CredentialId) is { } alternative)
                result = await SendOnceAsync(client, endpoint, alternative.ApiKey, alternative.CredentialId, credential.CredentialRevision).ConfigureAwait(false);
            else
                result = first;
            return result;

            async Task<SystemOneDecisionResult> SendOnceAsync(
                HttpClient http, Uri endpoint, string key, string? credentialId, int credentialRevision)
            {
                if (_credentialDispatchValidator is not null)
                {
                    var invalidCode = await _credentialDispatchValidator.ValidateAsync(
                        provider.Kind, provider.Id, credentialId, key, provider.BaseUrl, provider.Protocol,
                        credentialRevision, linked.Token).ConfigureAwait(false);
                    if (invalidCode is not null) return new(503, invalidCode);
                }

                using var request = new HttpRequestMessage(HttpMethod.Post, endpoint)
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
                    bool valid;
                    try
                    {
                        if (isSystemOne && !BailianSystemOneProtocol.IsEndpoint(provider.BaseUrl))
                        {
                            using var responseJson = JsonDocument.Parse(body);
                            if (!BailianSpecial.BailianSpecialTextWire.HasUnambiguousSafeJson(responseJson.RootElement, key))
                                return send = new(502, "systemone_invalid_response");
                        }
                        tokens = protocol == UpstreamProtocol.OpenAiDecisions
                            ? ParseOpenAiDecisionUsage(body)
                            : BailianSystemOneProtocol.ReadUsage(body);
                        valid = protocol == UpstreamProtocol.OpenAiDecisions
                            ? InspirationPriorityDecisionRequestBuilder.IsValidOpenAiDecisionsResponse(payload, body)
                            : BailianSystemOneProtocol.IsValidResponse(payload, body);
                    }
                    catch (JsonException)
                    {
                        return send = new(502, "systemone_invalid_response");
                    }
                    return send = valid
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
        catch (ProviderCredentialDispatchException exception) { return result = new(503, exception.Code); }
        catch (CryptographicException) { return result = new(503, "provider_credential_unavailable"); }
        catch (Exception exception)
        {
            logger.LogError(exception, "System One request failed inside the gateway request={RequestId}", requestId);
            return result = new(500, "gateway_internal_error");
        }
        finally
        {
            var status = result.IsSuccess ? LogicalRequestStatus.Succeeded : result.StatusCode == 499 ? LogicalRequestStatus.Cancelled :
                result.StatusCode == 500 ? LogicalRequestStatus.Failed :
                attempts.Count == 0 ? LogicalRequestStatus.Rejected : LogicalRequestStatus.Failed;
            IReadOnlyList<UsageAttempt> usageAttempts = attempts;
            try
            {
                await ledger.RecordAsync(new UsageRecord(requestId, startedAt, publicId, false, result.StatusCode,
                    watch.ElapsedMilliseconds, usageAttempts, status, DateTimeOffset.UtcNow), CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                logger.LogWarning("System One usage recording failed ({ErrorType}).", exception.GetType().Name);
            }
        }
    }

    private static SystemOneDecisionResult CancellationResult(CancellationToken caller) => caller.IsCancellationRequested
        ? new(499, "request_cancelled") : new(504, "upstream_timeout");

    private static UsageTokens ParseOpenAiDecisionUsage(string body)
    {
        var (input, output) = InspirationPriorityDecisionRequestBuilder.ParseReportedUsage(body);
        return new UsageTokens(input, null, null, output, null,
            input is { } i && output is { } o ? i + o : null);
    }
}
