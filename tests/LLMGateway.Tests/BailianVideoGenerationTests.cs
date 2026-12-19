using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using LLMGateway.Core;
using LLMGateway.Core.Usage;
using LLMGateway.Infrastructure;
using LLMGateway.Infrastructure.Persistence;
using LLMGateway.Providers;
using LLMGateway.Server;
using LLMGateway.Server.Media;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace LLMGateway.Tests;

public sealed class BailianVideoGenerationTests
{
    private const string UpstreamId = "wan-task-123";
    private const string Prompt = "Confidential storyboard for a five-second establishing shot.";
    private const string Clip = "https://dashscope-result-bj.oss-cn-beijing.aliyuncs.com/out.mp4?Signature=test-only";
    private const string PlanKey = "sk-sp-video-fixture";
    private const string Accepted = """{"output":{"task_id":"wan-task-123","task_status":"PENDING"}}""";

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Submits_once_and_returns_result_only_to_the_submitter(bool explicitModel)
    {
        await using var app = GatewayHost.CreateHost("http://127.0.0.1:0", Directories());
        var repository = app.Services.GetRequiredService<IStoredGatewayConfigurationRepository>();
        var protector = app.Services.GetRequiredService<IReversibleSecretProtector>();
        await repository.InitializeAsync();
        await repository.UpsertProviderAsync(Provider("plan", protector.Protect(PlanKey), ProviderKind.BailianTokenPlan));
        var native = BailianNativeModelCatalog.VideoGeneration;
        var modelId = native.GetProviderModelId("plan");
        if (explicitModel)
            await repository.UpsertProviderModelAsync(new(modelId, "plan", native.UpstreamModelId,
                native.DisplayName, "{}", true, 0, PrimaryModelType: native.ModelType));
        var runtime = app.Services.GetRequiredService<GatewayRuntimeConfiguration>();
        await runtime.InitializeAsync();

        var success = JsonSerializer.Serialize(new { output = new
            { task_id = UpstreamId, task_status = "SUCCEEDED", video_url = Clip, orig_prompt = Prompt },
            usage = new { output_video_duration = 4.9, fps = 30 } });
        var fake = new StubHandler((HttpStatusCode.OK, Accepted), (HttpStatusCode.OK, success));
        var ledger = new InMemoryUsageLedger();
        var service = Make(app.Services, runtime, fake, ledger);

        var submission = await service.SubmitAsync("caller-A", "plan", Prompt, "9:16", CancellationToken.None, explicitModel ? modelId : null);
        Assert.Equal(202, submission.Status);
        Assert.Equal("pending", submission.State);
        Assert.NotNull(submission.JobId);
        Assert.NotEqual(UpstreamId, submission.JobId);
        Assert.Null(submission.VideoUrl);
        var first = Assert.Single(fake.Requests);
        Assert.Equal(HttpMethod.Post, first.Method);
        Assert.Equal(BailianMediaProvider.TokenPlanBaseUrl + BailianMediaProvider.VideoGenerationPath, first.Url);
        Assert.Equal("enable", first.AsyncHeader);
        Assert.Equal(PlanKey, first.Key);
        using var request = JsonDocument.Parse(first.Body!);
        Assert.Equal("wan3.0-video", request.RootElement.GetProperty("model").GetString());
        Assert.Equal(Prompt, request.RootElement.GetProperty("input").GetProperty("prompt").GetString());
        var parameters = request.RootElement.GetProperty("parameters");
        Assert.Equal("720P", parameters.GetProperty("resolution").GetString());
        Assert.Equal("9:16", parameters.GetProperty("ratio").GetString());
        Assert.Equal(5, parameters.GetProperty("duration").GetInt32());
        Assert.False(parameters.GetProperty("audio").GetBoolean());
        Assert.False(parameters.GetProperty("prompt_extend").GetBoolean());

        Assert.Equal(404, (await service.PollAsync("caller-B", submission.JobId!, CancellationToken.None)).Status);
        Assert.Single(fake.Requests);
        var answer = await service.PollAsync("caller-A", submission.JobId!, CancellationToken.None);
        Assert.Equal(200, answer.Status);
        Assert.Equal("succeeded", answer.State);
        Assert.Equal(Clip, answer.VideoUrl);
        Assert.Equal(4.9, answer.DurationSeconds);
        Assert.Equal(30, answer.Fps);
        Assert.Equal(429, (await service.PollAsync("caller-A", submission.JobId!, CancellationToken.None)).Status);
        Assert.Equal(2, fake.Requests.Count);
        var poll = fake.Requests[1];
        Assert.Equal(HttpMethod.Get, poll.Method);
        Assert.Equal(BailianMediaProvider.TokenPlanBaseUrl + BailianMediaProvider.VideoTaskPath + UpstreamId, poll.Url);
        Assert.Null(poll.AsyncHeader);

        var attempt = Assert.Single(Assert.Single(await ledger.GetRecentAsync()).Attempts);
        Assert.Equal(explicitModel ? modelId : null, attempt.ProviderModelId);
        Assert.Null(attempt.EstimatedCost);
        var serialized = JsonSerializer.Serialize(attempt);
        foreach (var secret in new[] { Prompt, Clip, PlanKey, UpstreamId })
            Assert.DoesNotContain(secret, serialized, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Query_does_not_use_a_rotated_credential_for_existing_jobs()
    {
        await using var app = GatewayHost.CreateHost("http://127.0.0.1:0", Directories());
        var repository = app.Services.GetRequiredService<IStoredGatewayConfigurationRepository>();
        var protector = app.Services.GetRequiredService<IReversibleSecretProtector>();
        await repository.InitializeAsync();
        var provider = Provider("plan", protector.Protect(PlanKey), ProviderKind.BailianTokenPlan);
        await repository.UpsertProviderAsync(provider);
        var runtime = app.Services.GetRequiredService<GatewayRuntimeConfiguration>();
        await runtime.InitializeAsync();
        var fake = new StubHandler((HttpStatusCode.OK, Accepted));
        var service = Make(app.Services, runtime, fake, new InMemoryUsageLedger());
        var submission = await service.SubmitAsync("caller", "plan", Prompt, "16:9", CancellationToken.None);
        Assert.Equal(202, submission.Status);

        await repository.UpsertProviderAsync(provider with { ProtectedApiKey = protector.Protect("sk-sp-replacement") });
        await runtime.ReloadAsync();
        var answer = await service.PollAsync("caller", submission.JobId!, CancellationToken.None);
        Assert.Equal(409, answer.Status);
        Assert.Equal("video_generation_provider_changed", answer.Error);
        Assert.Single(fake.Requests);
    }

    [Fact]
    public async Task Poll_does_not_rebind_an_explicit_job_when_native_row_is_disabled()
    {
        await using var app = GatewayHost.CreateHost("http://127.0.0.1:0", Directories());
        var repository = app.Services.GetRequiredService<IStoredGatewayConfigurationRepository>();
        var protector = app.Services.GetRequiredService<IReversibleSecretProtector>();
        await repository.InitializeAsync();
        await repository.UpsertProviderAsync(Provider("plan", protector.Protect(PlanKey), ProviderKind.BailianTokenPlan));
        var native = BailianNativeModelCatalog.VideoGeneration;
        var model = new StoredProviderModel(native.GetProviderModelId("plan"), "plan", native.UpstreamModelId,
            native.DisplayName, "{}", true, 0, PrimaryModelType: native.ModelType);
        await repository.UpsertProviderModelAsync(model);
        var runtime = app.Services.GetRequiredService<GatewayRuntimeConfiguration>();
        await runtime.InitializeAsync();
        var fake = new StubHandler((HttpStatusCode.OK, Accepted));
        var service = Make(app.Services, runtime, fake, new InMemoryUsageLedger());
        var submission = await service.SubmitAsync("caller", "plan", Prompt, "16:9", CancellationToken.None, model.Id);
        Assert.Equal(202, submission.Status);

        await repository.UpsertProviderModelAsync(model with { Enabled = false });
        await runtime.ReloadAsync();
        Assert.Equal(409, (await service.PollAsync("caller", submission.JobId!, CancellationToken.None)).Status);
        Assert.Equal(422, (await service.SubmitAsync("caller", "plan", Prompt, "16:9", CancellationToken.None)).Status);
        Assert.Single(fake.Requests);
    }

    [Fact]
    public async Task Routes_require_bearer_consent_and_reject_unbounded_or_unowned_input()
    {
        await using var app = GatewayHost.CreateHost("http://127.0.0.1:0", Directories());
        var repository = app.Services.GetRequiredService<IStoredGatewayConfigurationRepository>();
        var protector = app.Services.GetRequiredService<IReversibleSecretProtector>();
        await repository.InitializeAsync();
        await repository.UpsertLocalApiKeyAsync(new("local", "Local", LocalApiKey.ComputeSecretHash("test-local-key"), true, DateTime.UtcNow, null));
        await repository.SetAppSettingAsync(GatewayRuntimeConfiguration.DiagnosticsSettingKey, "true");
        await repository.UpsertProviderAsync(Provider("ordinary", protector.Protect("sk-ordinary-fixture"), ProviderKind.BailianPayAsYouGo));
        await app.StartAsync();

        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.First()) };
        const string route = BailianVideoGenerationEndpoints.Route;
        const string status = BailianVideoGenerationEndpoints.StatusRoute;
        var input = new { provider_id = "ordinary", prompt = Prompt };
        using var unauthorized = await client.PostAsJsonAsync(route, input);
        Assert.Equal(HttpStatusCode.Unauthorized, unauthorized.StatusCode);
        using var unauthorizedQuery = await client.PostAsJsonAsync(status, new { job_id = Guid.NewGuid().ToString("N") });
        Assert.Equal(HttpStatusCode.Unauthorized, unauthorizedQuery.StatusCode);

        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "test-local-key");
        using var consent = await client.PostAsJsonAsync(route, input);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, consent.StatusCode);
        Assert.False(consent.Headers.Contains("X-LLMGateway-Trace-Id"));
        Assert.True(consent.Headers.CacheControl?.NoStore == true);
        using var extra = await client.PostAsJsonAsync(route,
            new { input.provider_id, input.prompt, allow_cloud_processing = true, image_url = "https://example.test/a.png" });
        Assert.Equal(HttpStatusCode.BadRequest, extra.StatusCode);
        using var wrongMode = await client.PostAsJsonAsync(route,
            new { input.provider_id, input.prompt, allow_cloud_processing = true });
        Assert.Contains("bailian_token_plan_provider_required", await wrongMode.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        using var unknown = await client.PostAsJsonAsync(status, new { job_id = Guid.NewGuid().ToString("N") });
        Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
        Assert.False(unknown.Headers.Contains("X-LLMGateway-Trace-Id"));
    }

    [Theory]
    [InlineData("https://example.test/video.mp4", "different-task")]
    [InlineData("http://example.test/video.mp4", UpstreamId)]
    public async Task Poll_rejects_mismatched_task_or_unsafe_url_without_fetching(string url, string taskId)
    {
        await using var app = GatewayHost.CreateHost("http://127.0.0.1:0", Directories());
        var repository = app.Services.GetRequiredService<IStoredGatewayConfigurationRepository>();
        var protector = app.Services.GetRequiredService<IReversibleSecretProtector>();
        await repository.InitializeAsync();
        await repository.UpsertProviderAsync(Provider("plan", protector.Protect(PlanKey), ProviderKind.BailianTokenPlan));
        var runtime = app.Services.GetRequiredService<GatewayRuntimeConfiguration>();
        await runtime.InitializeAsync();
        var reply = JsonSerializer.Serialize(new { output = new { task_id = taskId, task_status = "SUCCEEDED", video_url = url } });
        var fake = new StubHandler((HttpStatusCode.OK, Accepted), (HttpStatusCode.OK, reply));
        var service = Make(app.Services, runtime, fake, new InMemoryUsageLedger());

        var submission = await service.SubmitAsync("caller", "plan", Prompt, "16:9", CancellationToken.None);
        Assert.Equal(202, submission.Status);
        var result = await service.PollAsync("caller", submission.JobId!, CancellationToken.None);
        Assert.Equal(502, result.Status);
        Assert.Equal("bailian_video_generation_invalid_response", result.Error);
        Assert.Null(result.VideoUrl);
        Assert.Equal(2, fake.Requests.Count);
    }

    [Fact]
    public void Job_registry_expires_leases_and_enforces_poll_interval()
    {
        var jobs = new BailianVideoJobs();
        var start = DateTimeOffset.UtcNow;
        var key = new BailianVideoJobs.Binding("plan", "key", 1, "synthetic");
        var id = jobs.Reserve("owner", key, start)!;
        Assert.Equal(404, jobs.BeginPoll(id, "owner", start).Status);
        jobs.Publish(id, UpstreamId, start);
        Assert.Equal(404, jobs.BeginPoll(id, "someone-else", start).Status);
        Assert.Equal(200, jobs.BeginPoll(id, "owner", start).Status);
        Assert.Equal(429, jobs.BeginPoll(id, "owner", start).Status);
        jobs.EndPoll(id, start);
        Assert.Equal(429, jobs.BeginPoll(id, "owner", start).Status);
        Assert.Equal(200, jobs.BeginPoll(id, "owner", start + BailianVideoJobs.PollInterval).Status);
        Assert.Equal(404, jobs.BeginPoll(id, "owner", start + BailianVideoJobs.Lifetime).Status);
    }

    private static StoredProvider Provider(string id, string key, ProviderKind kind)
        => new(id, "Bailian", BailianMediaProvider.BaseUrl(kind), key, true, 0, Kind: kind);

    private static BailianVideoGenerationService Make(IServiceProvider services,
        GatewayRuntimeConfiguration runtime, StubHandler handler, IUsageLedger ledger)
        => new(runtime, new StubFactory(handler), ledger,
            services.GetRequiredService<IProviderCredentialDispatchValidator>(), new BailianVideoJobs(),
            NullLogger<BailianVideoGenerationService>.Instance);

    private static LocalAppDataDirectoryProvider Directories() => new("LLMGateway",
        Path.Combine(Path.GetTempPath(), "gateway-bailian-video-" + Guid.NewGuid().ToString("N")));

    private sealed class StubFactory(StubHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name)
        {
            Assert.Equal(BailianVideoGenerationService.HttpClientName, name);
            return new HttpClient(handler, disposeHandler: false);
        }
    }

    private sealed record RequestInfo(HttpMethod Method, string Url, string? Key, string? AsyncHeader, string? Body);
    private sealed class StubHandler(params (HttpStatusCode Status, string Body)[] replies) : HttpMessageHandler
    {
        public List<RequestInfo> Requests { get; } = [];
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var (status, reply) = replies[Requests.Count];
            Requests.Add(new(request.Method, request.RequestUri!.AbsoluteUri,
                request.Headers.Authorization?.Parameter,
                request.Headers.TryGetValues("X-DashScope-Async", out var value) ? value.Single() : null,
                request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken)));
            return new HttpResponseMessage(status) { Content = new StringContent(reply) };
        }
    }
}
