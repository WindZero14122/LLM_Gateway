using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using LLMGateway.Core;
using LLMGateway.Core.Usage;
using LLMGateway.Infrastructure.Persistence;
using LLMGateway.Providers;
using LLMGateway.Server.Testing;

namespace LLMGateway.Server.BailianSpecial;

internal sealed record TextSpecialResult(int Status, string? Error = null, byte[]? Body = null);

internal sealed class BailianSpecialTextService(
    GatewayRuntimeSnapshotStore snapshots, IStoredGatewayConfigurationRepository repository,
    ProviderCredentialSelector credentials, IProviderCredentialDispatchValidator dispatchValidator,
    IProviderHttpClientResolver clients, TestConcurrencyGate gate, IUsageLedger ledger)
{
    private sealed record Route(Provider Provider, ProviderModel Model, string PublicModelId, Uri Endpoint, bool IsBailian,
        bool IsConfiguredCompatible = false);

    internal async Task<TextSpecialResult> ExecuteAsync(TextSpecialRequest request, bool bailianWire,
        GatewayAuthenticationPartition? partition, CancellationToken cancellationToken)
    {
        var snapshot = snapshots.Current;
        if (SpecialApiLocalAccess.FindEnabledKey(snapshot.LocalApiKeys, partition) is not { } authenticatedKey)
            return new(403, "special_api_access_denied");
        if (ResolveRoute(snapshot.Catalog, request, bailianWire) is not { } route)
            return new(422, "special_api_model_unavailable");

        if (route.IsBailian && request.Operation == ModelType.Embedding)
        {
            if (request.ItemCount > 10) return new(400, "special_api_input_batch_too_large");
            if (request.Dimensions is { } size && size is not (64 or 128 or 256 or 512 or 768 or 1024 or 1536 or 2048))
                return new(400, "special_api_dimension_unsupported");
        }

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(route.Provider.TimeoutSeconds ?? 60, 1, 300)));
        var token = deadline.Token;
        try
        {
            var admission = gate.TryAcquireAsync(route.Provider.Id, route.Provider.TestConcurrency, 8, token);
            if (admission is null) return new(429, "provider_queue_full");
            using var lease = await admission.ConfigureAwait(false);
            var credential = credentials.Select(route.Provider);
            if (!AcceptsCredential(route, credential))
                return new(503, "special_api_provider_key_unavailable");

            var invalid = await dispatchValidator.ValidateAsync(route.Provider.Kind, route.Provider.Id, credential.CredentialId,
                credential.ApiKey, route.Provider.BaseUrl, route.Provider.Protocol, credential.CredentialRevision, token).ConfigureAwait(false);
            if (invalid is not null) return new(503, "special_api_provider_key_unavailable");
            // The published runtime can lag a persisted edit. Match the original route and authenticated
            // key against the stored state as well as the latest published routing/runtime options.
            var networkSettings = CommandCodeProviderIdentity.IsCommandCode(route.Provider.Kind, route.Provider.BaseUrl)
                ? new[] { ProviderNetworkSettings.Key(route.Provider.Id) } : [];
            var stored = await repository.LoadRuntimeSnapshotAsync(networkSettings, token).ConfigureAwait(false);
            var published = snapshots.Published;
            if (!SpecialApiLocalAccess.IsSameEnabledKey(stored.LocalApiKeys, partition, authenticatedKey) ||
                !SpecialApiLocalAccess.IsSameEnabledKey(published.LocalApiKeys, partition, authenticatedKey))
                return new(403, "special_api_access_denied");
            if (ResolveRoute(published.Catalog, request, bailianWire) is not { } fresh ||
                !SameRoute(route, fresh) ||
                (route.IsConfiguredCompatible ? stored.ConfigurationRevision != published.SourceConfigurationRevision
                    : !MatchesStoredRoute(stored, route, request.Operation)) ||
                !MatchesStoredCredential(stored, snapshot, route.Provider, credential))
                return new(422, "special_api_model_unavailable");

            return await SendAsync(request with { PublicModel = route.PublicModelId }, route, credential, token, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { return new(499, "request_cancelled"); }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested) { return new(504, "special_api_timeout"); }
        catch (Exception exception) when (exception is ProviderCredentialUnavailableException or CryptographicException or FormatException or ArgumentException)
        {
            return new(503, "special_api_provider_key_unavailable");
        }
    }

    private static bool SameRoute(Route original, Route fresh)
        => string.Equals(original.PublicModelId, fresh.PublicModelId, StringComparison.Ordinal) &&
           string.Equals(original.Provider.Id, fresh.Provider.Id, StringComparison.Ordinal) &&
           string.Equals(original.Model.Id, fresh.Model.Id, StringComparison.Ordinal) &&
           string.Equals(original.Model.ModelId, fresh.Model.ModelId, StringComparison.Ordinal) &&
           string.Equals(original.Provider.BaseUrl, fresh.Provider.BaseUrl, StringComparison.Ordinal) &&
           original.Provider.Kind == fresh.Provider.Kind &&
           original.Provider.Protocol == fresh.Provider.Protocol &&
           original.Provider.NetworkOptions == fresh.Provider.NetworkOptions &&
           original.Endpoint.AbsoluteUri == fresh.Endpoint.AbsoluteUri &&
           original.IsBailian == fresh.IsBailian && original.IsConfiguredCompatible == fresh.IsConfiguredCompatible;

    private static bool MatchesStoredRoute(StoredGatewaySnapshot snapshot, Route route, ModelType operation)
    {
        var exposed = snapshot.ExposedModels.Where(candidate => candidate.Enabled &&
            string.Equals(candidate.PublicModelId, route.PublicModelId, StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
        if (exposed.Length != 1 ||
            !string.Equals(exposed[0].PublicModelId, route.PublicModelId, StringComparison.Ordinal) ||
            !string.Equals(exposed[0].Kind, nameof(ExposedModelKind.Direct), StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(exposed[0].DirectProviderModelId, route.Model.Id, StringComparison.OrdinalIgnoreCase))
            return false;
        var model = snapshot.ProviderModels.FirstOrDefault(candidate => candidate.Id == route.Model.Id);
        if (model is not { Enabled: true } ||
            !string.Equals(model.ProviderId, route.Provider.Id, StringComparison.Ordinal) ||
            !string.Equals(model.UpstreamModelId, route.Model.ModelId, StringComparison.Ordinal) ||
            (model.PrimaryModelType != operation && !GatewayConfigurationJson.DeserializeModelTypes(model.ModelTypesJson).Contains(operation)))
            return false;
        var provider = snapshot.Providers.FirstOrDefault(candidate => candidate.Id == route.Provider.Id);
        return provider is { Enabled: true } &&
            provider.Kind == route.Provider.Kind &&
            (provider.Protocol ?? UpstreamProtocol.ChatCompletions) == route.Provider.Protocol &&
            (model.Protocol ?? provider.Protocol ?? UpstreamProtocol.ChatCompletions) == UpstreamProtocol.ChatCompletions &&
            Uri.TryCreate(provider.BaseUrl, UriKind.Absolute, out var currentEndpoint) &&
            string.Equals(currentEndpoint.AbsoluteUri, route.Provider.EndpointUri.AbsoluteUri, StringComparison.Ordinal) &&
            (!CommandCodeProviderIdentity.IsCommandCode(provider.Kind, provider.BaseUrl) ||
             ProviderNetworkSettings.Deserialize(snapshot.AppSettings?.GetValueOrDefault(ProviderNetworkSettings.Key(provider.Id))) ==
                route.Provider.NetworkOptions);
    }

    private static bool MatchesStoredCredential(StoredGatewaySnapshot stored, GatewayRuntimeSnapshot initial,
        Provider route, ProviderCredentialSelection credential)
    {
        if (!initial.Providers.TryGetValue(route.Id, out var before) ||
            StoredCustomModelConnection.FindProvider(stored, route.Id) is not { } now ||
            now.CredentialRevision != credential.CredentialRevision ||
            now.CredentialStrategy != before.CredentialStrategy)
            return false;
        if (!credential.IsManagedKeySet)
            return now.CredentialStrategy == ProviderCredentialStrategy.LegacySingle &&
                now.PrimaryCredentialId == credential.CredentialId && now.ProtectedApiKey == before.ProtectedApiKey;

        var previous = initial.ProviderCredentials.GetValueOrDefault(route.Id, []).FirstOrDefault(entry => entry.Id == credential.CredentialId);
        var current = stored.ProviderCredentials?.FirstOrDefault(entry => entry.ProviderId == route.Id && entry.Id == credential.CredentialId);
        return previous is not null && current is { Enabled: true } &&
            current.ProtectedApiKey == previous.ProtectedApiKey &&
            current.ProtocolBinding == route.Protocol &&
            ProviderCredentialEndpoint.Matches(current.BaseUrlBinding, route.BaseUrl);
    }

    // Compatibility for the old desktop dialog only. Requests are never authorized by a stored grant.
    internal static bool MatchesConfiguredGrant(GatewayRuntimeConfiguration runtime, GatewayRuntimeSnapshot snapshot,
        SpecialApiModelGrant grant, ModelType type)
    {
        var request = new TextSpecialRequest(grant.PublicModelId, type, 1, default);
        var route = ResolveRoute(snapshot.Catalog, request, bailianWire: false) ??
                    ResolveRoute(snapshot.Catalog, request, bailianWire: true);
        if (route is null || !string.Equals(route.Provider.Id, grant.ProviderId, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(route.Model.Id, grant.ProviderModelId, StringComparison.OrdinalIgnoreCase)) return false;
        try
        {
            var credential = runtime.SelectProviderCredential(route.Provider.Id, expectedRoute: route.Provider);
            return AcceptsCredential(route, credential);
        }
        catch (Exception exception) when (exception is ProviderCredentialUnavailableException or CryptographicException or FormatException or ArgumentException)
        {
            return false;
        }
    }

    private static bool AcceptsCredential(Route route, ProviderCredentialSelection credential)
        => ProviderCredentialEndpoint.Matches(route.Provider.BaseUrl, credential.EndpointBinding) &&
           !credential.ApiKey.StartsWith("sk-sp-", StringComparison.Ordinal) &&
           (!route.IsBailian || BailianMediaProvider.AcceptsApiKey(ProviderKind.BailianPayAsYouGo, credential.ApiKey));

    private static Route? ResolveRoute(GatewayCatalogSnapshot snapshot, TextSpecialRequest request, bool bailianWire)
    {
        if (!bailianWire && request.PublicModel is { Length: > 0 and <= 128 } id &&
            !id.Any(char.IsControl) && id == id.Trim() &&
            snapshot.GetEnabledModels().FirstOrDefault(candidate =>
                string.Equals(candidate.PublicModelId, id, StringComparison.OrdinalIgnoreCase)) is { DirectMapping: { IsEnabled: true } direct } exposed &&
            snapshot.FindById(direct.ProviderModelId) is { IsEnabled: true } configured &&
            configured.ProtocolOverride == CompatibleModelProtocolPolicy.ProtocolFor(request.Operation) &&
            (configured.PrimaryModelType == request.Operation || configured.ModelTypes.Contains(request.Operation)) &&
            snapshot.FindProviderById(configured.ProviderId) is { IsEnabled: true } compatible &&
            SpecialModelEndpointPolicy.SupportsApiKeyDispatch(compatible.Kind) &&
            string.Equals(direct.ResolveModelId(configured), configured.ModelId, StringComparison.Ordinal) &&
            CompatibleModelProtocolPolicy.TryResolve(request.Operation, compatible.BaseUrl, out var compatibleEndpoint))
            return new(compatible, configured, exposed.PublicModelId, compatibleEndpoint!, false, true);

        // Do not turn implicit slugs, Codex aliases, race pools or a retired mapping into a paid route.
        if (!SpecialApiLocalAccess.IsCanonicalId(request.PublicModel)) return null;
        var candidates = snapshot.ExposedModels.Where(candidate => candidate.IsEnabled &&
            string.Equals(candidate.PublicModelId, request.PublicModel, StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
        if (candidates.Length != 1 || candidates[0].DirectMapping is not { IsEnabled: true } mapping ||
            snapshot.FindById(mapping.ProviderModelId) is not { IsEnabled: true } model ||
            snapshot.FindProviderById(model.ProviderId) is not { IsEnabled: true, Kind: ProviderKind.OpenAiCompatibleApiKey } provider ||
            !SpecialApiLocalAccess.IsCanonicalId(provider.Id) || !SpecialApiLocalAccess.IsCanonicalId(model.Id) ||
            (model.PrimaryModelType != request.Operation && !model.ModelTypes.Contains(request.Operation)) ||
            (model.ProtocolOverride ?? provider.Protocol) != UpstreamProtocol.ChatCompletions ||
            (provider.Protocol != UpstreamProtocol.ChatCompletions && provider.Protocol != UpstreamProtocol.Responses) ||
            !string.Equals(mapping.ResolveModelId(model), model.ModelId, StringComparison.Ordinal))
            return null;

        var uri = provider.EndpointUri;
        var isBailian = BailianSpecialTextCatalog.IsBailianHost(uri);
        if (isBailian != bailianWire) return null;
        if (isBailian)
            return BailianSpecialTextCatalog.TryResolve(provider.BaseUrl, model.ModelId, request.Operation, out _, out var endpoint)
                ? new(provider, model, candidates[0].PublicModelId, endpoint!, true) : null;

        // An explicit generic compatible embedding route is distinct from native Bailian billing.
        if (request.Operation != ModelType.Embedding || !BailianSpecialTextCatalog.IsGenericEmbeddingEndpoint(uri))
            return null;
        return new(provider, model, candidates[0].PublicModelId, ProviderUpstreamRequestFactory.EmbeddingsEndpoint(provider), false);
    }

    private async Task<TextSpecialResult> SendAsync(TextSpecialRequest request, Route route,
        ProviderCredentialSelection credential, CancellationToken token, CancellationToken caller)
    {
        token.ThrowIfCancellationRequested();
        using var client = clients.AcquireClient(route.Provider.NetworkOptions, ProviderHttpPurpose.SpecialTextInference);
        using var outgoing = new HttpRequestMessage(HttpMethod.Post, route.Endpoint)
        {
            Content = new ByteArrayContent(request.WithUpstreamModel(route.Model.ModelId))
        };
        outgoing.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        outgoing.Headers.Authorization = new AuthenticationHeaderValue("Bearer", credential.ApiKey);
        outgoing.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        var began = DateTimeOffset.UtcNow;
        var watch = Stopwatch.StartNew();
        var tokens = UsageTokens.Unknown;
        var result = new TextSpecialResult(502, "special_api_upstream_rejected");
        try
        {
            using var incoming = await client.Client.SendAsync(outgoing, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
            if ((int)incoming.StatusCode is >= 300 and < 400)
                return result = new(502, "special_api_redirect_rejected");
            if (incoming.StatusCode == HttpStatusCode.TooManyRequests)
                return result = new(429, "special_api_upstream_rate_limited");
            if (!incoming.IsSuccessStatusCode) return result;
            var response = await ReadResponseAsync(incoming.Content, token).ConfigureAwait(false);
            using var document = JsonDocument.Parse(response, new JsonDocumentOptions { MaxDepth = 8 });
            return result = BailianSpecialTextWire.TryValidateResponse(document.RootElement, request, credential.ApiKey, out tokens,
                genericRerank: request.Operation == ModelType.Rerank && !route.IsBailian)
                ? new(200, Body: response) : new(502, "special_api_invalid_response");
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            return result = caller.IsCancellationRequested ? new(499, "request_cancelled") : new(504, "special_api_timeout");
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException or UpstreamResponseTooLargeException)
        {
            return result = new(502, "special_api_invalid_response");
        }
        catch (Exception exception) when (exception is HttpRequestException or IOException)
        {
            return result;
        }
        finally
        {
            var elapsed = watch.ElapsedMilliseconds;
            try
            {
                await ledger.RecordAsync(new UsageRecord(Guid.NewGuid().ToString("N"), began, route.PublicModelId,
                    false, result.Status, elapsed, [new UsageAttempt(route.Provider.Id, route.Model.Id, route.Model.ModelId,
                        result.Status, result.Status == 200, result.Status == 499, tokens, null, elapsed,
                        FailureReason: result.Error, ProviderCredentialId: credential.CredentialId)],
                    result.Status == 200 ? LogicalRequestStatus.Succeeded : result.Status == 499
                        ? LogicalRequestStatus.Cancelled : LogicalRequestStatus.Failed, DateTimeOffset.UtcNow),
                    CancellationToken.None).ConfigureAwait(false);
            }
            catch { /* Ledger is best effort; never expose request text, vectors or upstream credentials. */ }
        }
    }

    private static async Task<byte[]> ReadResponseAsync(HttpContent content, CancellationToken cancellationToken)
    {
        if (content.Headers.ContentLength is > BailianSpecialTextWire.MaximumResponseBytes)
            throw new UpstreamResponseTooLargeException();
        await using var source = await content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var target = new MemoryStream();
        var buffer = new byte[32 * 1024];
        for (int count; (count = await source.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) != 0;)
        {
            if (target.Length + count > BailianSpecialTextWire.MaximumResponseBytes) throw new UpstreamResponseTooLargeException();
            target.Write(buffer, 0, count);
        }
        return target.ToArray();
    }
}
