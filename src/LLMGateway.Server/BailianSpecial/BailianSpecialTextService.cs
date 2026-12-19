using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using LLMGateway.Core;
using LLMGateway.Core.Usage;
using LLMGateway.Providers;
using LLMGateway.Server.Testing;

namespace LLMGateway.Server.BailianSpecial;

internal sealed record TextSpecialResult(int Status, string? Error = null, byte[]? Body = null);

internal sealed class BailianSpecialTextService(
    GatewayRuntimeSnapshotStore snapshots, SpecialApiAccess access,
    ProviderCredentialSelector credentials, IProviderCredentialDispatchValidator dispatchValidator,
    IProviderHttpClientResolver clients, TestConcurrencyGate gate, IUsageLedger ledger)
{
    private sealed record Route(Provider Provider, ProviderModel Model, string PublicModelId, Uri Endpoint, bool IsBailian);

    internal async Task<TextSpecialResult> ExecuteAsync(TextSpecialRequest request, string operation, bool bailianWire,
        GatewayAuthenticationPartition? partition, CancellationToken cancellationToken)
    {
        var grant = await access.ResolveModelGrantAsync(partition, operation, request.PublicModel, cancellationToken).ConfigureAwait(false);
        if (grant is null) return new(403, "special_api_access_denied");
        if (ResolveRoute(snapshots.Current.Catalog, request, grant, bailianWire) is not { } route)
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
            var freshGrant = await access.ResolveModelGrantAsync(partition, operation, request.PublicModel, token).ConfigureAwait(false);
            var published = snapshots.Published;
            if (freshGrant != grant || !published.LocalApiKeys.Any(key =>
                    key.Enabled && string.Equals(key.Id, grant.LocalKeyId, StringComparison.Ordinal)))
                return new(403, "special_api_access_denied");
            if (ResolveRoute(published.Catalog, request, grant, bailianWire) is not { } fresh ||
                fresh.Endpoint != route.Endpoint || fresh.Model.ModelId != route.Model.ModelId ||
                !string.Equals(fresh.Provider.BaseUrl, route.Provider.BaseUrl, StringComparison.Ordinal) ||
                fresh.Provider.Protocol != route.Provider.Protocol)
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

    internal static bool MatchesConfiguredGrant(GatewayRuntimeConfiguration runtime, GatewayRuntimeSnapshot snapshot,
        SpecialApiModelGrant grant, ModelType type)
    {
        var request = new TextSpecialRequest(grant.PublicModelId, type, 1, default);
        var route = ResolveRoute(snapshot.Catalog, request, grant, bailianWire: false) ??
                    ResolveRoute(snapshot.Catalog, request, grant, bailianWire: true);
        if (route is null) return false;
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

    private static Route? ResolveRoute(GatewayCatalogSnapshot snapshot, TextSpecialRequest request, SpecialApiModelGrant grant, bool bailianWire)
    {
        // Do not turn implicit slugs, Codex aliases, race pools or a retired mapping into a paid route.
        var exposed = snapshot.ExposedModels.SingleOrDefault(candidate => candidate.IsEnabled &&
            string.Equals(candidate.PublicModelId, request.PublicModel, StringComparison.OrdinalIgnoreCase));
        if (exposed?.DirectMapping is not { IsEnabled: true } mapping ||
            snapshot.FindById(mapping.ProviderModelId) is not { IsEnabled: true } model ||
            snapshot.FindProviderById(model.ProviderId) is not { IsEnabled: true, Kind: ProviderKind.OpenAiCompatibleApiKey } provider ||
            !SpecialApiAccess.MatchesModel(grant, exposed.PublicModelId, provider.Id, model.Id) ||
            (model.PrimaryModelType != request.Operation && !model.ModelTypes.Contains(request.Operation)) ||
            (model.ProtocolOverride ?? provider.Protocol) != UpstreamProtocol.ChatCompletions ||
            (provider.Protocol != UpstreamProtocol.ChatCompletions && provider.Protocol != UpstreamProtocol.Responses) ||
            !string.Equals(mapping.ResolveModelId(model), model.ModelId, StringComparison.Ordinal))
            return null;

        var uri = provider.EndpointUri;
        var host = uri.IdnHost;
        var isBailian = host.EndsWith(".aliyuncs.com", StringComparison.OrdinalIgnoreCase) &&
            (host.StartsWith("dashscope", StringComparison.OrdinalIgnoreCase) ||
             host.Contains(".maas.", StringComparison.OrdinalIgnoreCase));
        if (isBailian != bailianWire) return null;
        if (isBailian)
            return BailianSpecialTextCatalog.TryResolve(provider.BaseUrl, model.ModelId, request.Operation, out _, out var endpoint)
                ? new(provider, model, exposed.PublicModelId, endpoint!, true) : null;

        // An explicit generic compatible embedding route is distinct from native Bailian billing.
        if (request.Operation != ModelType.Embedding || uri.Host.Length == 0 ||
            (uri.Scheme != Uri.UriSchemeHttps && !(uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback)) ||
            uri.UserInfo.Length != 0 || uri.Query.Length != 0 || uri.Fragment.Length != 0)
            return null;
        var path = uri.AbsolutePath.TrimEnd('/');
        if (!path.EndsWith("/v1", StringComparison.Ordinal) &&
            !path.EndsWith("/v1/embeddings", StringComparison.Ordinal)) return null;
        return new(provider, model, exposed.PublicModelId, ProviderUpstreamRequestFactory.EmbeddingsEndpoint(provider), false);
    }

    private async Task<TextSpecialResult> SendAsync(TextSpecialRequest request, Route route,
        ProviderCredentialSelection credential, CancellationToken token, CancellationToken caller)
    {
        token.ThrowIfCancellationRequested();
        using var client = clients.AcquireClient(route.Provider.NetworkOptions, ProviderHttpPurpose.Inference);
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
            return result = BailianSpecialTextWire.TryValidateResponse(document.RootElement, request, credential.ApiKey, out tokens)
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
