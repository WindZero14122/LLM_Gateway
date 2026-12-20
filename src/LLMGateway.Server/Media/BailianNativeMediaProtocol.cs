using System.Buffers;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using LLMGateway.Core;
using LLMGateway.Core.Usage;
using LLMGateway.Infrastructure.Persistence;
using LLMGateway.Providers;

namespace LLMGateway.Server.Media;

/// <summary>Direct DashScope Token Plan HTTP, not a translation of the legacy media wrapper.</summary>
internal static class BailianNativeMediaProtocol
{
    internal const string HttpClientName = "BailianNativeMediaProtocol";
    internal const string TaskRoute = BailianMediaProvider.VideoTaskPath + "{taskId}";
    internal const string AsyncHeader = "X-DashScope-Async";
    internal const int MaximumSmallRequest = 32 * 1024;
    internal const int MaximumAsrRequest = BailianWaveInput.MaximumBase64Length + 16 * 1024;

    internal static IServiceCollection AddBailianNativeMediaProtocol(this IServiceCollection services)
    {
        services.AddHttpClient(HttpClientName, static client => client.Timeout = Timeout.InfiniteTimeSpan)
            .RemoveAllLoggers()
            .ConfigurePrimaryHttpMessageHandler(static () => new SocketsHttpHandler
            {
                AllowAutoRedirect = false, UseCookies = false, UseProxy = false,
                ConnectTimeout = TimeSpan.FromSeconds(10)
            });
        services.AddSingleton<BailianNativeVideoTasks>();
        services.AddSingleton<BailianNativeMediaDispatcher>();
        return services;
    }

    internal static void MapBailianNativeMediaProtocol(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapPost(BailianMediaProvider.TranscriptionPath, async (HttpContext context, GatewayAuthenticator auth,
            BailianNativeMediaDispatcher dispatch) => await SubmitAsync(context, auth, dispatch, BailianMediaProvider.TranscriptionPath));
        endpoints.MapPost(BailianMediaProvider.SynthesisPath, async (HttpContext context, GatewayAuthenticator auth,
            BailianNativeMediaDispatcher dispatch) => await SubmitAsync(context, auth, dispatch, BailianMediaProvider.SynthesisPath));
        endpoints.MapPost(BailianMediaProvider.VideoGenerationPath, async (HttpContext context, GatewayAuthenticator auth,
            BailianNativeMediaDispatcher dispatch) => await SubmitAsync(context, auth, dispatch, BailianMediaProvider.VideoGenerationPath));
        endpoints.MapGet(TaskRoute, PollAsync);
    }

    internal static BailianNativeModel? Select(string path, string? model)
        => (path, model) switch
        {
            (BailianMediaProvider.TranscriptionPath, BailianMediaProvider.TranscriptionModel) =>
                BailianNativeModelCatalog.Transcription,
            (BailianMediaProvider.TranscriptionPath, BailianMediaProvider.ImageGenerationModel) =>
                BailianNativeModelCatalog.ImageGeneration,
            (BailianMediaProvider.SynthesisPath, BailianMediaProvider.SynthesisModel) =>
                BailianNativeModelCatalog.Synthesis,
            (BailianMediaProvider.VideoGenerationPath, BailianMediaProvider.VideoGenerationModel) =>
                BailianNativeModelCatalog.VideoGeneration,
            _ => null
        };

