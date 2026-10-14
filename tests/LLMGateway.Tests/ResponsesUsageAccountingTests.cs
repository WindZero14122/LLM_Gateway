using System.Net;
using System.Text;
using LLMGateway.Core;
using LLMGateway.Core.Usage;
using LLMGateway.Infrastructure;
using LLMGateway.Infrastructure.Persistence;
using LLMGateway.Providers;
using LLMGateway.Server;
using LLMGateway.Server.OAuth;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace LLMGateway.Tests;

public sealed class ResponsesUsageAccountingTests
{
    [Theory]
    [InlineData("completed", true, false, false, 200, LogicalRequestStatus.Succeeded)]
    [InlineData("completed", true, false, false, 200, LogicalRequestStatus.Succeeded, 11)]
    [InlineData("completed", true, true, false, 200, LogicalRequestStatus.Succeeded)]
    [InlineData("completed", true, false, true, 200, LogicalRequestStatus.Succeeded)]
    [InlineData("completed", false, false, false, 200, LogicalRequestStatus.Succeeded)]
    [InlineData("failed", true, false, false, 502, LogicalRequestStatus.Failed)]
    [InlineData("failed", false, false, false, 502, LogicalRequestStatus.Failed)]
    [InlineData("incomplete", true, false, false, 502, LogicalRequestStatus.Failed)]
    [InlineData("in_progress", true, true, false, 499, LogicalRequestStatus.Cancelled)]
    [InlineData("in_progress", true, false, true, 502, LogicalRequestStatus.Failed)]
    public async Task Codex_endpoint_records_protocol_outcome_and_preserves_usage(
        string status, bool streaming, bool abort, bool disconnect, int expectedCode, LogicalRequestStatus expectedStatus, int delaySeconds = 0)
    {
        var root = Path.Combine(Path.GetTempPath(), "llmgateway-accounting-" + Guid.NewGuid().ToString("N"));
        try
        {
            var directories = new LocalAppDataDirectoryProvider("LLMGateway", root);
            var repository = new SqliteGatewayConfigurationRepository(directories);
            await repository.InitializeAsync();
            await repository.UpsertLocalApiKeyAsync(new StoredLocalApiKey("local", "Test", LocalApiKey.ComputeSecretHash("sk-test"), true, DateTime.UtcNow, null));
            await repository.UpsertProviderAsync(new StoredProvider("oauth", "OpenAI", "", "", true, 0, TimeoutSeconds: 10, Kind: ProviderKind.CodexOAuth));
            await repository.UpsertProviderModelAsync(new StoredProviderModel("model", "oauth", "gpt-test", "GPT", "{}", true, 0));
            await using var app = GatewayHost.CreateHost("http://127.0.0.1:0", directories);
            var services = app.Services;
            var runtime = services.GetRequiredService<GatewayRuntimeConfiguration>();
            await runtime.ReloadAsync();
            var catalog = services.GetRequiredService<GatewayCatalog>();
            var modelId = catalog.GetEnabledModels().Single().PublicModelId;
            var ledger = new InMemoryUsageLedger();
            using var cancellation = new CancellationTokenSource();
            var context = new DefaultHttpContext { RequestServices = services, RequestAborted = cancellation.Token };
            context.Request.Headers.Authorization = "Bearer sk-test";
            context.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(System.Text.Json.JsonSerializer.Serialize(new { model = modelId, input = "synthetic fixture", stream = streaming })));
            context.Response.Body = new MemoryStream();
            var json = $"{{\"status\":\"{status}\",\"error\":null,\"usage\":{{\"input_tokens\":10,\"input_tokens_details\":{{\"cached_tokens\":6}},\"output_tokens\":2,\"output_tokens_details\":{{\"reasoning_tokens\":1}},\"total_tokens\":12}}}}";
            var payload = streaming
                ? $"data: {{\"type\":\"response.{(status == "in_progress" ? "in_progress" : status)}\",\"response\":{json}}}\n\n"
                : json;
            var executor = new FakeExecutor(payload, streaming, abort ? cancellation : null, disconnect, delaySeconds);
            await ResponsesEndpoint.HandleAsync(context,
                services.GetRequiredService<GatewayAuthenticator>(), runtime, catalog,
                services.GetRequiredService<IHttpClientFactory>(), ledger,
                services.GetRequiredService<ILoggerFactory>(),
                services.GetRequiredService<ResponsesChatCompletionsAdapter>(), executor,
                new CodexAccountResolver(new FakeAccounts()),
                services.GetRequiredService<AntigravityResponsesAdapter>());

            var record = Assert.Single(await ledger.GetRecentAsync());
            Assert.Equal(expectedCode, record.FinalStatusCode);
            Assert.Equal(expectedStatus, record.FinalStatus);
            var attempt = Assert.Single(record.Attempts);
            Assert.Equal(expectedCode, attempt.StatusCode);
            Assert.Equal(expectedCode == 200, attempt.IsWinner);
            Assert.Equal(expectedCode == 499, attempt.WasCancelled);
            Assert.Equal(10, attempt.Tokens.InputTokens);
            Assert.Equal(6, attempt.Tokens.CachedReadTokens);
            Assert.Equal(2, attempt.Tokens.OutputTokens);
            Assert.Equal(1, attempt.Tokens.ReasoningTokens);
            Assert.Equal(12, attempt.Tokens.TotalTokens);
        }
        finally
        {
            // SQLite's process-local connection pool may still own this isolated
            // fixture file. Cleanup must not mask the protocol assertion.
            try { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); }
            catch (IOException) { }
        }
    }

    private sealed class FakeExecutor(string payload, bool streaming, CancellationTokenSource? abort, bool disconnect, int delaySeconds) : ICodexResponsesExecutor
    {
        public async Task<UpstreamResponse> ExecuteAsync(Provider provider, string accountId, string rawJson, bool requestStreaming, CancellationToken cancellationToken = default)
        {
            if (delaySeconds > 0) await Task.Delay(TimeSpan.FromSeconds(delaySeconds), cancellationToken);
            var content = new StreamContent(new TailActionStream(Encoding.UTF8.GetBytes(payload), abort, disconnect));
            content.Headers.ContentType = new(streaming ? "TEXT/EVENT-STREAM" : "application/json");
            return new UpstreamResponse(new HttpResponseMessage(HttpStatusCode.OK) { Content = content });
        }
    }

    private sealed class TailActionStream(byte[] bytes, CancellationTokenSource? abort, bool disconnect) : MemoryStream(bytes)
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (Position >= Length)
            {
                if (abort is not null)
                {
                    abort.Cancel();
                    return ValueTask.FromException<int>(new OperationCanceledException(cancellationToken));
                }
                if (disconnect) return ValueTask.FromException<int>(new IOException("synthetic disconnect"));
            }
            return base.ReadAsync(buffer, cancellationToken);
        }
    }

    private sealed class FakeAccounts : IOAuthCredentialRepository
    {
        public Task<OAuthAccount?> FindAccountAsync(string id, CancellationToken cancellationToken = default)
            => Task.FromResult<OAuthAccount?>(new OAuthAccount("account", "oauth", OAuthProviderKind.Codex, "Test", null, null, true, OAuthAccountState.Ready, DateTimeOffset.UtcNow.AddHours(1), null, null, null, null, null, "{}"));
        public Task<OAuthCredential?> GetCredentialAsync(string id, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task SaveAsync(OAuthAccount account, OAuthCredential credential, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task UpdateCredentialAsync(OAuthCredential credential, long expectedRevision, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task UpdateAccountStateAsync(string id, OAuthAccountState state, string? errorCode = null, DateTimeOffset? cooldownUntilUtc = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task DeleteAsync(string id, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }
}
