using System.Net;
using LLMGateway.Core;
using LLMGateway.Core.Quota;
using LLMGateway.Infrastructure;
using LLMGateway.Infrastructure.Persistence;
using LLMGateway.Providers;
using LLMGateway.Server;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace LLMGateway.Tests;

public sealed class GatewayRuntimeSnapshotTests
{
    [Fact]
    public void Snapshot_store_rejects_a_candidate_from_an_older_database_revision()
    {
        var snapshots = new GatewayRuntimeSnapshotStore(new HttpContextAccessor());
        var current = snapshots.Publish(GatewayRuntimeSnapshot.CreateEmpty(sourceConfigurationRevision: 7));

        var exception = Assert.Throws<InvalidOperationException>(
            () => snapshots.Publish(GatewayRuntimeSnapshot.CreateEmpty(sourceConfigurationRevision: 6)));

        Assert.Contains("stale", exception.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Same(current, snapshots.Published);
        Assert.Equal(1, current.Revision);
    }

    [Fact]
    public async Task Reload_publishes_one_revision_and_keeps_all_reads_pinned_to_request_snapshot()
    {
        var root = CreateTemporaryRoot();
        try
        {
            var directories = new LocalAppDataDirectoryProvider("GatewayData", root);
            await using var app = GatewayHost.CreateHost("http://127.0.0.1:0", directories);
            var repository = app.Services.GetRequiredService<SqliteGatewayConfigurationRepository>();
            var runtime = app.Services.GetRequiredService<GatewayRuntimeConfiguration>();
            var catalog = app.Services.GetRequiredService<GatewayCatalog>();
            var snapshots = app.Services.GetRequiredService<GatewayRuntimeSnapshotStore>();
            var httpAccessor = app.Services.GetRequiredService<IHttpContextAccessor>();
            var protector = app.Services.GetRequiredService<IReversibleSecretProtector>();

            await repository.InitializeAsync();
            await repository.UpsertProviderAsync(new StoredProvider(
                "provider-snapshot", "Snapshot Provider", "https://snapshot.example/v1",
                protector.Protect("snapshot-key"), true, 0));
            await repository.UpsertProviderModelAsync(new StoredProviderModel(
                "model-snapshot", "provider-snapshot", "upstream-model", "Snapshot Model", "{}", true, 0));
            await repository.UpsertExposedModelAsync(new StoredExposedModel(
                "exposed-snapshot", "public-v1", "Public Model", "Direct", "model-snapshot", null, true, 0));
            await repository.SetAppSettingAsync("Mcp.Enabled", "true");
            await runtime.ReloadAsync();

            var original = runtime.CurrentSnapshot;
            Assert.Equal(1, original.Revision);
            Assert.Equal(original.Revision, catalog.Revision);
            Assert.NotNull(catalog.FindEnabledByPublicModelId("public-v1"));
            Assert.True(original.McpEnabled);

            var context = new DefaultHttpContext();
            httpAccessor.HttpContext = context;
            Assert.Same(original, snapshots.CaptureForRequest(context));

            await repository.UpsertExposedModelAsync(new StoredExposedModel(
                "exposed-snapshot", "public-v2", "Public Model", "Direct", "model-snapshot", null, true, 0));
            await repository.SetAppSettingAsync("Mcp.Enabled", "false");
            var concurrentReloads = Enumerable.Range(0, 8).Select(_ => runtime.ReloadAsync()).ToArray();
            await Task.WhenAll(concurrentReloads);

            Assert.Same(original, runtime.CurrentSnapshot);
            Assert.Equal(original.Revision, catalog.Revision);
            Assert.NotNull(catalog.FindEnabledByPublicModelId("public-v1"));
            Assert.Null(catalog.FindEnabledByPublicModelId("public-v2"));
            Assert.True(runtime.McpEnabled);

            httpAccessor.HttpContext = null;
            var latest = runtime.CurrentSnapshot;
            Assert.True(latest.Revision > original.Revision);
            Assert.Equal(latest.Revision, catalog.Revision);
            Assert.Null(catalog.FindEnabledByPublicModelId("public-v1"));
            Assert.NotNull(catalog.FindEnabledByPublicModelId("public-v2"));
            Assert.False(runtime.McpEnabled);
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task Runtime_app_settings_and_provider_network_settings_share_one_database_revision()
    {
        var root = CreateTemporaryRoot();
        try
        {
            var directories = new LocalAppDataDirectoryProvider("GatewayData", root);
            var repository = new SqliteGatewayConfigurationRepository(directories);
            await repository.InitializeAsync();
            await repository.UpsertProviderAsync(new StoredProvider(
                "provider-settings", "Settings Provider", "https://settings.example/v1",
                "dpapi:v1:dGVzdA==", true, 0));
            var first = await repository.LoadRuntimeSnapshotAsync(["Search.Enabled"]);
            await repository.SetAppSettingAsync("Search.Enabled", "false");
            await repository.SetAppSettingAsync(ProviderNetworkSettings.Key("provider-settings"), "{\"mode\":\"Direct\"}");
            var second = await repository.LoadRuntimeSnapshotAsync(["Search.Enabled"]);

            Assert.True(second.ConfigurationRevision > first.ConfigurationRevision);
            Assert.Equal("false", second.AppSettings!["Search.Enabled"]);
            Assert.Equal("{\"mode\":\"Direct\"}", second.AppSettings[ProviderNetworkSettings.Key("provider-settings")]);
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task Revoked_provider_is_rejected_after_selection_and_before_any_upstream_send()
    {
        var fixture = await CreateCredentialFixtureAsync();
        var root = fixture.Root;
        try
        {
            var provider = Assert.IsType<Provider>(fixture.Catalog.FindProviderById("provider-dispatch"));
            var selection = fixture.Runtime.SelectProviderCredential(provider.Id, expectedRoute: provider);
            var stored = Assert.Single((await fixture.Repository.LoadAsync()).Providers);
            await fixture.Repository.UpsertProviderAsync(stored with { Enabled = false });

            var handler = new CountingHandler();
            using var client = new HttpClient(handler);
            var attempts = new UpstreamAttemptCollector();
            var request = CreateUpstreamRequest(provider, selection, attempts);
            var upstream = new OpenAiCompatibleUpstreamClient(client, credentialDispatchValidator: fixture.Validator);

            var exception = await Assert.ThrowsAsync<ProviderCredentialDispatchException>(() => upstream.SendAsync(request));

            Assert.Equal("provider_credential_unavailable", exception.Code);
            Assert.Equal(0, handler.RequestCount);
            Assert.Empty(attempts.Attempts);
        }
        finally
        {
            await fixture.App.DisposeAsync();
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task Rotated_provider_key_is_rejected_even_when_credential_identity_is_unchanged()
    {
        var fixture = await CreateCredentialFixtureAsync();
        var root = fixture.Root;
        try
        {
            var provider = Assert.IsType<Provider>(fixture.Catalog.FindProviderById("provider-dispatch"));
            var selection = fixture.Runtime.SelectProviderCredential(provider.Id, expectedRoute: provider);
            var stored = Assert.Single((await fixture.Repository.LoadAsync()).Providers);
            await fixture.Repository.UpsertProviderAsync(stored with { ProtectedApiKey = fixture.Protector.Protect("rotated-key") });

            var handler = new CountingHandler();
            using var client = new HttpClient(handler);
            var attempts = new UpstreamAttemptCollector();
            var request = CreateUpstreamRequest(provider, selection, attempts);
            var upstream = new OpenAiCompatibleUpstreamClient(client, credentialDispatchValidator: fixture.Validator);

            var exception = await Assert.ThrowsAsync<ProviderCredentialDispatchException>(() => upstream.SendAsync(request));

            Assert.Equal("provider_credential_changed", exception.Code);
            Assert.Equal(0, handler.RequestCount);
            Assert.Empty(attempts.Attempts);
        }
        finally
        {
            await fixture.App.DisposeAsync();
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task Search_dispatch_rejects_provider_kind_change()
    {
        var fixture = await CreateCredentialFixtureAsync();
        var root = fixture.Root;
        try
        {
            const string providerId = "search-dispatch";
            const string kind = "search-kind";
            const string endpoint = "https://search.example/api";
            await fixture.Repository.UpsertSearchProviderAsync(new StoredSearchProvider(
                providerId, "Search Provider", kind, endpoint, fixture.Protector.Protect("search-key"),
                0, 1, null, null, null, null, null, null, true, 0));

            var validator = Assert.IsAssignableFrom<ISearchProviderCredentialDispatchValidator>(fixture.Validator);
            var valid = await validator.ValidateSearchProviderAsync(providerId, kind, "search-key", endpoint);
            var changedKind = await validator.ValidateSearchProviderAsync(providerId, "other-kind", "search-key", endpoint);

            Assert.Null(valid);
            Assert.Equal("search_provider_changed", changedKind);
        }
        finally
        {
            await fixture.App.DisposeAsync();
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task Provider_balance_does_not_send_a_revoked_credential()
    {
        var fixture = await CreateCredentialFixtureAsync();
        var root = fixture.Root;
        try
        {
            const string baseUrl = "https://api.deepseek.com/v1";
            const string localApiKey = "sk-local-balance-test";
            await fixture.Repository.UpsertLocalApiKeyAsync(new StoredLocalApiKey(
                "balance-local", "Balance test", LocalApiKey.ComputeSecretHash(localApiKey), true,
                DateTime.UtcNow, null));
            await fixture.Runtime.ReloadAsync();

            var storedProvider = Assert.Single((await fixture.Repository.LoadAsync()).Providers);
            await fixture.Repository.UpsertProviderAsync(storedProvider with
            {
                BaseUrl = baseUrl,
                QuotaReferenceJson = GatewayConfigurationJson.SerializeQuotaReference(
                    ProviderQuotaReference.Default with { BalanceEnabled = true })
            });
            var configured = await fixture.Repository.LoadAsync();
            var provider = Assert.Single(configured.Providers);
            var credential = Assert.Single(configured.ProviderCredentials!);
            await fixture.Repository.SaveProviderCredentialsAsync(
                provider.Id, provider.CredentialRevision, ProviderCredentialStrategy.PrimaryBackup,
                [credential with { Enabled = false, BaseUrlBinding = baseUrl }], credential.Id,
                legacyKeyIsUnconfigured: false);

            var handler = new CountingHandler();
            using var httpClient = new HttpClient(handler);
            var context = new DefaultHttpContext
            {
                RequestServices = fixture.App.Services,
                Response = { Body = new MemoryStream() }
            };
            context.Connection.RemoteIpAddress = IPAddress.Loopback;
            context.Request.Headers.Authorization = "Bearer " + localApiKey;

            var endpoint = typeof(ProviderBalanceEndpoints).GetMethod(
                "GetBalanceAsync", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
            Assert.NotNull(endpoint);
            var invocation = (Task<IResult>)endpoint!.Invoke(null,
                [provider.Id, credential.Id, context,
                    fixture.App.Services.GetRequiredService<GatewayAuthenticator>(),
                    fixture.Repository, fixture.Protector, fixture.Validator,
                    new ProviderBalanceClient(httpClient), CancellationToken.None])!;
            var result = await invocation;
            await result.ExecuteAsync(context);

            Assert.Equal(StatusCodes.Status503ServiceUnavailable, context.Response.StatusCode);
            Assert.Contains("provider_credential_unavailable", await ReadResponseBodyAsync(context.Response));
            Assert.Equal(0, handler.RequestCount);
        }
        finally
        {
            await fixture.App.DisposeAsync();
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task Revoked_failover_key_is_not_sent_after_the_first_key_returns_401()
    {
        var fixture = await CreateCredentialFixtureAsync();
        var root = fixture.Root;
        try
        {
            var provider = Assert.IsType<Provider>(fixture.Catalog.FindProviderById("provider-dispatch"));
            var initial = await fixture.Repository.LoadAsync();
            var storedProvider = Assert.Single(initial.Providers);
            var primary = Assert.Single(initial.ProviderCredentials!);
            var secondary = new StoredProviderCredential(
                "credential-secondary", provider.Id, "Backup", fixture.Protector.Protect("backup-key"),
                provider.BaseUrl, UpstreamProtocol.ChatCompletions, Enabled: true, SortOrder: 10);
            await fixture.Repository.SaveProviderCredentialsAsync(
                provider.Id, storedProvider.CredentialRevision, ProviderCredentialStrategy.PrimaryBackup,
                [primary with { Enabled = true }, secondary], primary.Id, legacyKeyIsUnconfigured: false);
            await fixture.Runtime.ReloadAsync();

            provider = Assert.IsType<Provider>(fixture.Catalog.FindProviderById(provider.Id));
            var selection = fixture.Runtime.SelectProviderCredential(provider.Id, expectedRoute: provider);
            var attempts = new UpstreamAttemptCollector();
            var handler = new RevokingHandler(fixture.Repository, provider.Id, secondary.Id);
            using var client = new HttpClient(handler);
            var upstream = new OpenAiCompatibleUpstreamClient(client, credentialDispatchValidator: fixture.Validator);
            var request = new UpstreamRequest(
                new Uri("https://dispatch.example/v1/chat/completions"),
                selection.ApiKey,
                "{\"model\":\"m\",\"messages\":[]}",
                IsStreaming: false,
                ExecutionContext: new UpstreamExecutionContext(
                    provider.Kind,
                    provider.BaseUrl,
                    "m",
                    UpstreamProtocol.ChatCompletions,
                    AllowRetry: true,
                    AttemptCollector: attempts,
                    ProviderCredentialId: selection.CredentialId,
                    AuthenticationFailoverResolver: excluded => fixture.Runtime.SelectAlternativeProviderCredential(
                        provider, excluded, selection.CredentialId),
                    ProviderId: provider.Id,
                    ProviderCredentialRevision: selection.CredentialRevision,
                    ProviderProtocol: provider.Protocol));

            var exception = await Assert.ThrowsAsync<ProviderCredentialDispatchException>(() => upstream.SendAsync(request));

            Assert.Equal("provider_credential_changed", exception.Code);
            Assert.Equal(["Bearer original-key"], handler.AuthorizationValues);
            Assert.Equal((int)HttpStatusCode.Unauthorized, Assert.Single(attempts.Attempts).StatusCode);
        }
        finally
        {
            await fixture.App.DisposeAsync();
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    private static UpstreamRequest CreateUpstreamRequest(
        Provider provider,
        ProviderCredentialSelection selection,
        UpstreamAttemptCollector attempts)
        => new(
            new Uri("https://dispatch.example/v1/chat/completions"),
            selection.ApiKey,
            "{\"model\":\"m\",\"messages\":[]}",
            IsStreaming: false,
            ExecutionContext: new UpstreamExecutionContext(
                provider.Kind,
                provider.BaseUrl,
                "m",
                UpstreamProtocol.ChatCompletions,
                AllowRetry: true,
                AttemptCollector: attempts,
                ProviderCredentialId: selection.CredentialId,
                ProviderId: provider.Id,
                ProviderCredentialRevision: selection.CredentialRevision,
                ProviderProtocol: provider.Protocol));

    private static async Task<CredentialFixture> CreateCredentialFixtureAsync()
    {
        var root = CreateTemporaryRoot();
        var directories = new LocalAppDataDirectoryProvider("GatewayData", root);
        var app = GatewayHost.CreateHost("http://127.0.0.1:0", directories);
        var repository = app.Services.GetRequiredService<SqliteGatewayConfigurationRepository>();
        var runtime = app.Services.GetRequiredService<GatewayRuntimeConfiguration>();
        var catalog = app.Services.GetRequiredService<GatewayCatalog>();
        var validator = app.Services.GetRequiredService<IProviderCredentialDispatchValidator>();
        var protector = app.Services.GetRequiredService<IReversibleSecretProtector>();
        await repository.InitializeAsync();
        await repository.UpsertProviderAsync(new StoredProvider(
            "provider-dispatch", "Dispatch Provider", "https://dispatch.example/v1",
            protector.Protect("original-key"), true, 0));
        await runtime.ReloadAsync();
        return new CredentialFixture(root, app, repository, runtime, catalog, protector, validator);
    }

    private static string CreateTemporaryRoot()
    {
        var root = Path.Combine(Path.GetTempPath(), "GatewayRuntimeSnapshotTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        return root;
    }

    private static async Task<string> ReadResponseBodyAsync(HttpResponse response)
    {
        response.Body.Position = 0;
        using var reader = new StreamReader(response.Body);
        return await reader.ReadToEndAsync();
    }

    private sealed record CredentialFixture(
        string Root,
        Microsoft.AspNetCore.Builder.WebApplication App,
        SqliteGatewayConfigurationRepository Repository,
        GatewayRuntimeConfiguration Runtime,
        GatewayCatalog Catalog,
        IReversibleSecretProtector Protector,
        IProviderCredentialDispatchValidator Validator);

    private sealed class CountingHandler : HttpMessageHandler
    {
        public int RequestCount { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            RequestCount++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}") });
        }
    }

    private sealed class RevokingHandler(
        SqliteGatewayConfigurationRepository repository,
        string providerId,
        string revokedCredentialId) : HttpMessageHandler
    {
        public List<string?> AuthorizationValues { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            AuthorizationValues.Add(request.Headers.Authorization?.ToString());
            var snapshot = await repository.LoadAsync(cancellationToken);
            var provider = Assert.Single(snapshot.Providers);
            var credentials = snapshot.ProviderCredentials!.Select(credential =>
                credential.Id == revokedCredentialId ? credential with { Enabled = false } : credential).ToArray();
            await repository.SaveProviderCredentialsAsync(
                providerId, provider.CredentialRevision, provider.CredentialStrategy, credentials,
                provider.PrimaryCredentialId, legacyKeyIsUnconfigured: false, cancellationToken);
            return new HttpResponseMessage(HttpStatusCode.Unauthorized) { Content = new StringContent("{}") };
        }
    }
}