    private static async Task<IResult> SubmitAsync(HttpContext context, GatewayAuthenticator auth,
        BailianNativeMediaDispatcher dispatch, string path)
    {
        context.Response.Headers.CacheControl = "no-store";
        if (await AuthenticateAsync(context, auth).ConfigureAwait(false) is not { } owner)
            return Error(IsInitialized(context) ? 401 : 503, "InvalidApiKey", "A valid Gateway Local API Key is required.");
        var request = context.Request;
        if (request.QueryString.HasValue || !request.HasJsonContentType() || request.Headers.ContentEncoding.Count != 0)
            return Error(415, "InvalidParameter", "Send uncompressed JSON to the documented DashScope path.");
        var consent = request.Headers[BailianNativeMediaSchema.ConsentHeader];
        if (consent.Count != 1 || !string.Equals(consent[0], "true", StringComparison.OrdinalIgnoreCase))
            return Error(422, "CloudConsentRequired", "Explicit permission to send this input to Alibaba Cloud is required.");
        var asyncHeader = request.Headers[AsyncHeader];
        var video = path == BailianMediaProvider.VideoGenerationPath;
        if (video ? asyncHeader.Count != 1 || asyncHeader[0] != "enable" : asyncHeader.Count != 0)
            return Error(400, "InvalidParameter", video ? "Video submission requires X-DashScope-Async: enable." : "This endpoint supports synchronous JSON only.");
        if (request.Headers.ContainsKey("X-DashScope-SSE"))
            return Error(400, "InvalidParameter", "Streaming is not supported on this Gateway endpoint.");
        // Concurrency is limited before accepting large payloads.
        if (!dispatch.Submissions.Wait(0)) return Error(429, "Throttling", "Try again later.");
        try
        {
            var ct = context.RequestAborted;
            var limit = path == BailianMediaProvider.TranscriptionPath ? MaximumAsrRequest : MaximumSmallRequest;
            using var buffer = await ReadBoundedAsync(request.Body, request.ContentLength, limit, ct).ConfigureAwait(false);
            var raw = buffer.GetBuffer().AsMemory(0, checked((int)buffer.Length));
            using var doc = JsonDocument.Parse(raw, new JsonDocumentOptions { MaxDepth = 16 });
            var json = doc.RootElement;
            if (json.ValueKind != JsonValueKind.Object || ContainsDuplicateFields(json) ||
                !json.TryGetProperty("input", out var input) || input.ValueKind != JsonValueKind.Object)
                return Error(400, "InvalidParameter", "Expected native DashScope input and model fields.");
            if (Select(path, ReadString(json, "model")) is not { } selected)
                return Error(404, "ModelNotFound", "No supported native media model matches this path.");
            if (selected.ModelType != ModelType.SpeechRecognition && raw.Length > MaximumSmallRequest)
                return Error(413, "InvalidParameter", "The media request exceeds the supported size.");
            if (!BailianNativeMediaSchema.Accepts(json, selected.ModelType))
                return Error(400, "InvalidParameter", "The native request is outside the Gateway supported media subset.");
            return await dispatch.SubmitAsync(owner, selected, raw, ct).ConfigureAwait(false);
        }
        catch (NativeMediaSizeException) { return Error(413, "InvalidParameter", "The media request exceeds the supported size."); }
        catch (BadHttpRequestException ex) when (ex.StatusCode == 413) { return Error(413, "InvalidParameter", "The media request exceeds the supported size."); }
        catch (JsonException) { return Error(400, "InvalidParameter", "Expected valid native DashScope JSON."); }
        catch (InvalidOperationException) { return Error(400, "InvalidParameter", "Expected valid native DashScope JSON."); }
        catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested) { return Results.Empty; }
        finally { dispatch.Submissions.Release(); }
    }

    private static async Task<IResult> PollAsync(string taskId, HttpContext context, GatewayAuthenticator auth,
        BailianNativeMediaDispatcher dispatch)
    {
        context.Response.Headers.CacheControl = "no-store";
        if (await AuthenticateAsync(context, auth).ConfigureAwait(false) is not { } owner)
            return Error(IsInitialized(context) ? 401 : 503, "InvalidApiKey", "A valid Gateway Local API Key is required.");
        if (context.Request.QueryString.HasValue || !IsTaskId(taskId))
            return Error(404, "TaskNotFound", "The task is unavailable.");
        if (!dispatch.Queries.Wait(0)) return Error(429, "Throttling", "Try again later.");
        try { return await dispatch.PollAsync(owner, taskId, context.RequestAborted).ConfigureAwait(false); }
        catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested) { return Results.Empty; }
        finally { dispatch.Queries.Release(); }
    }

    private static async Task<GatewayAuthenticationPartition?> AuthenticateAsync(HttpContext context, GatewayAuthenticator auth)
    {
        var result = await auth.AuthenticateLocalApiKeyAsync(context.Request, context.RequestAborted).ConfigureAwait(false);
        context.Items[typeof(GatewayAuthenticationResult)] = result;
        return result.IsAuthenticated ? GatewayAuthenticationPartitionAccessor.Get(context) : null;
    }

    private static bool IsInitialized(HttpContext context) =>
        context.Items[typeof(GatewayAuthenticationResult)] is not GatewayAuthenticationResult { Status: GatewayAuthenticationStatus.NotInitialized };

    internal static bool IsTaskId(string? id) => id is { Length: > 0 and <= 96 } &&
        id.All(static c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');

    internal static string? ReadString(JsonElement value, string field)
        => value.ValueKind == JsonValueKind.Object && value.TryGetProperty(field, out var v) && v.ValueKind == JsonValueKind.String
            ? v.GetString() : null;

    internal static bool ContainsDuplicateFields(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.Array) return value.EnumerateArray().Any(ContainsDuplicateFields);
        if (value.ValueKind != JsonValueKind.Object) return false;
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var property in value.EnumerateObject())
            if (!names.Add(property.Name) || ContainsDuplicateFields(property.Value)) return true;
        return false;
    }

    internal static async Task<MemoryStream> ReadBoundedAsync(Stream stream, long? length, long maximum, CancellationToken ct)
    {
        if (length > maximum) throw new NativeMediaSizeException();
        var target = new MemoryStream();
        var buffer = ArrayPool<byte>.Shared.Rent(64 * 1024);
        try
        {
            while (true)
            {
                var count = (int)Math.Min(buffer.Length, maximum - target.Length + 1);
                var read = await stream.ReadAsync(buffer.AsMemory(0, count), ct).ConfigureAwait(false);
                if (read == 0) return target;
                if (target.Length + read > maximum) throw new NativeMediaSizeException();
                target.Write(buffer, 0, read);
            }
        }
        catch { target.Dispose(); throw; }
        finally { ArrayPool<byte>.Shared.Return(buffer, clearArray: true); }
    }

    internal static IResult Error(int status, string code, string message)
        => Results.Json(new { code, message }, statusCode: status);
}

