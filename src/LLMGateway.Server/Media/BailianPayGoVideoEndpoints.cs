using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using LLMGateway.Core;
using LLMGateway.Server.BailianSpecial;
using LLMGateway.Server.Media.Compatible;

namespace LLMGateway.Server.Media;

internal sealed class BailianPayGoVideoEndpoints(CompatibleMediaDispatch dispatch)
{
    internal const string Path = "/v1/bailian/videos";
    private readonly BailianVideoJobs _jobs = new();
    private readonly SemaphoreSlim _uploads = new(2, 2);
    private sealed record Result(int Status, string? Error = null, byte[]? Body = null) : ICompatibleMediaOutcome;

    internal static void Map(IEndpointRouteBuilder app)
    {
        app.MapPost(Path, (HttpContext context, GatewayAuthenticator auth, BailianPayGoVideoEndpoints service) =>
            ExecuteAsync(context, auth, caller => service.SubmitAsync(context.Request, caller)));
        app.MapGet(Path + "/{id}", (HttpContext context, string id, GatewayAuthenticator auth, BailianPayGoVideoEndpoints service) =>
            ExecuteAsync(context, auth, caller => service.PollAsync(id, caller, context.RequestAborted)));
    }

    private static async Task<IResult> ExecuteAsync(HttpContext context, GatewayAuthenticator auth,
        Func<GatewayAuthenticationPartition, Task<Result>> execute)
    {
        context.Response.Headers.CacheControl = "no-store";
        if (await GatewayEndpointAuthentication.TryAuthenticateLocalApiKeyAsync(context, auth).ConfigureAwait(false)) return Results.Empty;
        if (GatewayAuthenticationPartitionAccessor.Get(context) is not { IsLocalApiKey: true } caller) return Error(403, "video_access_denied");
        if (context.Request.QueryString.HasValue) return Error(400, "video_request_invalid");
        try
        {
            var result = await execute(caller).ConfigureAwait(false);
            if (result.Body is null) return Error(result.Status, result.Error ?? "video_response_invalid");
            context.Response.StatusCode = result.Status;
            return Results.Bytes(result.Body, "application/json");
        }
        catch (RequestBodyTooLargeException) { return Error(413, "request_body_too_large"); }
        catch (BadHttpRequestException e) when (e.StatusCode == 413) { return Error(413, "request_body_too_large"); }
        catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested) { return Results.Empty; }
        catch (Exception) { return Error(500, "video_internal_error"); }
    }

    private async Task<Result> SubmitAsync(HttpRequest request, GatewayAuthenticationPartition caller)
    {
        if (!request.HasJsonContentType() || request.Headers.ContentEncoding.Count != 0) return new(415, "video_json_required");
        if (request.Headers[BailianNativeMediaSchema.ConsentHeader] is not { Count: 1 } consent ||
            !string.Equals(consent[0], "true", StringComparison.OrdinalIgnoreCase)) return new(422, "video_consent_required");
        if (request.Headers[BailianNativeMediaProtocol.AsyncHeader] is not { Count: 1 } asyncHeader || asyncHeader[0] != "enable" ||
            request.Headers.ContainsKey("X-DashScope-SSE")) return new(400, "video_async_header_required");
        if (!_uploads.Wait(0)) return new(429, "video_capacity_exceeded");
        try
        {
            var token = request.HttpContext.RequestAborted;
            JsonObject payload;
            string model;
            try
            {
                var raw = await RequestBodyReader.ReadUtf8PayloadAsync(request, 32 * 1024, token).ConfigureAwait(false);
                using var parsed = JsonDocument.Parse(raw, new JsonDocumentOptions { MaxDepth = 8 });
                if (BailianNativeMediaProtocol.ContainsDuplicateFields(parsed.RootElement) ||
                    !BailianNativeMediaSchema.Accepts(parsed.RootElement, ModelType.VideoGeneration) ||
                    BailianNativeMediaProtocol.ReadString(parsed.RootElement, "model") is not { } modelId)
                    return new(400, "video_request_invalid");
                model = modelId;
                payload = JsonNode.Parse(raw.Span)!.AsObject();
            }
            catch (Exception e) when (e is JsonException or DecoderFallbackException or InvalidOperationException)
            { return new(400, "video_request_invalid"); }

            return await dispatch.RunAsync<Result>(model, ModelType.VideoGeneration, caller, token, MakeError, async session =>
            {
                var id = _jobs.Reserve(session.Owner, Binding(session), DateTimeOffset.UtcNow);
                if (id is null) return new(429, "video_job_store_full");
                var published = false;
                try
                {
                    payload["model"] = session.Model.ModelId;
                    using var send = new HttpRequestMessage(HttpMethod.Post, session.Endpoint)
                    { Content = new StringContent(payload.ToJsonString(), Encoding.UTF8, "application/json") };
                    send.Headers.Add(BailianNativeMediaProtocol.AsyncHeader, "enable");
                    var response = await SendAsync(session, send, id, null).ConfigureAwait(false);
                    if (response.UpstreamId is { } upstream)
                    {
                        _jobs.Publish(id, upstream, DateTimeOffset.UtcNow);
                        published = true;
                    }
                    return response.Reply;
                }
                finally { if (!published) _jobs.Abandon(id); }
            }, requiredProtocol: UpstreamProtocol.BailianVideos).ConfigureAwait(false);
        }
        finally { _uploads.Release(); }
    }

    private async Task<Result> PollAsync(string id, GatewayAuthenticationPartition caller, CancellationToken token)
    {
        var owner = dispatch.ResolveOwner(caller);
        if (owner is null) return new(403, "video_access_denied");
        if (!BailianNativeMediaProtocol.IsTaskId(id)) return new(404, "video_job_not_found");
        var (status, job) = _jobs.BeginPoll(id, owner, DateTimeOffset.UtcNow);
        if (job is null) return new(status, status == 429 ? "video_query_too_soon" : "video_job_not_found");
        try
        {
            return await dispatch.RunAsync<Result>(job.Binding.PublicModelId!, ModelType.VideoGeneration, caller, token, MakeError, async session =>
            {
                if (session.Owner != owner || Binding(session) != job.Binding) return new(409, "video_binding_changed");
                var prefix = session.Endpoint.AbsolutePath[..^VendorModelProtocols.VideoPath.Length];
                var endpoint = new UriBuilder(session.Endpoint) { Path = prefix + VendorModelProtocols.TaskPath + job.UpstreamTaskId }.Uri;
                using var send = new HttpRequestMessage(HttpMethod.Get, endpoint);
                return (await SendAsync(session, send, id, job.UpstreamTaskId).ConfigureAwait(false)).Reply;
            }, requiredCredentialId: job.Binding.CredentialId, requiredProtocol: UpstreamProtocol.BailianVideos).ConfigureAwait(false);
        }
        finally { _jobs.EndPoll(id, DateTimeOffset.UtcNow); }
    }

    private static async Task<(Result Reply, string? UpstreamId)> SendAsync(CompatibleMediaDispatch.Session session,
        HttpRequestMessage send, string localId, string? expectedUpstream)
    {
        using var response = await session.SendAsync(send).ConfigureAwait(false);
        var status = (int)response.StatusCode;
        if (status == 429) return (new(429, "video_upstream_rate_limited"), null);
        if (status is not (200 or 202) || response.Content.Headers.ContentEncoding.Count != 0 ||
            response.Content.Headers.ContentType?.MediaType != "application/json") return (new(502, "video_upstream_rejected"), null);
        try
        {
            await using var source = await response.Content.ReadAsStreamAsync(session.Token).ConfigureAwait(false);
            var raw = await CompatibleVideoRequest.ReadBoundedAsync(source, 64 * 1024, session.Token).ConfigureAwait(false);
            using var json = JsonDocument.Parse(raw, new JsonDocumentOptions { MaxDepth = 8 });
            var root = json.RootElement;
            if (root.ValueKind != JsonValueKind.Object || root.TryGetProperty("code", out _) ||
                !BailianSpecialTextWire.HasUnambiguousSafeJson(root, session.Credential.ApiKey) ||
                !root.TryGetProperty("output", out var output) || output.ValueKind != JsonValueKind.Object)
                return (new(502, "video_response_invalid"), null);
            var upstreamId = BailianNativeMediaProtocol.ReadString(output, "task_id");
            var state = BailianNativeMediaProtocol.ReadString(output, "task_status");
            if (!BailianNativeMediaProtocol.IsTaskId(upstreamId) || expectedUpstream is not null && upstreamId != expectedUpstream ||
                state is not ("PENDING" or "RUNNING" or "SUCCEEDED" or "FAILED" or "CANCELED" or "UNKNOWN"))
                return (new(502, "video_response_invalid"), null);
            var projected = new JsonObject { ["task_id"] = localId, ["task_status"] = state };
            if (state == "SUCCEEDED")
            {
                var url = BailianAssetUrl.Read(BailianNativeMediaProtocol.ReadString(output, "video_url"));
                if (url is null) return (new(502, "video_response_invalid"), null);
                projected["video_url"] = url;
            }
            return (new(status, Body: JsonSerializer.SerializeToUtf8Bytes(new JsonObject { ["output"] = projected })), upstreamId);
        }
        catch (Exception e) when (e is JsonException or BadHttpRequestException or InvalidOperationException)
        { return (new(502, "video_response_invalid"), null); }
    }

    private static BailianVideoJobs.Binding Binding(CompatibleMediaDispatch.Session session)
        => new(session.Provider.Id, session.Credential.CredentialId, session.Credential.CredentialRevision,
            LocalApiKey.ComputeSecretHash(JsonSerializer.Serialize(new[] { session.Endpoint.AbsoluteUri, session.Model.ModelId,
                LocalApiKey.ComputeSecretHash(session.Credential.ApiKey) })), session.Model.Id, session.PublicModelId);

    private static Result MakeError(int status, string error) => new(status, error);
    private static IResult Error(int status, string error)
        => Results.Json(OpenAiApiErrorResponse.Create("The DashScope video request could not be completed.", error), statusCode: status);
}
