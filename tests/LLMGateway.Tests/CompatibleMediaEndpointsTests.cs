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
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace LLMGateway.Tests;

public sealed class CompatibleMediaEndpointsTests
{
    private const string PublicModelId = "Compatible Fixture/Media model";
    private const string LocalKey = "fixture-media-local-key";
    private const string ProviderKey = "fixture-media-upstream-key";

    [Theory]
    [InlineData(ModelType.ImageGeneration, "/v1/images/generations", "application/json")]
    [InlineData(ModelType.SpeechSynthesis, "/v1/audio/speech", "audio/wav")]
    [InlineData(ModelType.SpeechRecognition, "/v1/audio/transcriptions", "application/json")]
    public async Task Model_card_id_uses_the_selected_non_chat_protocol(ModelType type, string path, string mime)
    {
        using var upstream = new MediaUpstream(type, path);
        await using var app = GatewayHost.CreateHost("http://127.0.0.1:0",
            new LocalAppDataDirectoryProvider("LLMGateway", Path.Combine(Path.GetTempPath(), "compatible-media-fixture", Guid.NewGuid().ToString("N"))),
            null, services => services.AddSingleton<IProviderHttpClientResolver>(upstream));
        var store = app.Services.GetRequiredService<IStoredGatewayConfigurationRepository>();
        var protector = app.Services.GetRequiredService<IReversibleSecretProtector>();
        await store.InitializeAsync();
        await store.UpsertLocalApiKeyAsync(new("caller", "Caller", LocalApiKey.ComputeSecretHash(LocalKey), true, DateTime.UtcNow, null));
        await store.UpsertProviderAsync(new("compatible", "Compatible Fixture", "https://compatible.example/v1", protector.Protect(ProviderKey), true, 0,
            Protocol: UpstreamProtocol.Responses));
        await store.UpsertProviderModelAsync(new("media", "compatible", "upstream-media", "Media model", "{}", true, 0,
            Protocol: CompatibleModelProtocolPolicy.ProtocolFor(type), PrimaryModelType: type,
            ModelTypesJson: GatewayConfigurationJson.SerializeModelTypes([type])));
        await app.StartAsync();
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };

        using var unauthorized = await SendAsync(path, type, authorized: false);
        Assert.Equal(HttpStatusCode.Unauthorized, unauthorized.StatusCode);
        using var aliasRequest = await SendAsync(path, type, model: "upstream-media");
        Assert.Equal(HttpStatusCode.UnprocessableEntity, aliasRequest.StatusCode);
        Assert.Equal(0, upstream.Attempts);

        using var result = await SendAsync(path, type);
        Assert.Equal(HttpStatusCode.OK, result.StatusCode);
        Assert.Equal(mime, result.Content.Headers.ContentType?.MediaType);
        Assert.Equal(1, upstream.Attempts);
        Assert.False(result.Headers.Contains("X-LLMGateway-Trace-Id"));
        Assert.Equal(upstream.Response, await result.Content.ReadAsByteArrayAsync());

        upstream.Redirect = true;
        using var rejectedRedirect = await SendAsync(path, type);
        Assert.Equal(HttpStatusCode.BadGateway, rejectedRedirect.StatusCode);
        Assert.Equal(2, upstream.Attempts);
        if (type == ModelType.ImageGeneration)
        {
            upstream.Redirect = false;
            foreach (var invalidOutput in new[]
                     { """{"data":[{"b64_json":"bm90IGFuIGltYWdl"}]}""", """{"data":[{"b64_json":"bm90IGFuIGltYWdl","url":"https://asset.example/result.png"}]}""" })
            {
                upstream.OverrideResponse = Encoding.UTF8.GetBytes(invalidOutput);
                using var rejectedImage = await SendAsync(path, type);
                Assert.Equal(HttpStatusCode.BadGateway, rejectedImage.StatusCode);
                Assert.DoesNotContain("b64_json", await rejectedImage.Content.ReadAsStringAsync());
            }
        }

