using System.Net;
using System.Net.Http.Headers;
using LLMGateway.Core;
using LLMGateway.Infrastructure;
using LLMGateway.Infrastructure.Persistence;
using LLMGateway.Providers;
using LLMGateway.Server;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;

namespace LLMGateway.Tests;

public sealed class AnthropicProtocolConfigurationTests
{
    [Fact]
    public void ProtocolValues_PreserveExistingNumericValues()
    {
        Assert.Equal(0, (int)UpstreamProtocol.ChatCompletions);
        Assert.Equal(1, (int)UpstreamProtocol.Responses);
        Assert.Equal(2, (int)UpstreamProtocol.AnthropicMessages);
    }

    [Fact]
    public async Task ProviderAndModelProtocol_RoundTripThroughSqliteWithoutSchemaChanges()
    {
        var directory = NewDirectory();
        try
        {
            var repository = new SqliteGatewayConfigurationRepository(new LocalAppDataDirectoryProvider("GatewayData", directory));
            await repository.InitializeAsync();
            await repository.UpsertProviderAsync(new StoredProvider(
                "anthropic", "Anthropic", "https://api.example/v1", "dpapi:v1:a2V5", true, 0,
                Protocol: UpstreamProtocol.AnthropicMessages));
            await repository.UpsertProviderAsync(new StoredProvider(
                "legacy", "Legacy", "https://legacy.example/v1", "dpapi:v1:a2V5", true, 1));
            await repository.UpsertProviderModelAsync(new StoredProviderModel(
                "model", "anthropic", "claude-test", "Claude Test", "{}", true, 0,
                Protocol: UpstreamProtocol.AnthropicMessages));

            var snapshot = await repository.LoadAsync();

            Assert.Equal(UpstreamProtocol.AnthropicMessages,
                snapshot.Providers.Single(provider => provider.Id == "anthropic").Protocol);
            Assert.Equal(UpstreamProtocol.ChatCompletions,
                snapshot.Providers.Single(provider => provider.Id == "legacy").Protocol);
            Assert.Equal(UpstreamProtocol.AnthropicMessages, Assert.Single(snapshot.ProviderModels).Protocol);
        }
        finally
        {
            DeleteDirectory(directory);
        }
    }

    [Fact]
    public void ExistingProviderDefaults_RemainChatExceptEstablishedResponsesProviders()
    {
        Assert.Equal(UpstreamProtocol.ChatCompletions,
            new Provider("chat", "Chat", "https://api.example/v1").Protocol);
        Assert.Equal(UpstreamProtocol.Responses,
            new Provider("codex", "Codex", "", ProviderKind.CodexOAuth).Protocol);
        Assert.Equal(UpstreamProtocol.Responses,
            new Provider("sensenova", "SenseNova", "https://api.example/v1", ProviderKind.SenseNovaResponsesApiKey).Protocol);

        var oldStoredProvider = new StoredProvider("legacy", "Legacy", "https://api.example/v1", "dpapi:v1:a2V5", true, 0);
        Assert.Null(oldStoredProvider.Protocol);
    }

    [Theory]
    [InlineData("https://api.anthropic.com", "https://api.anthropic.com/v1/messages")]
    [InlineData("https://api.anthropic.com/", "https://api.anthropic.com/v1/messages")]
    [InlineData("https://api.example/v1", "https://api.example/v1/messages")]
    [InlineData("https://api.example/v1/", "https://api.example/v1/messages")]
    [InlineData("https://api.example/v1/messages", "https://api.example/v1/messages")]
    [InlineData("https://api.example/v1/messages/", "https://api.example/v1/messages")]
    public void AnthropicEndpoint_AppendsOrDeduplicatesMessages(string baseUrl, string expected)
    {
        var provider = new Provider("anthropic", "Anthropic", baseUrl, protocol: UpstreamProtocol.AnthropicMessages);
        Assert.Equal(expected, ProviderUpstreamRequestFactory.AnthropicMessagesEndpoint(provider).ToString());
    }

    [Fact]
    public void AnthropicHeaders_PreserveNativeVersionAndBetaButNotConversionBeta()
    {
        var provider = new Provider("anthropic", "Anthropic", "https://api.example/v1");
        var incoming = new HeaderDictionary
        {
            ["anthropic-version"] = "2024-10-22",
            ["anthropic-beta"] = "prompt-caching-2024-07-31"
        };

        var native = ProviderUpstreamRequestFactory.AnthropicHeaders(provider, incoming)!;
        var converted = ProviderUpstreamRequestFactory.AnthropicHeaders(provider, incoming, preserveDownstreamVersion: false, streaming: true)!;

        Assert.Equal("2024-10-22", native["anthropic-version"]);
        Assert.Equal("prompt-caching-2024-07-31", native["anthropic-beta"]);
        Assert.Equal("2023-06-01", converted["anthropic-version"]);
        Assert.False(converted.ContainsKey("anthropic-beta"));
        Assert.Equal("text/event-stream", converted["Accept"]);
        Assert.StartsWith("LLMGateway/", native["User-Agent"]);
    }

