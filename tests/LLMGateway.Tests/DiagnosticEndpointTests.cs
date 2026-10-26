using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using LLMGateway.Core;
using LLMGateway.Core.Diagnostics;
using LLMGateway.Infrastructure;
using LLMGateway.Infrastructure.Persistence;
using LLMGateway.Server;
using LLMGateway.Server.Diagnostics;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace LLMGateway.Tests;

public sealed class DiagnosticEndpointTests : IAsyncLifetime
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "llmgw-diagnostic-http-" + Guid.NewGuid().ToString("N"));
    private WebApplication _upstream = null!;
    private WebApplication _gateway = null!;
    private HttpClient _client = null!;
    private SqliteGatewayConfigurationRepository _repository = null!;
    private IDiagnosticStore _store = null!;
    private string _response = "{\"error\":{\"type\":\"invalid_request_error\",\"code\":\"upstream_refused\",\"message\":\"upstream rejected request\"}}";
    private string _contentType = "application/json";
    private int _upstreamStatus = 422;
    private bool _compress;
    private TaskCompletionSource? _upstreamEntered;
    private TaskCompletionSource? _releaseUpstream;

    public async Task InitializeAsync()
    {
        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        _upstream = builder.Build();
        _upstream.Urls.Add("http://127.0.0.1:0");
        _upstream.MapPost("/v1/responses", async context =>
        {
            _upstreamEntered?.TrySetResult();
            if (_releaseUpstream is not null) await _releaseUpstream.Task.WaitAsync(TimeSpan.FromSeconds(10));
            context.Response.StatusCode = _upstreamStatus;
            context.Response.ContentType = _contentType;
            context.Response.Headers["Retry-After"] = "3";
            context.Response.Headers["x-request-id"] = "upstream-original-id";
            if (_compress)
            {
                context.Response.Headers.ContentEncoding = "gzip";
                using var output = new MemoryStream();
                using (var gzip = new System.IO.Compression.GZipStream(output, System.IO.Compression.CompressionMode.Compress, true))
                    gzip.Write(Encoding.UTF8.GetBytes(_response));
                await context.Response.Body.WriteAsync(output.ToArray());
            }
            else await context.Response.WriteAsync(_response);
        });
        await _upstream.StartAsync();
        var directories = new LocalAppDataDirectoryProvider("LLMGateway", _root);
        _repository = new SqliteGatewayConfigurationRepository(directories);
        await _repository.InitializeAsync();
        await _repository.UpsertLocalApiKeyAsync(new StoredLocalApiKey("local", "Diagnostic test", LocalApiKey.ComputeSecretHash("sk-diag-test"), true, DateTime.UtcNow, null));
        await _repository.UpsertProviderAsync(new StoredProvider("provider", "Diagnostic test", _upstream.Urls.First() + "/v1",
            new WindowsDpapiSecretProtector().Protect("PRIVATE_PROVIDER_KEY"), true, 0, TimeoutSeconds: 17, Protocol: UpstreamProtocol.Responses));
        await _repository.UpsertProviderModelAsync(new StoredProviderModel("pm", "provider", "upstream-model", "Diagnostic model", "{}", true, 0));
        await _repository.UpsertExposedModelAsync(new StoredExposedModel("exposed", "diag-public", "Diagnostic public", "Direct", "pm", null, true, 0));
        _gateway = GatewayHost.CreateHost("http://127.0.0.1:0", directories);
        await _gateway.StartAsync();
        _store = _gateway.Services.GetRequiredService<IDiagnosticStore>();
        _client = new HttpClient { BaseAddress = new Uri(_gateway.Urls.First()) };
        _client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "sk-diag-test");
    }

    private async Task Enabled(string value = "true")
    {
        await _repository.SetAppSettingAsync(GatewayRuntimeConfiguration.DiagnosticsSettingKey, value);
        await _gateway.Services.GetRequiredService<GatewayRuntimeConfiguration>().ReloadAsync();
    }

    private Task<HttpResponseMessage> Send(string body = """{"model":"diag-public","input":"PRIVATE_PROMPT","reasoning":{"effort":"high"}}""")
        => _client.PostAsync("/v1/responses", new StringContent(body, Encoding.UTF8, "application/json"));

    [Fact]
    public async Task Default_off_preserves_the_upstream_error_and_creates_no_record()
    {
        using var response = await Send();
        Assert.Equal((HttpStatusCode)422, response.StatusCode);
        Assert.Equal(_response, await response.Content.ReadAsStringAsync());
        Assert.False(response.Headers.Contains(DiagnosticMiddleware.HeaderName));
        Assert.Equal(0, (await _store.GetStatusAsync()).Count);
    }

    [Fact]
    public async Task Upstream_error_contains_a_queryable_code_and_effective_configuration()
    {
        await Enabled();
        using var response = await Send();
        var text = await response.Content.ReadAsStringAsync();
        var code = Assert.Single(response.Headers.GetValues(DiagnosticMiddleware.HeaderName));
        Assert.Contains(code, text);
        Assert.Equal((HttpStatusCode)422, response.StatusCode);
        Assert.Equal(TimeSpan.FromSeconds(3), response.Headers.RetryAfter?.Delta);
        var record = await _store.FindAsync(code);
        Assert.NotNull(record);
        Assert.Equal("17", record.Configuration["route.pm.timeout_seconds"]);
        Assert.Equal("high", record.Configuration["downstream.reasoning.effort"]);
        Assert.Contains(record.Attempts, a => a.Configuration.GetValueOrDefault("model") == "upstream-model");
        var storedText = JsonSerializer.Serialize(record);
        Assert.DoesNotContain("PRIVATE_", storedText);
        Assert.DoesNotContain("sk-diag-test", storedText);
        Assert.Contains("upstream-original-id", storedText);
        // Subsequent configuration changes must not rewrite the saved incident snapshot.
        await Enabled("false");
        Assert.Equal("17", (await _store.FindAsync(code))!.Configuration["route.pm.timeout_seconds"]);
    }

    [Fact]
    public async Task Authentication_errors_are_traced_without_parsing_untrusted_request_bodies()
    {
        await Enabled();
        _client.DefaultRequestHeaders.Authorization = null;
        using var response = await Send("{PRIVATE_INVALID_JSON}");
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        var code = Assert.Single(response.Headers.GetValues(DiagnosticMiddleware.HeaderName));
        Assert.Contains(code, await response.Content.ReadAsStringAsync());
        var record = await _store.FindAsync(code);
        Assert.NotNull(record);
        Assert.DoesNotContain(record.Configuration.Keys, key => key.StartsWith("downstream."));
    }

    [Theory]
    [InlineData("unknown", 409, "unsupported_conversation_replay")]
    [InlineData("encrypted", 409, "opaque_agent_message_not_portable")]
    [InlineData("malformed", 400, "invalid_protocol_payload")]
    public async Task Replay_rejections_keep_original_index_and_trace_without_contacting_upstream(string itemKind, int status, string errorCode)
    {
        await _repository.SetAppSettingAsync(GatewayRuntimeConfiguration.PortableContextSettingKey, "true");
        await Enabled();
        _upstreamEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var item = itemKind switch
        {
            "encrypted" => """{"type":"agent_message","author":"PRIVATE_AUTHOR","recipient":"PRIVATE_RECIPIENT","content":[{"type":"input_text","text":"PRIVATE_HEADER"},{"type":"encrypted_content","encrypted_content":"PRIVATE_CIPHER"}]}""",
            "malformed" => """{"type":"agent_message","author":"PRIVATE_AUTHOR","recipient":"PRIVATE_RECIPIENT","content":[]}""",
            _ => """{"type":"PRIVATE_UNKNOWN_TYPE","text":"PRIVATE_BODY"}"""
        };
        using var response = await Send($$"""{"model":"diag-public","input":[{"type":"reasoning","encrypted_content":"PRIVATE_REASONING"},{{item}}]}""");
        var body = await response.Content.ReadAsStringAsync();
        Assert.Equal((HttpStatusCode)status, response.StatusCode);
        var traceId = Assert.Single(response.Headers.GetValues(DiagnosticMiddleware.HeaderName));
        using var error = JsonDocument.Parse(body);
        Assert.Equal(errorCode, error.RootElement.GetProperty("error").GetProperty("code").GetString());
        Assert.StartsWith("input[1]", error.RootElement.GetProperty("error").GetProperty("param").GetString());
        Assert.Contains(traceId, body);
        Assert.DoesNotContain("PRIVATE_", body);
        Assert.False(_upstreamEntered.Task.IsCompleted);
        var record = await _store.FindAsync(traceId);
        Assert.NotNull(record);
        Assert.Equal(status, record.StatusCode);
        Assert.Equal(errorCode, record.ErrorCode);
        Assert.Equal("replay_prepare", record.FailureStage);
        Assert.Equal("input[1].type", record.Configuration["replay.reject.parameter"]);
        Assert.Equal("False", record.Configuration["replay.reject.upstream_sent"]);
        Assert.DoesNotContain("PRIVATE_", JsonSerializer.Serialize(record));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_successful_http_status_with_a_stream_error_still_records_failure(bool compressed)
    {
        await Enabled();
        _compress = compressed;
        _upstreamStatus = 200;
        _contentType = "text/event-stream";
        _response = "event: response.failed\ndata: {\"type\":\"response.failed\",\"response\":{\"status\":\"failed\",\"error\":{\"code\":\"server_error\",\"message\":\"failed\"}}}\n\n";
        using var response = await Send("{\"model\":\"diag-public\",\"input\":\"test\",\"stream\":true}");
        var text = await response.Content.ReadAsStringAsync();
        var code = Assert.Single(response.Headers.GetValues(DiagnosticMiddleware.HeaderName));
        Assert.Contains(code, text);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(502, (await _store.FindAsync(code))!.StatusCode);
    }

    [Fact]
    public async Task Successful_responses_keep_their_body_and_only_return_a_header()
    {
        await Enabled();
        _upstreamStatus = 200;
        _response = "{\"id\":\"response-test\",\"object\":\"response\",\"status\":\"completed\",\"output\":[]}";
        using var response = await Send();
        Assert.Equal(_response, await response.Content.ReadAsStringAsync());
        Assert.True(response.Headers.Contains(DiagnosticMiddleware.HeaderName));
        Assert.Equal(0, (await _store.GetStatusAsync()).Count);
    }

    [Fact]
    public async Task Disabling_diagnostics_keeps_existing_compressed_error_passthrough()
    {
        _compress = true;
        using (var original = await Send())
        {
            Assert.Contains("gzip", original.Content.Headers.ContentEncoding);
            using var source = new MemoryStream(await original.Content.ReadAsByteArrayAsync());
            using var decoder = new System.IO.Compression.GZipStream(source, System.IO.Compression.CompressionMode.Decompress);
            using var reader = new StreamReader(decoder);
            Assert.Equal(_response, await reader.ReadToEndAsync());
            Assert.False(original.Headers.Contains(DiagnosticMiddleware.HeaderName));
        }
        await Enabled();
        using var diagnostic = await Send();
        Assert.Empty(diagnostic.Content.Headers.ContentEncoding);
        Assert.Contains(Assert.Single(diagnostic.Headers.GetValues(DiagnosticMiddleware.HeaderName)), await diagnostic.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task A_configuration_reload_during_the_request_does_not_change_the_incident_snapshot()
    {
        await Enabled();
        _upstreamEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        _releaseUpstream = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending = Send();
        try
        {
            await _upstreamEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await _repository.UpsertProviderAsync(new StoredProvider("provider", "Changed provider", _upstream.Urls.First() + "/v1",
                new WindowsDpapiSecretProtector().Protect("CHANGED_PRIVATE_KEY"), true, 0, TimeoutSeconds: 99, Protocol: UpstreamProtocol.Responses));
            await _gateway.Services.GetRequiredService<GatewayRuntimeConfiguration>().ReloadAsync();
        }
        finally { _releaseUpstream.TrySetResult(); }
        using var response = await pending;
        await response.Content.ReadAsStringAsync();
        var code = Assert.Single(response.Headers.GetValues(DiagnosticMiddleware.HeaderName));
        var record = await _store.FindAsync(code);
        Assert.NotNull(record);
        Assert.Equal("17", record.Configuration["route.pm.timeout_seconds"]);
        Assert.DoesNotContain("CHANGED_PRIVATE_KEY", JsonSerializer.Serialize(record));
    }

    [Theory]
    [InlineData("True")]
    [InlineData("1")]
    [InlineData("broken")]
    public async Task Only_exact_true_enables_diagnostics(string value)
    {
        await Enabled(value);
        using var response = await Send();
        Assert.False(response.Headers.Contains(DiagnosticMiddleware.HeaderName));
    }

    public async Task DisposeAsync()
    {
        _client?.Dispose();
        if (_gateway is not null) { await _gateway.StopAsync(); await _gateway.DisposeAsync(); }
        if (_upstream is not null) { await _upstream.StopAsync(); await _upstream.DisposeAsync(); }
        // SQLite's pooled connections can outlive a disposed host; do not interfere with other tests' pools.
        try { if (Directory.Exists(_root)) Directory.Delete(_root, true); } catch (IOException) { }
    }
}