internal sealed class NativeMediaSizeException : Exception;

internal sealed class BailianNativeMediaDispatcher(
    GatewayRuntimeConfiguration runtime, IStoredGatewayConfigurationRepository repository,
    IHttpClientFactory clients, IProviderCredentialDispatchValidator dispatchValidator, IUsageLedger ledger,
    BailianNativeVideoTasks tasks, ILogger<BailianNativeMediaDispatcher> logger)
{
    internal readonly SemaphoreSlim Submissions = new(2, 2);
    internal readonly SemaphoreSlim Queries = new(4, 4);
    private sealed record Target(StoredProvider Provider, StoredProviderModel Model,
        ProviderCredentialSelection Credential)
    {
        internal BailianNativeVideoTasks.Binding Binding() => new(Provider.Id, Model.Id, Credential.CredentialId,
            Credential.CredentialRevision, Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Credential.ApiKey))));
    }

    internal async Task<IResult> SubmitAsync(GatewayAuthenticationPartition owner, BailianNativeModel native,
        ReadOnlyMemory<byte> body, CancellationToken ct)
    {
        var snapshot = runtime.CurrentSnapshot;
        if (SpecialApiLocalAccess.FindEnabledKey(snapshot.LocalApiKeys, owner) is not { } key)
            return BailianNativeMediaProtocol.Error(401, "InvalidApiKey", "A valid Gateway Local API Key is required.");
        var target = Resolve(snapshot, native);
        if (target is null) return NotAvailable(taskId: null);
        var video = native.ModelType == ModelType.VideoGeneration;
        var reservation = video ? tasks.TryReserve() : null;
        if (video && reservation is null)
            return BailianNativeMediaProtocol.Error(429, "Throttling", "The Gateway video task table is full.");
        using (reservation)
        using (var request = new HttpRequestMessage(HttpMethod.Post, native.TokenPlanEndpoint))
        {
            request.Content = new ReadOnlyMemoryContent(body);
            request.Content.Headers.ContentType = new("application/json");
            if (video) request.Headers.Add(BailianNativeMediaProtocol.AsyncHeader, "enable");
            return await SendAsync(target, request, owner, key, native, reservation, taskId: null, ct).ConfigureAwait(false);
        }
    }

    internal async Task<IResult> PollAsync(GatewayAuthenticationPartition owner, string taskId, CancellationToken ct)
    {
        var snapshot = runtime.CurrentSnapshot;
        if (SpecialApiLocalAccess.FindEnabledKey(snapshot.LocalApiKeys, owner) is not { } key)
            return NotAvailable(taskId);
        var (status, binding) = tasks.BeginPoll(taskId, owner.Key);
        if (binding is null) return status == 429
            ? BailianNativeMediaProtocol.Error(429, "Throttling", "Poll this task less frequently.")
            : BailianNativeMediaProtocol.Error(404, "TaskNotFound", "The task is unavailable.");
        var accepted = false;
        try
        {
            var native = BailianNativeModelCatalog.VideoGeneration;
            // Existing tasks are pinned to their upstream provider and credential; a new matching
            // provider neither authorizes another key nor moves an existing job.
            var target = Resolve(snapshot, native, binding);
            if (target is null || target.Binding() != binding) return NotAvailable(taskId);
            accepted = true;
            using var request = new HttpRequestMessage(HttpMethod.Get,
                BailianMediaProvider.TokenPlanBaseUrl + BailianMediaProvider.VideoTaskPath + taskId);
            return await SendAsync(target, request, owner, key, native, reservation: null, taskId, ct).ConfigureAwait(false);
        }
        finally { tasks.EndPoll(taskId, accepted); }
    }

    private Target? Resolve(GatewayRuntimeSnapshot snapshot, BailianNativeModel native,
        BailianNativeVideoTasks.Binding? binding = null)
    {
        var routes = ConfiguredRoutes(snapshot.Providers.Values,
            id => snapshot.NativeMediaModels.GetValueOrDefault(id), native, binding?.Provider).Take(2).ToArray();
        if (routes.Length != 1) return null;
        var (provider, model) = routes[0];
        if (binding is not null && model.Id != binding.Model) return null;
        try
        {
            var credential = runtime.SelectProviderCredential(provider.Id, binding?.Credential);
            if (BailianMediaProvider.HasFixedEndpoint(provider.Kind, credential.EndpointBinding) &&
                BailianMediaProvider.AcceptsApiKey(provider.Kind, credential.ApiKey))
                return new(provider, model, credential);
        }
        catch (Exception e) when (e is CryptographicException or ProviderCredentialUnavailableException or FormatException or ArgumentException)
        {
            // Invalid credentials never become a fallback to another provider or another billing path.
        }
        return null;
    }

    private static IEnumerable<(StoredProvider Provider, StoredProviderModel Model)> ConfiguredRoutes(
        IEnumerable<StoredProvider> providers, Func<string, StoredProviderModel?> findModel,
        BailianNativeModel native, string? pinnedProvider)
    {
        foreach (var provider in providers)
        {
            if ((pinnedProvider is not null && provider.Id != pinnedProvider) ||
                !BailianNativeModelResolver.IsProviderAvailable(provider) ||
                string.IsNullOrWhiteSpace(provider.ProtectedApiKey) || !SpecialApiLocalAccess.IsCanonicalId(provider.Id))
                continue;
            var id = native.GetProviderModelId(provider.Id);
            // Unlike /v1/media, these paths must never use an implicit legacy model.
            if (SpecialApiLocalAccess.IsCanonicalId(id) && findModel(id) is { } model && model.Id == id &&
                BailianNativeModelResolver.MatchesExplicitModel(model, provider, native))
                yield return (provider, model);
        }
    }

    private static bool MatchesStoredRoute(StoredGatewaySnapshot current, Target target, BailianNativeModel native, bool polling)
    {
        var models = current.ProviderModels.ToLookup(static model => model.Id, StringComparer.OrdinalIgnoreCase);
        var routes = ConfiguredRoutes(current.Providers, id =>
        {
            var rows = models[id].Take(2).ToArray();
            return rows.Length == 1 ? rows[0] : null;
        }, native, polling ? target.Provider.Id : null).Take(2).ToArray();
        if (routes.Length != 1) return false;
        var (provider, model) = routes[0];
        return provider.Id == target.Provider.Id && model.Id == target.Model.Id &&
            provider.Kind == target.Provider.Kind && provider.Protocol == target.Provider.Protocol &&
            provider.BaseUrl == target.Provider.BaseUrl &&
            provider.CredentialRevision == target.Credential.CredentialRevision &&
            provider.PrimaryCredentialId == target.Credential.CredentialId &&
            provider.ProtectedApiKey == target.Provider.ProtectedApiKey;
    }

    private async Task<IResult> SendAsync(Target target, HttpRequestMessage request,
        GatewayAuthenticationPartition owner, StoredLocalApiKey key, BailianNativeModel native, BailianNativeVideoTasks.Reservation? reservation,
        string? taskId, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(target.Provider.TimeoutSeconds ?? 120, 1, 600)));
        var token = timeout.Token;
        var credential = target.Credential;
        var started = DateTimeOffset.UtcNow;
        var timer = Stopwatch.StartNew();
        var status = 502;
        var usage = UsageTokens.Unknown;
        var attempted = false;
        try
        {
            var invalid = await dispatchValidator.ValidateAsync(target.Provider.Kind, target.Provider.Id, credential.CredentialId,
                credential.ApiKey, target.Provider.BaseUrl, target.Provider.Protocol ?? UpstreamProtocol.ChatCompletions,
                credential.CredentialRevision, token).ConfigureAwait(false);
            if (invalid is not null)
                return BailianNativeMediaProtocol.Error(503, "ServiceUnavailable", "The configured upstream credential is not available.");
            // The request snapshot can be pinned across a concurrent change. Recheck the key, explicit
            // model and exact provider/credential, including submission ambiguity, at the send boundary.
            var current = await repository.LoadRuntimeSnapshotAsync([], token).ConfigureAwait(false);
            if (!SpecialApiLocalAccess.IsSameEnabledKey(current.LocalApiKeys, owner, key) ||
                !MatchesStoredRoute(current, target, native, polling: taskId is not null))
                return NotAvailable(taskId);
            token.ThrowIfCancellationRequested();
            using var client = clients.CreateClient(BailianNativeMediaProtocol.HttpClientName);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", credential.ApiKey);
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            attempted = true;
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                // No vendor error payloads or headers are part of the downstream interface.
                // Do not read them even when they claim to be JSON.
                var failure = MapUpstreamFailure(response.StatusCode, isPoll: taskId is not null);
                status = failure.Status;
                return BailianNativeMediaProtocol.Error(status, failure.Code, failure.Message);
            }
            if (!string.Equals(response.Content.Headers.ContentType?.MediaType, "application/json", StringComparison.OrdinalIgnoreCase) ||
                response.Content.Headers.ContentEncoding.Count != 0)
                return UpstreamFailure();
            await using var stream = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
            using var buffer = await BailianNativeMediaProtocol.ReadBoundedAsync(stream, response.Content.Headers.ContentLength,
                UpstreamResponseReader.MaxResponseBodyBytes, token).ConfigureAwait(false);
            var bytes = buffer.ToArray();
            if (bytes.AsSpan().IndexOf(Encoding.UTF8.GetBytes(credential.ApiKey)) >= 0) return UpstreamFailure();
            using var doc = JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 32 });
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object || BailianNativeMediaProtocol.ContainsDuplicateFields(root) || ContainsCredential(root, credential.ApiKey))
                return UpstreamFailure();
            if (reservation is not null || taskId is not null)
            {
                var echoed = root.TryGetProperty("output", out var output)
                    ? BailianNativeMediaProtocol.ReadString(output, "task_id") : null;
                if (!BailianNativeMediaProtocol.IsTaskId(echoed) ||
                    taskId is not null && !string.Equals(taskId, echoed, StringComparison.Ordinal) ||
                    reservation is not null && !reservation.Publish(echoed!, owner.Key, target.Binding()))
                    return UpstreamFailure();
            }
            usage = ReadUsage(root);
            status = (int)response.StatusCode;
            return new NativeMediaReply(status, bytes);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            status = 499;
            return Results.Empty;
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested)
        {
            status = 504;
            return BailianNativeMediaProtocol.Error(504, "RequestTimeout", "The configured upstream timed out.");
        }
        catch (Exception e) when (e is HttpRequestException or IOException or JsonException or NativeMediaSizeException or InvalidOperationException)
        {
            return UpstreamFailure();
        }
        finally
        {
            if (attempted && taskId is null)
            {
                var success = status is >= 200 and < 300;
                try
                {
                    var attempt = new UsageAttempt(target.Provider.Id, target.Model.Id, native.UpstreamModelId,
                        status, success, status == 499, usage, null, timer.ElapsedMilliseconds,
                        FailureReason: success ? null : "bailian_native_media_failed", ProviderCredentialId: credential.CredentialId);
                    await ledger.RecordAsync(new UsageRecord(Guid.NewGuid().ToString("N"), started, native.UpstreamModelId,
                        false, status, timer.ElapsedMilliseconds, [attempt],
                        success ? LogicalRequestStatus.Succeeded : status == 499
                            ? LogicalRequestStatus.Cancelled : LogicalRequestStatus.Failed, DateTimeOffset.UtcNow),
                        CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception e)
                {
                    logger.LogWarning("Bailian native media usage recording failed ({ErrorType}).", e.GetType().Name);
                }
            }
        }
    }

    private static UsageTokens ReadUsage(JsonElement root)
    {
        if (!root.TryGetProperty("usage", out var usage) || usage.ValueKind != JsonValueKind.Object) return UsageTokens.Unknown;
        long? Read(string name) => usage.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number &&
            value.TryGetInt64(out var number) && number >= 0 ? number : null;
        return new UsageTokens(Read("input_tokens"), null, null, Read("output_tokens"), null, Read("total_tokens"));
    }

    private static bool ContainsCredential(JsonElement value, string credential)
    {
        switch (value.ValueKind)
        {
            case JsonValueKind.String:
                return value.GetString()!.Contains(credential, StringComparison.Ordinal);
            case JsonValueKind.Array:
                foreach (var item in value.EnumerateArray())
                    if (ContainsCredential(item, credential)) return true;
                break;
            case JsonValueKind.Object:
                foreach (var property in value.EnumerateObject())
                    if (property.Name.Contains(credential, StringComparison.Ordinal) || ContainsCredential(property.Value, credential))
                        return true;
                break;
        }
        return false;
    }

    private static (int Status, string Code, string Message) MapUpstreamFailure(HttpStatusCode upstream, bool isPoll)
        => upstream switch
        {
            HttpStatusCode.BadRequest => (400, "InvalidParameter", "The configured upstream rejected the media request."),
            HttpStatusCode.NotFound when isPoll => (404, "TaskNotFound", "The configured upstream could not find the task."),
            HttpStatusCode.NotFound => (404, "ModelNotFound", "The configured upstream could not find the model."),
            HttpStatusCode.Conflict => (409, "Conflict", "The configured upstream reported a conflict."),
            HttpStatusCode.RequestEntityTooLarge => (413, "InvalidParameter", "The configured upstream rejected the request size."),
            HttpStatusCode.UnsupportedMediaType => (415, "InvalidParameter", "The configured upstream rejected the media type."),
            HttpStatusCode.UnprocessableEntity => (422, "InvalidParameter", "The configured upstream could not process the media request."),
            HttpStatusCode.TooManyRequests => (429, "Throttling", "The configured upstream is throttling requests."),
            HttpStatusCode.ServiceUnavailable => (503, "ServiceUnavailable", "The configured upstream is unavailable."),
            HttpStatusCode.RequestTimeout or HttpStatusCode.GatewayTimeout => (504, "RequestTimeout", "The configured upstream timed out."),
            // Redirects, upstream authentication failures, and unknown codes are not local caller errors.
            _ => (502, "ServiceUnavailable", "The configured upstream did not return a supported native response.")
        };

    private static IResult UpstreamFailure() =>
        BailianNativeMediaProtocol.Error(502, "ServiceUnavailable", "The configured upstream did not return a supported native response.");

    private static IResult NotAvailable(string? taskId) => taskId is null
        ? BailianNativeMediaProtocol.Error(404, "ModelNotFound", "The requested native model is not uniquely configured or is unavailable.")
        : BailianNativeMediaProtocol.Error(404, "TaskNotFound", "The task is unavailable.");

    private sealed record NativeMediaReply(int Status, byte[] Body) : IResult
    {
        public async Task ExecuteAsync(HttpContext context)
        {
            context.Response.StatusCode = Status;
            context.Response.ContentType = "application/json";
            context.Response.ContentLength = Body.Length;
            await context.Response.Body.WriteAsync(Body, context.RequestAborted).ConfigureAwait(false);
        }
    }
}