    [Fact]
    public async Task UpstreamClient_UsesApiKeyHeaderWithoutAuthorization_AndKeepsBearerDefault()
    {
        HttpRequestMessage? captured = null;
        using var client = new HttpClient(new CaptureHandler(request =>
        {
            captured = request;
            return new HttpResponseMessage(HttpStatusCode.OK);
        }));
        var upstream = new OpenAiCompatibleUpstreamClient(client);

        using (await upstream.SendAsync(new UpstreamRequest(
                   new Uri("https://api.example/v1/messages"), "provider-secret", "{}", false,
                   Authentication: UpstreamAuthentication.ApiKeyHeader)))
        {
            Assert.Equal("provider-secret", captured!.Headers.GetValues("x-api-key").Single());
            Assert.Null(captured.Headers.Authorization);
        }
        captured?.Dispose();

        captured = null;
        using (await upstream.SendAsync(new UpstreamRequest(new Uri("https://api.example/v1/chat/completions"), "legacy-secret", "{}", false)))
        {
            Assert.Equal(new AuthenticationHeaderValue("Bearer", "legacy-secret"), captured!.Headers.Authorization);
        }
        captured?.Dispose();
    }

    [Fact]
    public async Task AnthropicAuthenticator_AcceptsMatchingKeyHeadersAndRejectsCodexTokenBypass()
    {
        var directory = NewDirectory();
        WebApplication? app = null;
        try
        {
            var directories = new LocalAppDataDirectoryProvider("LLMGateway", directory);
            var repository = new SqliteGatewayConfigurationRepository(directories);
            await repository.InitializeAsync();
            await repository.UpsertLocalApiKeyAsync(new StoredLocalApiKey(
                "test-key", "Test", LocalApiKey.ComputeSecretHash("sk-local-test"), true, DateTime.UtcNow, null));
            await repository.SetAppSettingAsync("Codex.AcceptClientToken", "true");
            app = GatewayHost.CreateHost("http://127.0.0.1:0", directories);
            await app.StartAsync();
            var authenticator = app.Services.GetRequiredService<GatewayAuthenticator>();

            var matching = new DefaultHttpContext();
            matching.Request.Headers.Authorization = "Bearer sk-local-test";
            matching.Request.Headers["x-api-key"] = "sk-local-test";
            Assert.True((await authenticator.AuthenticateAnthropicMessagesAsync(matching.Request)).IsAuthenticated);

            var mismatch = new DefaultHttpContext();
            mismatch.Request.Headers.Authorization = "Bearer sk-local-test";
            mismatch.Request.Headers["x-api-key"] = "different";
            Assert.Equal(GatewayAuthenticationStatus.InvalidKey,
                (await authenticator.AuthenticateAnthropicMessagesAsync(mismatch.Request)).Status);

            var tokenOnly = new DefaultHttpContext();
            tokenOnly.Request.Headers.Authorization = "Bearer " + CodexClientTokenFactory.Create();
            tokenOnly.Request.Headers["chatgpt-account-id"] = CodexClientTokenFactory.AccountId;
            Assert.Equal(GatewayAuthenticationStatus.InvalidKey,
                (await authenticator.AuthenticateAsync(tokenOnly.Request)).Status);
            Assert.NotEqual(GatewayAuthenticationStatus.Authenticated,
                (await authenticator.AuthenticateAnthropicMessagesAsync(tokenOnly.Request)).Status);
        }
        finally
        {
            if (app is not null)
            {
                await app.StopAsync();
                await app.DisposeAsync();
            }
            DeleteDirectory(directory);
        }
    }

    private static void DeleteDirectory(string directory)
    {
        SqliteConnection.ClearAllPools();
        for (var attempt = 0; attempt < 5; attempt++)
        {
            try
            {
                Directory.Delete(directory, recursive: true);
                return;
            }
            catch (IOException) when (attempt < 4)
            {
                Thread.Sleep(50);
            }
        }
    }

    private static string NewDirectory()
    {
        var directory = Path.Combine(Path.GetTempPath(), "llm-gateway-anthropic-config-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        return directory;
    }

    private sealed class CaptureHandler(Func<HttpRequestMessage, HttpResponseMessage> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(handler(request));
    }
}
