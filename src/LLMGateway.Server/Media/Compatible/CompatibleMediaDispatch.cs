using System.Diagnostics;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using LLMGateway.Core;
using LLMGateway.Core.Usage;
using LLMGateway.Infrastructure.Persistence;
using LLMGateway.Providers;
using LLMGateway.Server.BailianSpecial;
using LLMGateway.Server.Testing;

namespace LLMGateway.Server.Media.Compatible;

internal interface ICompatibleMediaOutcome
{
    int Status { get; }
    string? Error { get; }
}

internal sealed class CompatibleMediaDispatch(GatewayRuntimeSnapshotStore snapshots,
    IStoredGatewayConfigurationRepository repository, ProviderCredentialSelector credentials,
    IProviderCredentialDispatchValidator dispatchValidator, IProviderHttpClientResolver clients,
    TestConcurrencyGate gate, IUsageLedger ledger)
{
    private readonly SemaphoreSlim _capacity = new(4, 4);
    private sealed record Route(string PublicModelId, Provider Provider, ProviderModel Model, Uri Endpoint);
    private sealed class DispatchRejectedException(int status, string code) : Exception(code)
    {
        public int Status { get; } = status;
    }

    internal sealed record Session(string Owner, string PublicModelId, Provider Provider, ProviderModel Model,
        ProviderCredentialSelection Credential, Uri Endpoint, CancellationToken Token,
        Func<HttpRequestMessage, Task<HttpResponseMessage>> SendAsync);

    internal string? ResolveOwner(GatewayAuthenticationPartition? partition)
        => SpecialApiLocalAccess.FindEnabledKey(snapshots.Current.LocalApiKeys, partition) is { } key
            ? Owner(partition!, key) : null;

    internal async Task<T> RunAsync<T>(string publicModelId, ModelType type, GatewayAuthenticationPartition? partition,
        CancellationToken caller, Func<int, string, T> error, Func<Session, Task<T>> execute,
        string? requiredCredentialId = null, UpstreamProtocol? requiredProtocol = null) where T : ICompatibleMediaOutcome
    {
        var initial = snapshots.Current;
        if (SpecialApiLocalAccess.FindEnabledKey(initial.LocalApiKeys, partition) is not { } authenticatedKey)
            return error(403, "media_access_denied");
        if (Resolve(initial.Catalog, publicModelId, type, requiredProtocol) is not { } route)
            return error(422, "media_model_unavailable");
        if (!_capacity.Wait(0)) return error(429, "media_capacity_exceeded");

        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(caller);
            deadline.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(route.Provider.TimeoutSeconds ?? 60, 1, 300)));
            var token = deadline.Token;
            var result = error(502, "media_upstream_failed");
            var watch = Stopwatch.StartNew();
            var start = DateTimeOffset.UtcNow;
            var attempted = false;
            ProviderCredentialSelection? credential = null;
            try
            {
                var admission = gate.TryAcquireAsync(route.Provider.Id, route.Provider.TestConcurrency, 8, token);
                if (admission is null) return result = error(429, "provider_queue_full");
                using var permit = await admission.ConfigureAwait(false);
                var selected = credentials.Select(route.Provider, requiredCredentialId);
                credential = selected;
                if (selected.ApiKey.StartsWith("sk-sp-", StringComparison.Ordinal) ||
                    !ProviderCredentialEndpoint.Matches(route.Provider.BaseUrl, selected.EndpointBinding))
                    return result = error(503, "media_provider_key_unavailable");

                using var client = clients.AcquireClient(route.Provider.NetworkOptions, ProviderHttpPurpose.SpecialTextInference);
                return result = await execute(new Session(Owner(partition!, authenticatedKey), route.PublicModelId,
                    route.Provider, route.Model, selected, route.Endpoint, token, SendAsync)).ConfigureAwait(false);

                async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request)
                {
                    if (attempted || !UsesConfiguredRoute(route.Endpoint, request, type, requiredProtocol))
                        throw new DispatchRejectedException(422, "media_route_mismatch");
                    var stored = await repository.LoadRuntimeSnapshotAsync([], token).ConfigureAwait(false);
                    var published = snapshots.Published;
                    if (!SpecialApiLocalAccess.IsSameEnabledKey(stored.LocalApiKeys, partition, authenticatedKey) ||
                        !SpecialApiLocalAccess.IsSameEnabledKey(published.LocalApiKeys, partition, authenticatedKey))
                        throw new DispatchRejectedException(403, "media_access_denied");
                    if (published.SourceConfigurationRevision != stored.ConfigurationRevision ||
                        Resolve(published.Catalog, publicModelId, type, requiredProtocol) is not { } latest || !Matches(route, latest))
                        throw new DispatchRejectedException(422, "media_model_unavailable");
                    if (!MatchesCredential(initial, stored, route.Provider, selected))
                        throw new DispatchRejectedException(503, "media_provider_key_unavailable");
                    var invalid = await dispatchValidator.ValidateAsync(route.Provider.Kind, route.Provider.Id, selected.CredentialId,
                        selected.ApiKey, route.Provider.BaseUrl, route.Provider.Protocol, selected.CredentialRevision, token).ConfigureAwait(false);
                    if (invalid is not null) throw new DispatchRejectedException(503, "media_provider_key_unavailable");

                    token.ThrowIfCancellationRequested();
                    request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", selected.ApiKey);
                    attempted = true;
                    return await client.Client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
                }
            }
            catch (DispatchRejectedException exception) { return result = error(exception.Status, exception.Message); }
            catch (OperationCanceledException) when (caller.IsCancellationRequested) { return result = error(499, "request_cancelled"); }
            catch (OperationCanceledException) when (deadline.IsCancellationRequested) { return result = error(504, "media_timeout"); }
            catch (Exception exception) when (exception is ProviderCredentialUnavailableException or CryptographicException)
            { return result = error(503, "media_provider_key_unavailable"); }
            catch (Exception exception) when (exception is HttpRequestException or IOException)
            { return result = error(502, "media_upstream_failed"); }
            catch (Exception) { return result = error(500, "media_internal_error"); }
            finally
            {
                if (attempted && credential is not null)
                {
                    try
                    {
                        var elapsed = watch.ElapsedMilliseconds;
                        var success = result.Status is >= 200 and < 300;
                        await ledger.RecordAsync(new UsageRecord(Guid.NewGuid().ToString("N"), start, route.PublicModelId,
                            false, result.Status, elapsed, [new UsageAttempt(route.Provider.Id, route.Model.Id, route.Model.ModelId,
                                result.Status, success, result.Status == 499, UsageTokens.Unknown, null, elapsed,
                                FailureReason: result.Error, ProviderCredentialId: credential.CredentialId)],
                            success ? LogicalRequestStatus.Succeeded : result.Status == 499 ? LogicalRequestStatus.Cancelled : LogicalRequestStatus.Failed,
                            DateTimeOffset.UtcNow), CancellationToken.None).ConfigureAwait(false);
                    }
                    catch { /* Usage is best effort and must not expose payloads. */ }
                }
            }
        }
        finally { _capacity.Release(); }
    }

    private static string Owner(GatewayAuthenticationPartition partition, StoredLocalApiKey key)
        => LocalApiKey.ComputeSecretHash(partition.Key + ":" + key.KeyHash);

    private static bool MatchesCredential(GatewayRuntimeSnapshot initial, StoredGatewaySnapshot stored, Provider provider,
        ProviderCredentialSelection selected)
    {
        if (!initial.Providers.TryGetValue(provider.Id, out var before) ||
            StoredCustomModelConnection.FindProvider(stored, provider.Id) is not { Enabled: true } now ||
            now.CredentialRevision != selected.CredentialRevision || before.CredentialStrategy != now.CredentialStrategy)
            return false;

        if (!selected.IsManagedKeySet)
            return now.CredentialStrategy == ProviderCredentialStrategy.LegacySingle &&
                now.PrimaryCredentialId == selected.CredentialId && now.ProtectedApiKey == before.ProtectedApiKey;

        var beforeKey = initial.ProviderCredentials.GetValueOrDefault(provider.Id, [])
            .FirstOrDefault(candidate => candidate.Id == selected.CredentialId);
        var nowKey = stored.ProviderCredentials?.FirstOrDefault(candidate => candidate.ProviderId == provider.Id &&
            candidate.Id == selected.CredentialId);
        return beforeKey is not null && nowKey is { Enabled: true } && nowKey.ProtectedApiKey == beforeKey.ProtectedApiKey &&
            nowKey.ProtocolBinding == provider.Protocol && ProviderCredentialEndpoint.Matches(nowKey.BaseUrlBinding, provider.BaseUrl);
    }

    private static Route? Resolve(GatewayCatalogSnapshot snapshot, string publicModelId, ModelType type, UpstreamProtocol? requiredProtocol)
    {
        if (publicModelId is not { Length: > 0 and <= 128 } || publicModelId != publicModelId.Trim() || publicModelId.Any(char.IsControl) ||
            snapshot.GetEnabledModels().FirstOrDefault(item => string.Equals(item.PublicModelId, publicModelId, StringComparison.OrdinalIgnoreCase))
                is not { DirectMapping: { IsEnabled: true } direct } exposed ||
            snapshot.FindById(direct.ProviderModelId) is not { IsEnabled: true } model ||
            model.ProtocolOverride is not { } operation ||
            (requiredProtocol ?? CompatibleModelProtocolPolicy.ProtocolFor(type)) != operation &&
                !(requiredProtocol is null && type == ModelType.ImageGeneration && operation == UpstreamProtocol.BailianCompatibleImages) ||
            (model.PrimaryModelType != type && !model.ModelTypes.Contains(type)) ||
            snapshot.FindProviderById(model.ProviderId) is not { IsEnabled: true } provider ||
            !SpecialModelEndpointPolicy.SupportsApiKeyDispatch(provider.Kind) ||
            !string.Equals(direct.ResolveModelId(model), model.ModelId, StringComparison.Ordinal)) return null;
        Uri? endpoint;
        if (VendorModelProtocols.Find(operation) is { } vendor)
        {
            if (vendor.Type != type || !VendorModelProtocols.TryResolve(vendor, provider.BaseUrl, out endpoint)) return null;
        }
        else if (operation != CompatibleModelProtocolPolicy.ProtocolFor(type) ||
                 !CompatibleModelProtocolPolicy.TryResolve(type, provider.BaseUrl, out endpoint)) return null;
        return new(exposed.PublicModelId, provider, model, endpoint!);
    }

    private static bool Matches(Route first, Route latest)
        => first.PublicModelId == latest.PublicModelId && first.Provider.Id == latest.Provider.Id &&
           first.Provider.BaseUrl == latest.Provider.BaseUrl && first.Provider.Protocol == latest.Provider.Protocol &&
           first.Provider.NetworkOptions == latest.Provider.NetworkOptions && first.Provider.TimeoutSeconds == latest.Provider.TimeoutSeconds &&
           first.Model.Id == latest.Model.Id && first.Model.ModelId == latest.Model.ModelId && first.Endpoint == latest.Endpoint;

    private static bool UsesConfiguredRoute(Uri endpoint, HttpRequestMessage request, ModelType type, UpstreamProtocol? protocol)
    {
        if (request.RequestUri is not { IsAbsoluteUri: true } target || target.Query.Length != 0 || target.Fragment.Length != 0 ||
            target.UserInfo.Length != 0 || !string.Equals(endpoint.GetLeftPart(UriPartial.Authority), target.GetLeftPart(UriPartial.Authority), StringComparison.Ordinal))
            return false;
        if (request.Method == HttpMethod.Post) return target.AbsolutePath == endpoint.AbsolutePath;
        if (type != ModelType.VideoGeneration || request.Method != HttpMethod.Get) return false;
        var prefix = protocol == UpstreamProtocol.BailianVideos
            ? endpoint.AbsolutePath[..^VendorModelProtocols.VideoPath.Length] + VendorModelProtocols.TaskPath
            : endpoint.AbsolutePath.TrimEnd('/') + "/";
        if (!target.AbsolutePath.StartsWith(prefix, StringComparison.Ordinal)) return false;
        var tail = target.AbsolutePath[prefix.Length..];
        var id = protocol != UpstreamProtocol.BailianVideos && tail.EndsWith("/content", StringComparison.Ordinal) ? tail[..^8] : tail;
        return id.Length is > 0 and <= 128 && id.All(static character => char.IsAsciiLetterOrDigit(character) || character is '_' or '-');
    }
}
