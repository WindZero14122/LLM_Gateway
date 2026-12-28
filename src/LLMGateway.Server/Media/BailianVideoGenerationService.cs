using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using LLMGateway.Core;
using LLMGateway.Core.Usage;
using LLMGateway.Infrastructure.Persistence;
using LLMGateway.Providers;

namespace LLMGateway.Server.Media;

internal sealed record VideoGenerationResult(int Status, string? Error = null, string? JobId = null,
    string? State = null, string? VideoUrl = null, double? DurationSeconds = null, int? Fps = null);

internal sealed class BailianVideoGenerationService(
    GatewayRuntimeConfiguration runtime, IHttpClientFactory clients, IUsageLedger ledger,
    IProviderCredentialDispatchValidator dispatchValidator, BailianVideoJobs jobs,
    ILogger<BailianVideoGenerationService> logger)
{
    internal const string HttpClientName = "BailianTokenPlanVideoGeneration";
    internal readonly SemaphoreSlim Submissions = new(2, 2);
    internal readonly SemaphoreSlim Queries = new(4, 4);

    private sealed record WireResult(int Status, string? Error = null, string? TaskId = null,
        string? State = null, string? VideoUrl = null, double? DurationSeconds = null, int? Fps = null);

    internal async Task<VideoGenerationResult> SubmitAsync(string owner, string providerId, string prompt,
        string ratio, CancellationToken cancellationToken, string? providerModelId = null)
    {
        var snapshot = runtime.CurrentSnapshot;
        var (provider, credential, model, rejection) = Resolve(snapshot, providerId, providerModelId);
        if (rejection is not null) return rejection;
        if (provider is null || credential is not { } selected) return new(503, "bailian_token_plan_key_required");
        var id = jobs.Reserve(owner, Bind(provider.Id, selected, model?.Id), DateTimeOffset.UtcNow);
        if (id is null) return new(429, "video_generation_job_store_full");

        var published = false;
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post,
                BailianNativeModelCatalog.VideoGeneration.TokenPlanEndpoint)
            {
                Content = JsonContent.Create(new
                {
                    model = BailianNativeModelCatalog.VideoGeneration.UpstreamModelId,
                    input = new { prompt },
                    parameters = new { resolution = "720P", ratio, duration = 5, audio = false, prompt_extend = false }
                })
            };
            request.Headers.Add("X-DashScope-Async", "enable");
            var wire = await SendAsync(snapshot, provider, selected, request, null, cancellationToken, model?.Id).ConfigureAwait(false);
            if (wire.Status != 200) return new(wire.Status, wire.Error);

            jobs.Publish(id, wire.TaskId!, DateTimeOffset.UtcNow);
            published = true;
            return new(202, JobId: id, State: wire.State);
        }
        finally
        {
            if (!published) jobs.Abandon(id);
        }
    }

    internal async Task<VideoGenerationResult> PollAsync(string owner, string jobId, CancellationToken cancellationToken)
    {
        var (status, lookup) = jobs.BeginPoll(jobId, owner, DateTimeOffset.UtcNow);
        if (lookup is null)
            return status == 404 ? new(404, "video_generation_job_not_found") : new(429, "video_generation_query_too_soon");
        try
        {
            var snapshot = runtime.CurrentSnapshot;
            var (provider, credential, _, rejection) = Resolve(snapshot, lookup.Binding.ProviderId, lookup.Binding.ProviderModelId);
            // An old implicit job remains on the same fixed upstream model after a valid row is added.
            // Never replace its stored binding or let the caller supply another model/credential.
            if (rejection is not null || provider is null || credential is not { } selected ||
                Bind(provider.Id, selected, lookup.Binding.ProviderModelId) != lookup.Binding)
                return new(409, "video_generation_provider_changed");

            using var request = new HttpRequestMessage(HttpMethod.Get,
                BailianMediaProvider.TokenPlanBaseUrl + BailianMediaProvider.VideoTaskPath + lookup.UpstreamTaskId);
            var wire = await SendAsync(snapshot, provider, selected, request, lookup.UpstreamTaskId, cancellationToken)
                .ConfigureAwait(false);
            return wire.Status == 200
                ? new(200, JobId: jobId, State: wire.State, VideoUrl: wire.VideoUrl,
                    DurationSeconds: wire.DurationSeconds, Fps: wire.Fps)
                : new(wire.Status, wire.Error);
        }
        finally
        {
            jobs.EndPoll(jobId, DateTimeOffset.UtcNow);
        }
    }

    private (StoredProvider? Provider, ProviderCredentialSelection? Credential, StoredProviderModel? Model, VideoGenerationResult? Rejection)
        Resolve(GatewayRuntimeSnapshot snapshot, string providerId, string? providerModelId)
    {
        if (!snapshot.Providers.TryGetValue(providerId, out var provider) ||
            !BailianNativeModelResolver.IsProviderAvailable(provider))
            return (null, null, null, new(422, "bailian_token_plan_provider_required"));
        if (!BailianNativeModelResolver.TryResolve(snapshot, provider, BailianNativeModelCatalog.VideoGeneration,
                providerModelId, out var model))
            return (null, null, null, new(422, "bailian_video_generation_model_unavailable"));
        try
        {
            var key = runtime.SelectProviderCredential(provider.Id);
            if (BailianMediaProvider.HasFixedEndpoint(provider.Kind, key.EndpointBinding) &&
                BailianMediaProvider.AcceptsApiKey(provider.Kind, key.ApiKey))
                return (provider, key, model, null);
        }
        catch (Exception e) when (e is CryptographicException or ProviderCredentialUnavailableException or FormatException or ArgumentException)
        {
            // Do not expose decrypted credentials or provider debug data.
        }
        return (null, null, null, new(503, "bailian_token_plan_key_required"));
    }

    private static BailianVideoJobs.Binding Bind(string providerId, ProviderCredentialSelection key, string? providerModelId)
        => new(providerId, key.CredentialId, key.CredentialRevision,
            Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key.ApiKey))), providerModelId);

    private async Task<WireResult> SendAsync(GatewayRuntimeSnapshot snapshot, StoredProvider provider, ProviderCredentialSelection credential,
        HttpRequestMessage request, string? queriedId, CancellationToken cancellationToken, string? providerModelId = null)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(provider.TimeoutSeconds ?? 60, 1, 120)));
        var token = timeout.Token;
        using var client = clients.CreateClient(HttpClientName);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", credential.ApiKey);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        var invalid = await dispatchValidator.ValidateAsync(provider.Kind, provider.Id, credential.CredentialId,
            credential.ApiKey, provider.BaseUrl, provider.Protocol ?? UpstreamProtocol.ChatCompletions,
            credential.CredentialRevision, token).ConfigureAwait(false);
        if (invalid is not null) return new(503, invalid);
        if (!await runtime.IsCurrentForNativeMediaDispatchAsync(snapshot, provider, BailianNativeModelCatalog.VideoGeneration, token).ConfigureAwait(false))
            return queriedId is null ? new(422, "bailian_video_generation_model_unavailable")
                : new(409, "video_generation_provider_changed");
        token.ThrowIfCancellationRequested();

        var started = DateTimeOffset.UtcNow;
        var timer = Stopwatch.StartNew();
        var result = new WireResult(502, "bailian_video_generation_upstream_failed");
        try
        {
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token)
                .ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.TooManyRequests)
                return result = new(429, "bailian_token_plan_rate_or_credit_limit");
            if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                return result = new(502, "bailian_token_plan_upstream_auth_rejected");
            if (!response.IsSuccessStatusCode) return result;
            var body = await UpstreamResponseReader.ReadUtf8StringAsync(response.Content, token).ConfigureAwait(false);
            using var document = JsonDocument.Parse(body, new JsonDocumentOptions { MaxDepth = 16 });
            return result = Parse(document.RootElement, queriedId);
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested)
        {
            return result = cancellationToken.IsCancellationRequested
                ? new(499, "request_cancelled") : new(504, "bailian_video_generation_timeout");
        }
        catch (Exception e) when (e is IOException or HttpRequestException or JsonException or UpstreamResponseTooLargeException)
        {
            return result;
        }
        finally
        {
            if (queriedId is null)
                await RecordSubmissionAsync(provider.Id, providerModelId, credential.CredentialId, result, started, timer.ElapsedMilliseconds)
                    .ConfigureAwait(false);
        }
    }

    private async Task RecordSubmissionAsync(string providerId, string? providerModelId, string? credentialId, WireResult result,
        DateTimeOffset started, long elapsed)
    {
        var status = result.Status == 200 ? 202 : result.Status;
        try
        {
            // Acceptance is a request metric, not a claim the video succeeded or what Credits it cost.
            var attempt = new UsageAttempt(providerId, providerModelId!, BailianMediaProvider.VideoGenerationModel, status,
                status == 202, status == 499, UsageTokens.Unknown, null, elapsed,
                FailureReason: result.Error, ProviderCredentialId: credentialId);
            await ledger.RecordAsync(new UsageRecord(Guid.NewGuid().ToString("N"), started,
                BailianMediaProvider.VideoGenerationModel, false, status, elapsed, [attempt],
                status == 202 ? LogicalRequestStatus.Succeeded : status == 499
                    ? LogicalRequestStatus.Cancelled : LogicalRequestStatus.Failed,
                DateTimeOffset.UtcNow), CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception e)
        {
            logger.LogWarning("Bailian video submission usage recording failed ({ErrorType}).", e.GetType().Name);
        }
    }

    private static WireResult Parse(JsonElement root, string? queriedId)
    {
        var invalid = new WireResult(502, "bailian_video_generation_invalid_response");
        if (!TryGet(root, "output", JsonValueKind.Object, out var output) ||
            ReadString(output, "task_id") is not { Length: > 0 and <= 96 } id ||
            !id.All(static c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_') ||
            queriedId is not null && !string.Equals(id, queriedId, StringComparison.Ordinal))
            return invalid;
        var status = ReadString(output, "task_status") switch
        {
            "PENDING" => "pending",
            "RUNNING" => "running",
            "SUCCEEDED" => "succeeded",
            "FAILED" => "failed",
            "CANCELED" => "canceled",
            "UNKNOWN" when queriedId is not null => "unknown",
            _ => null
        };
        if (status is null) return invalid;
        if (queriedId is null || status != "succeeded") return new(200, TaskId: id, State: status);
        if (BailianAssetUrl.Read(ReadString(output, "video_url")) is not { } url) return invalid;

        double? duration = null;
        int? fps = null;
        if (TryGet(root, "usage", JsonValueKind.Object, out var usage))
        {
            if (TryGet(usage, "output_video_duration", JsonValueKind.Number, out var seconds) &&
                seconds.TryGetDouble(out var number) && number is > 0 and <= 30)
                duration = number;
            if (TryGet(usage, "fps", JsonValueKind.Number, out var frames) &&
                frames.TryGetInt32(out var rate) && rate is > 0 and <= 120)
                fps = rate;
        }
        return new(200, TaskId: id, State: status, VideoUrl: url, DurationSeconds: duration, Fps: fps);
    }

    private static string? ReadString(JsonElement source, string name)
        => TryGet(source, name, JsonValueKind.String, out var value) ? value.GetString() : null;

    private static bool TryGet(JsonElement source, string name, JsonValueKind kind, out JsonElement result)
    {
        result = default;
        return source.ValueKind == JsonValueKind.Object && source.TryGetProperty(name, out result) && result.ValueKind == kind;
    }
}
