using System.Net;
using LLMGateway.Core;
using LLMGateway.Infrastructure;
using LLMGateway.Infrastructure.Persistence;
using LLMGateway.Providers.Codex;
using LLMGateway.Server.OAuth;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

namespace LLMGateway.Tests;

public sealed class CodexOAuthRuntimeConfigurationTests : IDisposable
{
    private readonly string _temporaryRoot = Path.Combine(Path.GetTempPath(), "LLMGateway.Tests", Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task Built_in_catalog_and_inference_use_aligned_version_while_preserving_advanced_override()
    {
        var repository = await CreateRepositoryAsync();
        var runtime = CreateRuntime(new ConfigurationBuilder().Build(), repository, new TestSecretProtector());
        await runtime.ReloadAsync();
        var handler = new CapturingHandler();
        var client = new CodexOAuthClient(new HttpClient(handler), runtime);

        var models = await client.DiscoverCodexModelsAsync(new OAuthAccountContext("account", null, "test-access"));

        Assert.Equal(new[] { "gpt-6.2-astra", "gpt-6.2-sol", "gpt-6.3-astra" }, models.Select(model => model.UpstreamModelId));
        var astra = models.Single(model => model.UpstreamModelId == "gpt-6.3-astra");
        Assert.Equal("GPT-6.3-Astra", astra.DisplayName);
        Assert.Equal(new[] { ReasoningEffort.Low, ReasoningEffort.Medium, ReasoningEffort.High, ReasoningEffort.XHigh, ReasoningEffort.Max }, astra.ReasoningEfforts);
        Assert.Contains("client_version=" + CodexOAuthDefaults.ModelsClientVersion, handler.LastRequestUri!.Query);
        Assert.Equal(handler.LastVersion, handler.LastClientVersion);
        Assert.Equal(CodexOAuthDefaults.ModelsClientVersion, handler.LastVersion);
        Assert.True(System.Version.Parse(handler.LastVersion!) >= new System.Version(0, 177, 4));
        Assert.Equal("codex_cli_rs/" + CodexOAuthDefaults.ModelsClientVersion, handler.LastUserAgent);
        Assert.Equal(CodexOAuthDefaults.ClientVersion, runtime.CompatibilityProfile.ClientVersion);
        Assert.Equal(CodexOAuthDefaults.UserAgent, runtime.CompatibilityProfile.UserAgent);
        Assert.Equal(runtime.ModelCatalogProfile.ClientVersion, runtime.CompatibilityProfile.ClientVersion);
        Assert.Equal(runtime.ModelCatalogProfile.UserAgent, runtime.CompatibilityProfile.UserAgent);

        var detected = "0.177.9";
        _ = await client.DiscoverCodexModelsAsync(new OAuthAccountContext("account", null, "test-access"),
            detectedClientVersion: detected);
        Assert.Equal(detected, handler.LastVersion);
        Assert.Equal(detected, handler.LastClientVersion);
        Assert.Equal("codex_cli_rs/" + detected, handler.LastUserAgent);

        _ = await client.DiscoverCodexModelsAsync(new OAuthAccountContext("account", null, "test-access"),
            detectedClientVersion: "0.177.9&client_version=9.9.9");
        Assert.Equal(CodexOAuthDefaults.ModelsClientVersion, handler.LastVersion);

        await repository.SetAppSettingAsync(CodexOAuthSettingKeys.UseBuiltInDefaults, "false");
        await repository.SetAppSettingAsync(CodexOAuthSettingKeys.ClientVersion, "0.155.7");
        await repository.SetAppSettingAsync(CodexOAuthSettingKeys.UserAgent, "custom-client/0.155.7");
        await runtime.ReloadAsync();
        var customModels = await client.DiscoverCodexModelsAsync(new OAuthAccountContext("account", null, "test-access"),
            detectedClientVersion: detected);
        Assert.Equal("gpt-6.1-sol", Assert.Single(customModels).UpstreamModelId);
        Assert.Equal("0.155.7", handler.LastVersion);
        Assert.Equal("custom-client/0.155.7", handler.LastUserAgent);
    }

    [Fact]
    public async Task Persisted_settings_override_static_configuration_and_decrypt_client_secret()
    {
        var protector = new TestSecretProtector();
        var repository = await CreateRepositoryAsync();
        var configuration = BuildConfiguration(clientId: "static-client", authorizationHost: "static-auth.example");
        var runtime = CreateRuntime(configuration, repository, protector);

        await runtime.ReloadAsync();

        Assert.True(runtime.IsOAuthConfigured);
        Assert.Equal("static-client", runtime.OAuthOptions.ClientId);
        Assert.Equal(new Uri("https://static-auth.example/authorize"), runtime.OAuthOptions.AuthorizationEndpoint);
        Assert.Equal("static-secret", runtime.OAuthOptions.ClientSecret);

        await repository.SetAppSettingAsync(
            CodexOAuthSettingKeys.AuthorizationEndpoint,
            "https://persisted-auth.example/authorize");
        await repository.SetAppSettingAsync(CodexOAuthSettingKeys.ClientId, "persisted-client");
        await repository.SetAppSettingAsync(CodexOAuthSettingKeys.ClientSecret, protector.Protect("persisted-secret"));
        await runtime.ReloadAsync();

        Assert.Equal("persisted-client", runtime.OAuthOptions.ClientId);
        Assert.Equal(new Uri("https://persisted-auth.example/authorize"), runtime.OAuthOptions.AuthorizationEndpoint);
        Assert.Equal("persisted-secret", runtime.OAuthOptions.ClientSecret);
    }

    [Fact]
    public async Task Plaintext_persisted_client_secret_is_not_used()
    {
        var repository = await CreateRepositoryAsync();
        var runtime = CreateRuntime(
            BuildConfiguration(clientId: "client", authorizationHost: "auth.example"),
            repository,
            new TestSecretProtector());

        await repository.SetAppSettingAsync(CodexOAuthSettingKeys.ClientSecret, "plaintext-secret");
        await runtime.ReloadAsync();

        Assert.True(runtime.IsOAuthConfigured);
        Assert.Null(runtime.OAuthOptions.ClientSecret);
    }

    [Fact]
    public async Task Built_in_mode_ignores_legacy_manual_overrides_until_advanced_mode_is_enabled()
    {
        var repository = await CreateRepositoryAsync();
        await repository.SetAppSettingAsync(CodexOAuthSettingKeys.ClientId, "legacy-client");
        await repository.SetAppSettingAsync(CodexOAuthSettingKeys.AuthorizationEndpoint, "https://legacy.example/authorize");
        await repository.SetAppSettingAsync(CodexOAuthSettingKeys.ResponsesEndpoint, "https://legacy.example/responses");

        var runtime = CreateRuntime(new ConfigurationBuilder().Build(), repository, new TestSecretProtector());
        await runtime.ReloadAsync();

        Assert.True(runtime.IsOAuthConfigured);
        Assert.Equal(CodexOAuthDefaults.ClientId, runtime.OAuthOptions.ClientId);
        Assert.Equal(CodexOAuthDefaults.AuthorizationEndpoint, runtime.OAuthOptions.AuthorizationEndpoint);
        Assert.Equal(CodexOAuthDefaults.ResponsesEndpoint, runtime.CompatibilityProfile.ResponsesEndpoint);
    }

    [Fact]
    public async Task Dynamic_clients_read_the_new_snapshot_after_reload()
    {
        var protector = new TestSecretProtector();
        var repository = await CreateRepositoryAsync();
        var runtime = CreateRuntime(
            BuildConfiguration(clientId: "first-client", authorizationHost: "first-auth.example"),
            repository,
            protector);
        await runtime.ReloadAsync();

        var oauthClient = new CodexOAuthClient(new HttpClient(), runtime);
        var first = oauthClient.BuildAuthorizationUri("state", "challenge", new Uri("http://127.0.0.1:1455/callback"));
        Assert.Contains("first-client", first.Query, StringComparison.Ordinal);
        Assert.Contains("first-auth.example", first.Host, StringComparison.Ordinal);

        await repository.SetAppSettingAsync(CodexOAuthSettingKeys.ClientId, "second-client");
        await repository.SetAppSettingAsync(CodexOAuthSettingKeys.AuthorizationEndpoint, "https://second-auth.example/authorize");
        await runtime.ReloadAsync();

        var second = oauthClient.BuildAuthorizationUri("state", "challenge", new Uri("http://127.0.0.1:1455/callback"));
        Assert.Contains("second-client", second.Query, StringComparison.Ordinal);
        Assert.Contains("second-auth.example", second.Host, StringComparison.Ordinal);

        var handler = new CapturingHandler();
        var responsesClient = new CodexResponsesClient(new HttpClient(handler), runtime);
        await using (await responsesClient.SendAsync("access-token", "{}", streaming: false)) { }
        Assert.Equal("https://codex.example/responses", handler.LastRequestUri?.ToString());
        Assert.Equal("llm-gateway-test", handler.LastOriginator);

        await repository.SetAppSettingAsync(CodexOAuthSettingKeys.ResponsesEndpoint, "https://second-codex.example/responses");
        await repository.SetAppSettingAsync(CodexOAuthSettingKeys.Originator, "second-originator");
        await runtime.ReloadAsync();

        await using (await responsesClient.SendAsync("access-token", "{}", streaming: false)) { }
        Assert.Equal("https://second-codex.example/responses", handler.LastRequestUri?.ToString());
        Assert.Equal("second-originator", handler.LastOriginator);
    }

    private async Task<SqliteGatewayConfigurationRepository> CreateRepositoryAsync()
    {
        var repository = new SqliteGatewayConfigurationRepository(new LocalAppDataDirectoryProvider("GatewayData", _temporaryRoot));
        await repository.InitializeAsync();
        return repository;
    }

    private static CodexOAuthRuntimeConfiguration CreateRuntime(
        IConfiguration configuration,
        IStoredGatewayConfigurationRepository repository,
        IReversibleSecretProtector protector)
        => new(configuration, repository, protector, NullLogger<CodexOAuthRuntimeConfiguration>.Instance);

    private static IConfiguration BuildConfiguration(string clientId, string authorizationHost)
        => new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
             {
                ["OAuth:Codex:UseBuiltInDefaults"] = "false",
                ["OAuth:Codex:AuthorizationEndpoint"] = $"https://{authorizationHost}/authorize",
                ["OAuth:Codex:TokenEndpoint"] = "https://token.example/token",
                ["OAuth:Codex:ClientId"] = clientId,
                ["OAuth:Codex:ClientSecret"] = "static-secret",
                ["OAuth:Codex:UserInfoEndpoint"] = "https://identity.example/userinfo",
                ["OAuth:Codex:DeviceAuthorizationEndpoint"] = "https://auth.example/device",
                ["OAuth:Codex:Scope"] = "openid offline_access",
                ["OAuth:Codex:ResponsesEndpoint"] = "https://codex.example/responses",
                ["OAuth:Codex:Originator"] = "llm-gateway-test",
                ["OAuth:Codex:UserAgent"] = "LLMGateway-Test/1.0",
                ["OAuth:Codex:ProtocolRevision"] = "2",
                ["OAuth:Codex:ProtocolProfileId"] = "test-profile"
            })
            .Build();

