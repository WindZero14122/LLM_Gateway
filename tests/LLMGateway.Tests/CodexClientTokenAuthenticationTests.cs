using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using LLMGateway.Core;
using LLMGateway.Infrastructure;
using LLMGateway.Infrastructure.Persistence;
using LLMGateway.Providers;
using LLMGateway.Server;
using LLMGateway.Server.OAuth;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using ZstdSharp;

namespace LLMGateway.Tests;

/// <summary>
/// The gateway accepts a local Codex client's ChatGPT token only when the
/// opt-in setting is on, and never in place of a wrong account header.
/// </summary>
public sealed class CodexClientTokenAuthenticationTests : IAsyncLifetime
{
    private const string RawLocalApiKey = "sk-local-auth-test";
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), "llm-gateway-codex-token-" + Guid.NewGuid().ToString("N"));
    private LocalAppDataDirectoryProvider _directories = null!;
    private WebApplication _app = null!;
    private HttpClient _client = null!;
    private readonly string _trustedToken = CodexClientTokenFactory.Create();
    private SqliteOAuthCredentialRepository _oauthRepository = null!;
    private RecordingCodexExecutor _executor = null!;

    public async Task InitializeAsync()
    {
        _directories = new LocalAppDataDirectoryProvider("LLMGateway", _tempDir);
        var repository = new SqliteGatewayConfigurationRepository(_directories);
        await repository.InitializeAsync();
        await repository.UpsertLocalApiKeyAsync(new StoredLocalApiKey(
            "auth-test-key",
            "Authentication tests",
            LocalApiKey.ComputeSecretHash(RawLocalApiKey),
            true,
            DateTime.UtcNow,
            null));
        await repository.SetAppSettingAsync("Codex.AcceptClientToken", "true");
        await repository.UpsertProviderAsync(new StoredProvider("auth-provider", "Auth test", "", "", true, 0, Kind: ProviderKind.CodexOAuth));
        await repository.UpsertProviderModelAsync(new StoredProviderModel("auth-model", "auth-provider", "gpt-test", "GPT test", "{}", true, 0));
        _oauthRepository = new SqliteOAuthCredentialRepository(_directories);
        var expires = DateTimeOffset.UtcNow.AddHours(1);
        var account = new OAuthAccount(CodexClientTokenFactory.AccountId, "auth-provider", OAuthProviderKind.Codex,
            "Test", null, null, true, OAuthAccountState.Ready, expires, null, null, null, null, null, "{}");
        await _oauthRepository.SaveAsync(account, new OAuthCredential(account.Id, new OAuthSecretProtector().Protect(_trustedToken),
            null, null, "Bearer", expires, null, 1));

        _app = GatewayHost.CreateHost("http://127.0.0.1:0", _directories);
        _executor = new RecordingCodexExecutor();
        _app.Use(async (context, next) =>
        {
            var services = context.RequestServices;
            context.RequestServices = new ExecutorOverrideServiceProvider(services, _executor);
            try { await next(); }
            finally { context.RequestServices = services; }
        });
        await _app.StartAsync();
        _client = new HttpClient { BaseAddress = new Uri(_app.Urls.First()) };
    }

    public async Task DisposeAsync()
    {
        _client?.Dispose();
        if (_app is not null)
        {
            await _app.StopAsync();
            await _app.DisposeAsync();
        }

        try
        {
            Directory.Delete(_tempDir, recursive: true);
        }
        catch
        {
        }
    }

    [Fact]
    public async Task A_codex_client_token_authenticates_the_responses_endpoint()
    {
        // Authentication comes first, so reaching the model lookup proves the
        // token was accepted; an empty catalog then answers 404, not 401.
        var response = await PostResponsesAsync(_trustedToken, CodexClientTokenFactory.AccountId);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync();
        Assert.Contains("model_not_found", body, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("/admin/oauth/codex/configuration")]
    [InlineData("/admin/oauth/workbuddy/status")]
    [InlineData("/admin/oauth/antigravity/status")]
    [InlineData("/admin/oauth/antigravity/usage")]
    [InlineData("/admin/providers/auth-provider/balance")]
    public async Task Inference_credentials_are_not_accepted_for_admin_reads(string path)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _trustedToken);
        request.Headers.Add("chatgpt-account-id", CodexClientTokenFactory.AccountId);

        using var response = await _client.SendAsync(request);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task An_oversized_codex_client_request_over_64_mib_returns_a_non_recoverable_413()
    {
        const long maxRequestBodyBytes = ResponsesRequestBodyBudget.CodexLimitBytes;
        var (statusCode, error) = await ResponsesOversizeTestSupport.SendOversizedAsync(
            _app.Services, "Bearer " + _trustedToken, CodexClientTokenFactory.AccountId, maxRequestBodyBytes + 1);

        Assert.Equal((int)HttpStatusCode.RequestEntityTooLarge, statusCode);
        Assert.Equal("request_too_large", error.GetProperty("code").GetString());
        var details = error.GetProperty("details");
        Assert.Equal("request_too_large", details.GetProperty("gateway_code").GetString());
        Assert.Equal(maxRequestBodyBytes, details.GetProperty("limit_bytes").GetInt64());
        Assert.Equal(maxRequestBodyBytes + 1, details.GetProperty("observed_bytes_lower_bound").GetInt64());
        Assert.Equal("content_length", details.GetProperty("failure_phase").GetString());
        Assert.False(details.GetProperty("retry_after_compaction").GetBoolean());
    }

    [Fact]
    public async Task Chunked_codex_request_over_64_mib_returns_structured_413()
    {
        const int chunkSize = 1024 * 1024;
        using var request = new HttpRequestMessage(HttpMethod.Post, "/v1/responses")
        {
            Version = HttpVersion.Version11,
            VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            Content = new ChunkedZeroContent(chunkSize, ResponsesRequestBodyBudget.CodexLimitBytes + 1)
        };
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        request.Headers.TransferEncodingChunked = true;
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _trustedToken);
        request.Headers.Add("chatgpt-account-id", CodexClientTokenFactory.AccountId);
        Assert.Null(request.Content.Headers.ContentLength);

        using var response = await _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
        var responseBody = await response.Content.ReadAsStringAsync();
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, response.StatusCode);
        using var document = JsonDocument.Parse(responseBody);
        var error = document.RootElement.GetProperty("error");
        Assert.Equal("request_too_large", error.GetProperty("code").GetString());
        var details = error.GetProperty("details");
        Assert.Equal("request_too_large", details.GetProperty("gateway_code").GetString());
        Assert.Equal(ResponsesRequestBodyBudget.CodexLimitBytes, details.GetProperty("limit_bytes").GetInt64());
        Assert.True(details.GetProperty("observed_bytes_lower_bound").GetInt64() > ResponsesRequestBodyBudget.CodexLimitBytes);
        Assert.Equal("request_body", details.GetProperty("failure_phase").GetString());
        Assert.False(details.GetProperty("retry_after_compaction").GetBoolean());
    }

    [Fact]
    public async Task Codex_client_can_send_a_zstd_image_body_over_20_mib_and_continue()
    {
        const int imageBytes = 32 * 1024 * 1024;
        var image = new byte[imageBytes];
        RandomNumberGenerator.Fill(image);
        var modelId = Assert.Single(_app.Services.GetRequiredService<GatewayCatalog>().GetEnabledModels()).PublicModelId;
        var firstBody = JsonSerializer.SerializeToUtf8Bytes(new
        {
            model = modelId,
            input = new[] { new { type = "message", role = "user", content = new object[] {
                new { type = "input_text", text = "Inspect this image" },
                new { type = "input_image", image_url = "data:image/png;base64," + Convert.ToBase64String(image) }
            } } }
        });
        var compressed = CompressZstd(firstBody);
        Assert.True(firstBody.Length > 30 * 1024 * 1024);
        Assert.True(compressed.Length > 20 * 1024 * 1024);
        Assert.True(compressed.Length > 30 * 1024 * 1024);

        using var firstRequest = CreateCodexRequest(compressed, zstd: true);
        using var firstResponse = await _client.SendAsync(firstRequest);
        var firstResponseBody = await firstResponse.Content.ReadAsStringAsync();
        Assert.True(firstResponse.IsSuccessStatusCode, firstResponseBody);
        using var firstResponseJson = JsonDocument.Parse(firstResponseBody);
        var responseId = firstResponseJson.RootElement.GetProperty("id").GetString();
        Assert.Equal("resp-mock-1", responseId);

        using var continuation = CreateCodexRequest(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new
        {
            model = modelId,
            previous_response_id = responseId,
            input = "Continue with the image findings."
        })));
        using var continuationResponse = await _client.SendAsync(continuation);
        var continuationBody = await continuationResponse.Content.ReadAsStringAsync();

        // The bounded replay store deliberately cannot retain this image history.
        Assert.Equal(HttpStatusCode.Conflict, continuationResponse.StatusCode);
        Assert.Contains("previous_response_unavailable", continuationBody);
        Assert.Single(_executor.Requests);

        // A full-history client can continue without depending on the rejected snapshot.
        var fullHistory = System.Text.Json.Nodes.JsonNode.Parse(firstBody)!.AsObject();
        fullHistory["input"]!.AsArray().Add(System.Text.Json.Nodes.JsonNode.Parse(
            "{\"type\":\"message\",\"role\":\"user\",\"content\":\"Continue with the image findings.\"}"));
        using var fullRequest = CreateCodexRequest(CompressZstd(Encoding.UTF8.GetBytes(fullHistory.ToJsonString())), zstd: true);
        using var fullResponse = await _client.SendAsync(fullRequest);
        Assert.True(fullResponse.IsSuccessStatusCode, await fullResponse.Content.ReadAsStringAsync());
        Assert.Equal(2, _executor.Requests.Count);
    }

    [Fact]
    public async Task A_token_with_a_different_account_header_is_still_unauthorized()
    {
        var response = await PostResponsesAsync(
            CodexClientTokenFactory.Create(),
            "11111111-2222-3333-4444-555555555555");

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync();
        Assert.Contains("invalid_local_api_key", body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_local_api_key_header_is_missing_without_any_bearer()
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/v1/responses")
        {
            Content = new StringContent("{\"model\":\"missing\",\"input\":\"hi\"}", System.Text.Encoding.UTF8, "application/json")
        };
        request.Headers.Add("chatgpt-account-id", CodexClientTokenFactory.AccountId);

        using var response = await _client.SendAsync(request);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync();
        Assert.Contains("local_api_key_required", body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_local_api_key_still_authenticates_the_responses_endpoint()
    {
        var response = await PostResponsesAsync(RawLocalApiKey, accountHeader: null);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync();
        Assert.Contains("model_not_found", body, StringComparison.Ordinal);
    }

    private async Task<HttpResponseMessage> PostResponsesAsync(string bearer, string? accountHeader)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/v1/responses")
        {
            Content = new StringContent("{\"model\":\"missing\",\"input\":\"hi\"}", System.Text.Encoding.UTF8, "application/json")
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        if (accountHeader is not null) request.Headers.Add("chatgpt-account-id", accountHeader);
        return await _client.SendAsync(request);
    }

    private HttpRequestMessage CreateCodexRequest(byte[] body, bool zstd = false)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/v1/responses") { Content = new ByteArrayContent(body) };
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        if (zstd) request.Content.Headers.ContentEncoding.Add("zstd");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _trustedToken);
        request.Headers.Add("chatgpt-account-id", CodexClientTokenFactory.AccountId);
        return request;
    }

    private static byte[] CompressZstd(byte[] bytes)
    {
        using var compressor = new Compressor();
        return compressor.Wrap(bytes).ToArray();
    }

    private sealed class ChunkedZeroContent(int chunkSize, long byteCount) : HttpContent
    {
        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context)
        {
            var buffer = new byte[chunkSize];
            for (var remaining = byteCount; remaining > 0; remaining -= chunkSize)
                await stream.WriteAsync(buffer.AsMemory(0, (int)Math.Min(remaining, chunkSize)));
        }

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }
    }

    private sealed class ExecutorOverrideServiceProvider(IServiceProvider inner, ICodexResponsesExecutor executor) : IServiceProvider
    {
        public object? GetService(Type serviceType) => serviceType == typeof(ICodexResponsesExecutor) ? executor : inner.GetService(serviceType);
    }

    private sealed class RecordingCodexExecutor : ICodexResponsesExecutor
    {
        public List<string> Requests { get; } = [];

        public Task<UpstreamResponse> ExecuteAsync(Provider provider, string accountId, string rawJson, bool streaming, CancellationToken cancellationToken = default)
        {
            Requests.Add(rawJson);
            var id = "resp-mock-" + Requests.Count;
            var response = $$"""{"id":"{{id}}","object":"response","status":"completed","output":[{"type":"message","role":"assistant","content":[{"type":"output_text","text":"ok"}]}]}""";
            return Task.FromResult(new UpstreamResponse(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(response, Encoding.UTF8, "application/json")
            }));
        }
    }

    [Fact]
    public async Task A_forged_signature_with_matching_account_claims_is_unauthorized()
    {
        var forged = _trustedToken[..(_trustedToken.LastIndexOf('.') + 1)] + "forged";
        using var response = await PostResponsesAsync(forged, CodexClientTokenFactory.AccountId);
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task Rotated_direct_codex_credential_rejects_old_bearer_and_accepts_current_bearer()
    {
        const string rotatedSubject = "rotated-codex-subject";
        var accountId = CodexClientTokenFactory.AccountId;
        var account = (await _oauthRepository.FindAccountAsync(accountId))!;
        var credential = (await _oauthRepository.GetCredentialAsync(accountId))!;
        var rotatedToken = CodexClientTokenFactory.Create(accountId, subject: rotatedSubject);
        var protector = new OAuthSecretProtector();

        await _oauthRepository.SaveAsync(
            account with { SubjectId = rotatedSubject },
            credential with
            {
                ProtectedAccessToken = protector.Protect(rotatedToken),
                ExpiresAtUtc = DateTimeOffset.UtcNow.AddHours(1),
                Revision = 1
            });

        using var oldTokenResponse = await PostResponsesAsync(_trustedToken, accountId);
        Assert.Equal(HttpStatusCode.Unauthorized, oldTokenResponse.StatusCode);

        using var currentTokenResponse = await PostResponsesAsync(rotatedToken, accountId);
        Assert.Equal(HttpStatusCode.NotFound, currentTokenResponse.StatusCode);
    }

    [Fact]
    public async Task An_unknown_account_cannot_self_authorize()
    {
        using var response = await PostResponsesAsync(CodexClientTokenFactory.Create(accountId: "unknown-review-account"), "unknown-review-account");
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task A_disabled_saved_account_cannot_authenticate()
    {
        var account = (await _oauthRepository.FindAccountAsync(CodexClientTokenFactory.AccountId))!;
        var credential = (await _oauthRepository.GetCredentialAsync(account.Id))!;
        await _oauthRepository.SaveAsync(account with { Enabled = false }, credential);
        using var response = await PostResponsesAsync(_trustedToken, account.Id);
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task Trusted_codex_credentials_remain_opt_in_and_are_not_anthropic_api_keys()
    {
        var authenticator = _app.Services.GetRequiredService<GatewayAuthenticator>();
        var request = CodexClientTokenFactory.CreateRequest(_trustedToken, CodexClientTokenFactory.AccountId);
        request.HttpContext.Connection.RemoteIpAddress = IPAddress.Loopback;
        Assert.True((await authenticator.AuthenticateAsync(request)).IsAuthenticated);
        Assert.NotNull(LLMGateway.Server.OAuth.CodexClientToken.GetAuthenticated(request.HttpContext));
        var codexPartition = GatewayAuthenticationPartitionAccessor.Get(request.HttpContext);
        var authenticatedToken = LLMGateway.Server.OAuth.CodexClientToken.GetAuthenticated(request.HttpContext)!;
        Assert.Equal(
            GatewayAuthenticationPartition.ForCodexClientToken(CodexClientTokenFactory.AccountId, authenticatedToken.SubjectId),
            codexPartition);
        Assert.False((await authenticator.AuthenticateAnthropicMessagesAsync(request)).IsAuthenticated);
        Assert.Null(LLMGateway.Server.OAuth.CodexClientToken.GetAuthenticated(request.HttpContext));
        Assert.Null(GatewayAuthenticationPartitionAccessor.Get(request.HttpContext));
        var localRequest = CodexClientTokenFactory.CreateRequest(RawLocalApiKey, null);
        Assert.True((await authenticator.AuthenticateAsync(localRequest)).IsAuthenticated);
        Assert.Equal(GatewayAuthenticationPartition.ForLocalApiKey("auth-test-key"), GatewayAuthenticationPartitionAccessor.Get(localRequest.HttpContext));
        Assert.NotEqual(codexPartition, GatewayAuthenticationPartitionAccessor.Get(localRequest.HttpContext));
        await new SqliteGatewayConfigurationRepository(_directories).SetAppSettingAsync("Codex.AcceptClientToken", "false");
        await _app.Services.GetRequiredService<GatewayRuntimeConfiguration>().ReloadAsync();
        Assert.False((await authenticator.AuthenticateAsync(request)).IsAuthenticated);
    }

    [Fact]
    public async Task Provider_keyed_codex_credential_requires_exact_account_subject_and_bearer()
    {
        const string effectiveAccountId = "provider-keyed-chatgpt-account";
        const string providerId = "auth-provider";
        const string subjectId = "provider-keyed-subject";
        var token = CodexClientTokenFactory.Create(effectiveAccountId, subjectId);
        var protector = new OAuthSecretProtector();
        var expiresAt = DateTimeOffset.UtcNow.AddHours(1);
        var account = new OAuthAccount(
            providerId,
            providerId,
            OAuthProviderKind.Codex,
            "Provider keyed account",
            "provider-keyed@example.test",
            subjectId,
            true,
            OAuthAccountState.Ready,
            expiresAt,
            null,
            null,
            null,
            null,
            null,
            $$"""{"chatgptAccountId":"{{effectiveAccountId}}"}""");
        var credential = new OAuthCredential(
            providerId,
            protector.Protect(token),
            null,
            null,
            "Bearer",
            expiresAt,
            null,
            1);
        await _oauthRepository.SaveAsync(account, credential);
        var validator = new CodexClientTokenValidator(_oauthRepository, protector, () => null);
        var request = CodexClientTokenFactory.CreateRequest(token, effectiveAccountId);
        request.HttpContext.Connection.RemoteIpAddress = IPAddress.Loopback;

        Assert.NotNull(await validator.ValidateAsync(request));

        await _oauthRepository.SaveAsync(
            account with { MetadataJson = """{"chatgptAccountId":"different-account"}""" },
            credential);
        Assert.Null(await validator.ValidateAsync(request));

        await _oauthRepository.SaveAsync(
            account with { SubjectId = "different-subject" },
            credential);
        Assert.Null(await validator.ValidateAsync(request));

        var missingSubjectToken = CodexClientTokenFactory.Create(effectiveAccountId, subject: null);
        await _oauthRepository.SaveAsync(
            account,
            credential with { ProtectedAccessToken = protector.Protect(missingSubjectToken) });
        request.Headers.Authorization = "Bearer " + missingSubjectToken;
        Assert.Null(await validator.ValidateAsync(request));

        await _oauthRepository.SaveAsync(account, credential);
        var differentBearer = token[..(token.LastIndexOf('.') + 1)] + "different-signature";
        request.Headers.Authorization = "Bearer " + differentBearer;
        Assert.Null(await validator.ValidateAsync(request));
    }

    [Fact]
    public async Task Legacy_codex_credential_uses_the_same_identity_as_exact_route_resolution()
    {
        var account = (await _oauthRepository.FindAccountAsync(CodexClientTokenFactory.AccountId))!;
        var credential = (await _oauthRepository.GetCredentialAsync(account.Id))!;
        var validator = new CodexClientTokenValidator(_oauthRepository, new OAuthSecretProtector(), () => null);
        var request = CodexClientTokenFactory.CreateRequest(_trustedToken, account.Id);
        request.HttpContext.Connection.RemoteIpAddress = IPAddress.Loopback;

        var claims = Assert.IsType<CodexClientToken>(await validator.ValidateAsync(request));
        await _oauthRepository.SaveAsync(account with { SubjectId = claims.SubjectId }, credential);
        Assert.NotNull(await validator.ValidateAsync(request));

        await _oauthRepository.SaveAsync(account with { SubjectId = "different-subject" }, credential);
        Assert.Null(await validator.ValidateAsync(request));

        await _oauthRepository.SaveAsync(account with { MetadataJson = """{"chatgptAccountId":"different-account"}""" }, credential);
        Assert.Null(await validator.ValidateAsync(request));
    }

    [Fact]
    public void Codex_client_authentication_partitions_distinguish_subjects_and_are_stable()
    {
        var first = GatewayAuthenticationPartition.ForCodexClientToken("account", "subject-a");
        var same = GatewayAuthenticationPartition.ForCodexClientToken("account", "subject-a");
        var other = GatewayAuthenticationPartition.ForCodexClientToken("account", "subject-b");
        var legacy = GatewayAuthenticationPartition.ForCodexClientToken("account");

        Assert.Equal(first, same);
        Assert.NotEqual(first, other);
        Assert.NotEqual(first, legacy);
    }

    [Fact]
    public async Task An_expired_saved_credential_cannot_authenticate()
    {
        var account = (await _oauthRepository.FindAccountAsync(CodexClientTokenFactory.AccountId))!;
        var credential = (await _oauthRepository.GetCredentialAsync(account.Id))!;
        await _oauthRepository.SaveAsync(account, credential with { ExpiresAtUtc = DateTimeOffset.UtcNow.AddSeconds(-1) });
        using var response = await PostResponsesAsync(_trustedToken, account.Id);
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task Local_profile_tokens_are_bound_to_file_contents_and_rotation()
    {
        const string accountId = "profile-only-review";
        var authPath = Path.Combine(_tempDir, "auth.json");
        var first = CodexClientTokenFactory.Create(accountId, subject: "first");
        var second = CodexClientTokenFactory.Create(accountId, subject: "second");
        async Task WriteProfile(string token) => await File.WriteAllTextAsync(authPath,
            JsonSerializer.Serialize(new { tokens = new { access_token = token, account_id = accountId } }));
        var validator = new LLMGateway.Server.OAuth.CodexClientTokenValidator(_oauthRepository, new OAuthSecretProtector(), () => authPath);
        var request = CodexClientTokenFactory.CreateRequest(first, accountId);
        request.HttpContext.Connection.RemoteIpAddress = IPAddress.Loopback;
        await WriteProfile(first);
        Assert.NotNull(await validator.ValidateAsync(request));
        await WriteProfile(second);
        Assert.Null(await validator.ValidateAsync(request));
        request.Headers.Authorization = "Bearer " + second;
        Assert.NotNull(await validator.ValidateAsync(request));
        request.HttpContext.Connection.RemoteIpAddress = IPAddress.Parse("192.0.2.1");
        Assert.Null(await validator.ValidateAsync(request));
        request.HttpContext.Connection.RemoteIpAddress = IPAddress.Loopback;
        await File.WriteAllTextAsync(authPath, "{malformed");
        Assert.Null(await validator.ValidateAsync(request));
        File.Delete(authPath);
        Assert.Null(await validator.ValidateAsync(request));
    }
}

