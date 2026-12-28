using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using LLMGateway.Core;

namespace LLMGateway.Server.Media.Compatible;

internal sealed class CompatibleVideoService(CompatibleMediaDispatch dispatch)
{
    private const int MaximumVideoContentBytes = 64 * 1024 * 1024;
    private readonly CompatibleVideoWire _compatibleVideos = new();
    private readonly SemaphoreSlim _videoSubmissions = new(2, 2);

    internal async Task<CompatibleVideoResult> SubmitVideoAsync(HttpRequest request,
        GatewayAuthenticationPartition partition, CancellationToken caller)
    {
        if (!_videoSubmissions.Wait(0)) return new(429, "video_submission_busy");
        try { return await SubmitCoreAsync(request, partition, caller).ConfigureAwait(false); }
        finally { _videoSubmissions.Release(); }
    }

    private async Task<CompatibleVideoResult> SubmitCoreAsync(HttpRequest request,
        GatewayAuthenticationPartition partition, CancellationToken caller)
    {
        if (request.Headers.ContentEncoding.Count != 0)
            return new(415, "video_request_encoding_unsupported");
        CompatibleVideoRequest? payload;
        try { payload = await CompatibleVideoRequest.ReadAsync(request, caller).ConfigureAwait(false); }
        catch (Exception exception) when (exception is JsonException or DecoderFallbackException or InvalidDataException or InvalidOperationException or FormatException)
        { return new(400, "video_request_invalid"); }
        if (payload is null) return new(400, "video_request_invalid");

        return await WithVideoRouteAsync(payload.PublicModelId, partition, caller, async route =>
        {
            var id = _compatibleVideos.Reserve(route.Owner, BindVideoRoute(route), DateTimeOffset.UtcNow);
            if (id is null) return new(429, "video_job_store_full");
            var published = false;
            try
            {
                using var outgoing = new HttpRequestMessage(HttpMethod.Post, route.Endpoint)
                {
                    Content = payload.WithUpstreamModel(route.UpstreamModelId)
                };
                var result = await SendVideoAsync(route, outgoing, id, null, content: false).ConfigureAwait(false);
                if (result.Job is { } job)
                {
                    if (!_compatibleVideos.Publish(id, job.UpstreamId, DateTimeOffset.UtcNow))
                        return new(502, "video_job_binding_failed");
                    published = true;
                }
                return result.Reply;
            }
            finally
            {
                if (!published) _compatibleVideos.Abandon(id);
            }
        }).ConfigureAwait(false);
    }

    internal async Task<CompatibleVideoResult> GetVideoAsync(string id, bool content,
        GatewayAuthenticationPartition partition, CancellationToken caller)
    {
        var owner = dispatch.ResolveOwner(partition);
        if (owner is null) return new(403, "video_access_denied");
        var (status, lookup) = _compatibleVideos.BeginPoll(id, owner, DateTimeOffset.UtcNow, content);
        if (lookup is null)
            return status == 429 ? new(429, "video_query_too_soon") : new(404, "video_job_not_found");
        try
        {
            return await WithVideoRouteAsync(lookup.Binding.PublicModelId!, partition, caller, async route =>
            {
                if (route.Owner != owner || BindVideoRoute(route) != lookup.Binding)
                    return new(409, "video_binding_changed");
                var target = new UriBuilder(route.Endpoint)
                {
                    Path = route.Endpoint.AbsolutePath.TrimEnd('/') + "/" + lookup.UpstreamId + (content ? "/content" : "")
                }.Uri;
                using var outgoing = new HttpRequestMessage(HttpMethod.Get, target);
                var result = await SendVideoAsync(route, outgoing, id, lookup.UpstreamId, content).ConfigureAwait(false);
                return result.Reply;
            }, lookup.Binding.CredentialId).ConfigureAwait(false);
        }
        finally { _compatibleVideos.EndPoll(id, DateTimeOffset.UtcNow, content); }
    }

    private static BailianVideoJobs.Binding BindVideoRoute(VideoRoute route)
    {
        var fingerprint = LocalApiKey.ComputeSecretHash(JsonSerializer.Serialize(new[]
        {
            route.Endpoint.AbsoluteUri, route.UpstreamModelId, LocalApiKey.ComputeSecretHash(route.Credential.ApiKey)
        }));
        return new(route.Credential.ProviderId, route.Credential.CredentialId,
            route.Credential.CredentialRevision, fingerprint, route.ProviderModelId, route.PublicModelId);
    }

    private static async Task<(CompatibleVideoResult Reply, CompatibleVideoJobProjection? Job)> SendVideoAsync(
        VideoRoute route, HttpRequestMessage outgoing, string localJobId, string? upstreamId, bool content)
    {
        outgoing.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue(content ? "video/mp4" : "application/json"));
        using var response = await route.SendAsync(outgoing).ConfigureAwait(false);
        var status = (int)response.StatusCode;
        if (status is 404 or 409 or 429) return (new(status, "video_upstream_unavailable"), null);
        if (status is not (200 or 201 or 202) || response.Content.Headers.ContentEncoding.Count != 0)
            return (new(502, "video_upstream_rejected"), null);

        var maximum = content ? MaximumVideoContentBytes : CompatibleVideoWire.MaximumJobResponseBytes;
        if (response.Content.Headers.ContentLength > maximum)
            return (new(502, "video_response_too_large"), null);
        await using var source = await response.Content.ReadAsStreamAsync(route.Token).ConfigureAwait(false);
        byte[] body;
        try { body = await CompatibleVideoRequest.ReadBoundedAsync(source, maximum, route.Token).ConfigureAwait(false); }
        catch (BadHttpRequestException) { return (new(502, "video_response_too_large"), null); }
        if (content)
        {
            var key = Encoding.UTF8.GetBytes(route.Credential.ApiKey);
            try
            {
                return status == 200 && CompatibleVideoWire.IsValidMp4Content(response.Content.Headers.ContentType?.ToString(), body) &&
                       body.AsSpan().IndexOf(key) < 0
                    ? (new(200, Body: body, ContentType: "video/mp4"), null)
                    : (new(502, "video_content_invalid"), null);
            }
            finally { System.Security.Cryptography.CryptographicOperations.ZeroMemory(key); }
        }

        return string.Equals(response.Content.Headers.ContentType?.MediaType, "application/json", StringComparison.OrdinalIgnoreCase) &&
               CompatibleVideoWire.TryProjectJob(body, upstreamId, localJobId, route.PublicModelId, route.Credential.ApiKey, out var job)
            ? (new(status, Body: job!.ResponseBody), job)
            : (new(502, "video_response_invalid"), null);
    }

    private sealed record VideoRoute(string Owner, string PublicModelId, string ProviderModelId, string UpstreamModelId,
        ProviderCredentialSelection Credential, Uri Endpoint, CancellationToken Token, Func<HttpRequestMessage, Task<HttpResponseMessage>> SendAsync);

    private Task<CompatibleVideoResult> WithVideoRouteAsync(string publicModelId, GatewayAuthenticationPartition partition,
        CancellationToken caller, Func<VideoRoute, Task<CompatibleVideoResult>> execute, string? credentialId = null)
        => dispatch.RunAsync<CompatibleVideoResult>(publicModelId, ModelType.VideoGeneration, partition, caller,
            static (status, error) => new(status, error), session => execute(new VideoRoute(session.Owner,
                session.PublicModelId, session.Model.Id, session.Model.ModelId, session.Credential, session.Endpoint,
                session.Token, session.SendAsync)), credentialId);
}