    public void Dispose()
    {
        try
        {
            Directory.Delete(_temporaryRoot, recursive: true);
        }
        catch
        {
            // Test cleanup failure must not hide the assertion result.
        }
    }

    private sealed class TestSecretProtector : IReversibleSecretProtector
    {
        public string Protect(string plaintext) => "protected:" + plaintext;

        public string Unprotect(string protectedValue)
        {
            if (!protectedValue.StartsWith("protected:", StringComparison.Ordinal))
            {
                throw new FormatException("The test secret is not protected.");
            }

            return protectedValue["protected:".Length..];
        }
    }

    private sealed class CapturingHandler : HttpMessageHandler
    {
        public string? LastVersion { get; private set; }
        public string? LastUserAgent { get; private set; }
        public Uri? LastRequestUri { get; private set; }
        public string? LastClientVersion { get; private set; }

        public string? LastOriginator { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            LastRequestUri = request.RequestUri;
            LastOriginator = request.Headers.TryGetValues("originator", out var values) ? values.SingleOrDefault() : null;
            LastVersion = request.Headers.TryGetValues("Version", out var versions) ? versions.SingleOrDefault() : null;
            LastUserAgent = request.Headers.UserAgent.ToString();
            LastClientVersion = ReadQueryParameter(request.RequestUri!, "client_version");
            // Replay catalog snapshots, not a claim about the minimum supported version.
            var responseBody = LastClientVersion == CodexOAuthDefaults.ModelsClientVersion
                ? """
                  {"models":[
                    {"slug":"gpt-6.2-sol","display_name":"GPT-6.2 Sol"},
                    {"slug":"gpt-6.2-astra","display_name":"GPT-6.2 Astra"},
                    {"slug":"gpt-6.3-astra","display_name":"GPT-6.3-Astra","visibility":"list","supported_in_api":true,
                     "supported_reasoning_levels":[{"effort":"low"},{"effort":"medium"},{"effort":"high"},
                       {"effort":"xhigh"},{"effort":"max"},{"effort":"ultra"},{"effort":"persistent"}]}
                  ]}
                  """
                : """{"models":[{"slug":"gpt-6.1-sol","display_name":"GPT-6.1 Sol"}]}""";
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(responseBody)
            });
        }

        private static string? ReadQueryParameter(Uri uri, string parameterName)
        {
            foreach (var part in uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                var pair = part.Split('=', 2);
                if (string.Equals(Uri.UnescapeDataString(pair[0]), parameterName, StringComparison.Ordinal))
                {
                    return pair.Length == 2 ? Uri.UnescapeDataString(pair[1]) : string.Empty;
                }
            }

            return null;
        }
    }
}