        async Task<HttpResponseMessage> SendAsync(string uri, ModelType operation, bool authorized = true, string model = PublicModelId)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, uri);
            if (authorized) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", LocalKey);
            if (operation == ModelType.SpeechRecognition)
            {
                var form = new MultipartFormDataContent();
                form.Add(new StringContent(model), "model");
                form.Add(new StringContent("zh"), "language");
                var wave = new ByteArrayContent(MediaUpstream.Wave);
                wave.Headers.ContentType = new MediaTypeHeaderValue("audio/wav");
                form.Add(wave, "file", "private-filename.wav");
                request.Content = form;
            }
            else
            {
                var body = operation == ModelType.SpeechSynthesis
                    ? JsonSerializer.Serialize(new { model, input = "test fixture", voice = "fixture", response_format = "wav" })
                    : JsonSerializer.Serialize(new { model, prompt = "test fixture", n = 1 });
                request.Content = new StringContent(body, Encoding.UTF8, "application/json");
            }
            return await client.SendAsync(request);
        }
    }

    private sealed class MediaUpstream : HttpMessageHandler, IProviderHttpClientResolver
    {
        internal static readonly byte[] Wave = [.. "RIFF"u8, 4, 0, 0, 0, .. "WAVE"u8];
        private readonly ModelType _type;
        private readonly string _path;
        private readonly HttpClient _client;
        internal int Attempts { get; private set; }
        internal bool Redirect { get; set; }
        internal byte[]? OverrideResponse { get; set; }
        internal byte[] Response => OverrideResponse ?? (_type switch
        {
            ModelType.SpeechSynthesis => Wave,
            ModelType.ImageGeneration => """{"data":[{"url":"https://asset.example/result.png"}]}"""u8.ToArray(),
            _ => """{"text":"fixture transcript"}"""u8.ToArray()
        });

        internal MediaUpstream(ModelType type, string path)
        {
            _type = type;
            _path = path;
            _client = new(this, disposeHandler: false);
        }

        public ProviderHttpClientLease AcquireClient(ProviderNetworkOptions options, ProviderHttpPurpose purpose)
        {
            Assert.Equal(ProviderHttpPurpose.SpecialTextInference, purpose);
            return new(_client);
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Attempts++;
            Assert.Equal("https://compatible.example" + _path, request.RequestUri!.AbsoluteUri);
            Assert.Equal(ProviderKey, request.Headers.Authorization?.Parameter);
            if (Redirect) return new(HttpStatusCode.Redirect) { Headers = { Location = new Uri("https://unauthorized.example/") } };
            if (_type == ModelType.SpeechRecognition)
            {
                var context = new DefaultHttpContext();
                var bytes = await request.Content!.ReadAsByteArrayAsync(cancellationToken);
                context.Request.ContentType = request.Content.Headers.ContentType!.ToString();
                context.Request.ContentLength = bytes.Length;
                using var stream = new MemoryStream(bytes);
                context.Request.Body = stream;
                var form = await context.Request.ReadFormAsync(cancellationToken);
                Assert.Equal("upstream-media", form["model"].ToString());
                Assert.Equal("zh", form["language"].ToString());
                var audio = Assert.Single(form.Files);
                Assert.Equal("audio.wav", audio.FileName);
                Assert.Equal(Wave.Length, audio.Length);
            }
            else
            {
                using var json = JsonDocument.Parse(await request.Content!.ReadAsByteArrayAsync(cancellationToken));
                Assert.Equal("upstream-media", json.RootElement.GetProperty("model").GetString());
                Assert.Equal("test fixture", json.RootElement.GetProperty(_type == ModelType.ImageGeneration ? "prompt" : "input").GetString());
            }
            var body = new ByteArrayContent(Response);
            body.Headers.ContentType = new MediaTypeHeaderValue(_type == ModelType.SpeechSynthesis ? "audio/wav" : "application/json");
            return new(HttpStatusCode.OK) { Content = body };
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) _client.Dispose();
            base.Dispose(disposing);
        }
    }
}
