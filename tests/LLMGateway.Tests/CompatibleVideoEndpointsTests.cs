using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using LLMGateway.Core;
using LLMGateway.Infrastructure;
using LLMGateway.Infrastructure.Persistence;
using LLMGateway.Providers;
using LLMGateway.Server;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;

namespace LLMGateway.Tests;

public sealed class CompatibleVideoEndpointsTests
{
    private const string PublicModel = "Video Provider/Video model";
    private const string Owner = "fixture-local-video-owner";
    private const string Other = "fixture-local-video-other";

    [Fact]
    public async Task Video_can_submit_poll_and_download_only_under_the_original_binding()
    {
        using var upstream = new VideoUpstream();
        await using var app = GatewayHost.CreateHost("http://127.0.0.1:0",
            new LocalAppDataDirectoryProvider("LLMGateway", Path.Combine(Path.GetTempPath(), "compatible-video-tests", Guid.NewGuid().ToString("N"))),
            null, services => services.AddSingleton<IProviderHttpClientResolver>(upstream));
        var store = app.Services.GetRequiredService<IStoredGatewayConfigurationRepository>();
        var protector = app.Services.GetRequiredService<IReversibleSecretProtector>();
        await store.InitializeAsync();
        await store.UpsertLocalApiKeyAsync(new("owner", "Owner", LocalApiKey.ComputeSecretHash(Owner), true, DateTime.UtcNow, null));
        await store.UpsertLocalApiKeyAsync(new("other", "Other", LocalApiKey.ComputeSecretHash(Other), true, DateTime.UtcNow, null));
        var provider = new StoredProvider("video-p", "Video Provider", "https://video.example/v1", protector.Protect("fixture-upstream-video-key"), true, 0);
        await store.UpsertProviderAsync(provider);
        await store.UpsertProviderModelAsync(new("video-m", provider.Id, "upstream-video-model", "Video model", "{}", true, 0,
            Protocol: UpstreamProtocol.OpenAiVideos, PrimaryModelType: ModelType.VideoGeneration,
            ModelTypesJson: GatewayConfigurationJson.SerializeModelTypes([ModelType.VideoGeneration])));
        await app.StartAsync();
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
        using var missing = await SendAsync(HttpMethod.Post, "/v1/videos", null);
        Assert.Equal(HttpStatusCode.Unauthorized, missing.StatusCode);

        using var submitted = await SendAsync(HttpMethod.Post, "/v1/videos", Owner);
        Assert.Equal(HttpStatusCode.Accepted, submitted.StatusCode);
        using var submittedJson = JsonDocument.Parse(await submitted.Content.ReadAsByteArrayAsync());
        var localId = submittedJson.RootElement.GetProperty("id").GetString()!;
        Assert.NotEqual("video_upstream_fixture", localId);
        Assert.Equal("Video Provider/Video model", submittedJson.RootElement.GetProperty("model").GetString());

        using var other = await SendAsync(HttpMethod.Get, $"/v1/videos/{localId}", Other);
        Assert.Equal(HttpStatusCode.NotFound, other.StatusCode);
        Assert.Single(upstream.Requests);

        using var status = await SendAsync(HttpMethod.Get, $"/v1/videos/{localId}", Owner);
        Assert.Equal(HttpStatusCode.OK, status.StatusCode);
        using var statusJson = JsonDocument.Parse(await status.Content.ReadAsByteArrayAsync());
        Assert.Equal("completed", statusJson.RootElement.GetProperty("status").GetString());
        Assert.Equal(localId, statusJson.RootElement.GetProperty("id").GetString());

        using var clip = await SendAsync(HttpMethod.Get, $"/v1/videos/{localId}/content", Owner);
        Assert.Equal(HttpStatusCode.OK, clip.StatusCode);
        Assert.Equal("video/mp4", clip.Content.Headers.ContentType?.MediaType);
        Assert.Equal(VideoUpstream.Mp4, await clip.Content.ReadAsByteArrayAsync());
        Assert.Equal(3, upstream.Requests.Count);
        Assert.Equal(new[] { "/v1/videos", "/v1/videos/video_upstream_fixture", "/v1/videos/video_upstream_fixture/content" },
            upstream.Requests.Select(static item => item.Path));
        Assert.All(upstream.Requests, static item => Assert.Equal("fixture-upstream-video-key", item.Key));
        using var sent = JsonDocument.Parse(upstream.Requests.First().Body!);
        Assert.Equal("upstream-video-model", sent.RootElement.GetProperty("model").GetString());

        using var beforeRotation = await SendAsync(HttpMethod.Post, "/v1/videos", Owner);
        Assert.Equal(HttpStatusCode.Accepted, beforeRotation.StatusCode);
        using var beforeRotationJson = JsonDocument.Parse(await beforeRotation.Content.ReadAsByteArrayAsync());
        var beforeRotationId = beforeRotationJson.RootElement.GetProperty("id").GetString();
        var saved = Assert.Single((await store.LoadAsync()).Providers);
        await store.UpsertProviderAsync(saved with { ProtectedApiKey = protector.Protect("rotated-fixture-video-key") });
        await app.Services.GetRequiredService<GatewayRuntimeConfiguration>().ReloadAsync();
        using var rotated = await SendAsync(HttpMethod.Get, $"/v1/videos/{beforeRotationId}", Owner);
        Assert.Equal(HttpStatusCode.Conflict, rotated.StatusCode);
        Assert.Equal(4, upstream.Requests.Count);

        async Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, string? key)
        {
            using var request = new HttpRequestMessage(method, path);
            if (key is not null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
            if (method == HttpMethod.Post)
                request.Content = new StringContent(JsonSerializer.Serialize(new { model = PublicModel, prompt = "clouds" }), Encoding.UTF8, "application/json");
            return await client.SendAsync(request);
        }
    }

    private sealed record SeenRequest(string Path, string? Key, string? Body);

    private sealed class VideoUpstream : HttpMessageHandler, IProviderHttpClientResolver
    {
        private readonly HttpClient _client;
        internal static readonly byte[] Mp4 = [0, 0, 0, 16, (byte)'f', (byte)'t', (byte)'y', (byte)'p', (byte)'i', (byte)'s', (byte)'o', (byte)'m', 0, 0, 0, 0];
        internal ConcurrentQueue<SeenRequest> Requests { get; } = new();

        internal VideoUpstream() => _client = new(this, disposeHandler: false);

        public ProviderHttpClientLease AcquireClient(ProviderNetworkOptions options, ProviderHttpPurpose purpose)
        {
            Assert.Equal(ProviderHttpPurpose.SpecialTextInference, purpose);
            return new(_client);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) _client.Dispose();
            base.Dispose(disposing);
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var uri = request.RequestUri!;
            Assert.Equal("video.example", uri.Host);
            Requests.Enqueue(new(uri.AbsolutePath, request.Headers.Authorization?.Parameter,
                request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken)));
            if (uri.AbsolutePath.EndsWith("/content", StringComparison.Ordinal))
            {
                var bytes = new ByteArrayContent(Mp4);
                bytes.Headers.ContentType = new MediaTypeHeaderValue("video/mp4");
                return new(HttpStatusCode.OK) { Content = bytes };
            }
            var isSubmit = request.Method == HttpMethod.Post;
            return new(isSubmit ? HttpStatusCode.Accepted : HttpStatusCode.OK)
            {
                Content = new StringContent(JsonSerializer.Serialize(new
                {
                    id = "video_upstream_fixture", status = isSubmit ? "queued" : "completed", @object = "video",
                    model = "upstream-video-model"
                }), Encoding.UTF8, "application/json")
            };
        }
    }
}
