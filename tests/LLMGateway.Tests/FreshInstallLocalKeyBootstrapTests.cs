using LLMGateway.Infrastructure;
using LLMGateway.Infrastructure.Persistence;
using LLMGateway.Core;
using LLMGateway.Server;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;

namespace LLMGateway.Tests;

public sealed class FreshInstallLocalKeyBootstrapTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "llmgw-initial-key", Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task Fresh_install_creates_recoverable_key_once_and_retries_failed_reload()
    {
        if (!OperatingSystem.IsWindows()) return;
        var directories = new LocalAppDataDirectoryProvider(dataDirectory: _root);
        var bootstrap = new FreshInstallLocalKeyBootstrap(directories);
        bootstrap.Prepare();
        var repository = new SqliteGatewayConfigurationRepository(directories);
        await repository.InitializeAsync();
        var keys = new LocalApiKeyService();
        var protector = new WindowsDpapiSecretProtector();
        await Assert.ThrowsAsync<InvalidOperationException>(() => bootstrap.CompleteAsync(repository, keys, protector,
            () => throw new InvalidOperationException("reload failed")));
        var initial = Assert.Single((await repository.LoadAsync()).LocalApiKeys);
        Assert.True(keys.VerifyKey(protector.Unprotect(initial.ProtectedRawKey!), initial.KeyHash));
        Assert.True(File.Exists(directories.GetFilePath("default-local-key.pending")));

        var restarted = new FreshInstallLocalKeyBootstrap(directories);
        restarted.Prepare();
        var reloaded = false;
        await restarted.CompleteAsync(repository, keys, protector, () => { reloaded = true; return Task.CompletedTask; });
        Assert.True(reloaded);
        Assert.Equal(initial.Id, Assert.Single((await repository.LoadAsync()).LocalApiKeys).Id);
        Assert.False(File.Exists(directories.GetFilePath("default-local-key.pending")));
    }

    [Fact]
    public async Task Existing_database_or_imported_disabled_key_is_not_replaced()
    {
        if (!OperatingSystem.IsWindows()) return;
        var directories = new LocalAppDataDirectoryProvider(dataDirectory: _root);
        var bootstrap = new FreshInstallLocalKeyBootstrap(directories);
        bootstrap.Prepare();
        var repository = new SqliteGatewayConfigurationRepository(directories);
        await repository.InitializeAsync();
        var keys = new LocalApiKeyService();
        await repository.UpsertLocalApiKeyAsync(new StoredLocalApiKey("legacy", "Legacy", keys.HashKey("legacy-key"), false, DateTime.UtcNow, null));
        await bootstrap.CompleteAsync(repository, keys, new WindowsDpapiSecretProtector(), () => Task.CompletedTask);
        Assert.False(Assert.Single((await repository.LoadAsync()).LocalApiKeys).Enabled);

        var existing = new FreshInstallLocalKeyBootstrap(directories);
        existing.Prepare();
        Assert.False(File.Exists(directories.GetFilePath("default-local-key.pending")));
    }

    [Fact]
    public async Task Existing_empty_database_does_not_get_a_default_key()
    {
        var directories = new LocalAppDataDirectoryProvider(dataDirectory: _root);
        var repository = new SqliteGatewayConfigurationRepository(directories);
        await repository.InitializeAsync();
        var bootstrap = new FreshInstallLocalKeyBootstrap(directories);
        bootstrap.Prepare();
        await bootstrap.CompleteAsync(repository, new LocalApiKeyService(), new WindowsDpapiSecretProtector(),
            () => throw new InvalidOperationException("No reload expected"));
        Assert.Empty((await repository.LoadAsync()).LocalApiKeys);
    }

    [Fact]
    public async Task Concurrent_initial_key_inserts_create_only_one_key()
    {
        if (!OperatingSystem.IsWindows()) return;
        var directories = new LocalAppDataDirectoryProvider(dataDirectory: _root);
        var repository = new SqliteGatewayConfigurationRepository(directories);
        await repository.InitializeAsync();
        var keys = new LocalApiKeyService();
        var protector = new WindowsDpapiSecretProtector();
        StoredLocalApiKey CreateKey()
        {
            var raw = keys.GenerateKey();
            return new StoredLocalApiKey(Guid.NewGuid().ToString("N"), "Default", keys.HashKey(raw), true, DateTime.UtcNow, null, protector.Protect(raw));
        }

        await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => repository.InsertInitialLocalApiKeyIfEmptyAsync(CreateKey())));
        Assert.Single((await repository.LoadAsync()).LocalApiKeys);
    }

    [Fact]
    public async Task Generated_key_authorizes_workbuddy_credential_endpoint_without_weakening_authentication()
    {
        if (!OperatingSystem.IsWindows()) return;
        var directories = new LocalAppDataDirectoryProvider(dataDirectory: _root);
        var bootstrap = new FreshInstallLocalKeyBootstrap(directories);
        bootstrap.Prepare();
        await using var app = GatewayHost.CreateHost("http://127.0.0.1:0", directories);
        await app.StartAsync();
        var repository = app.Services.GetRequiredService<SqliteGatewayConfigurationRepository>();
        await repository.UpsertProviderAsync(new StoredProvider("wb", "WorkBuddy", "https://copilot.tencent.com", "", true, 0, Kind: ProviderKind.WorkBuddyOAuth));
        var runtime = app.Services.GetRequiredService<GatewayRuntimeConfiguration>();
        await bootstrap.CompleteAsync(repository, new LocalApiKeyService(), new WindowsDpapiSecretProtector(), () => runtime.ReloadAsync());
        var stored = Assert.Single((await repository.LoadAsync()).LocalApiKeys);
        var raw = new WindowsDpapiSecretProtector().Unprotect(stored.ProtectedRawKey!);
        var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
        using var client = new HttpClient { BaseAddress = new Uri(address) };
        var payload = new { providerId = "wb", refreshToken = "synthetic-refresh-token" };
        using var missing = await client.PostAsJsonAsync("/admin/oauth/workbuddy/credential", payload);
        Assert.Equal(HttpStatusCode.Unauthorized, missing.StatusCode);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "sk-local-invalid");
        using var wrong = await client.PostAsJsonAsync("/admin/oauth/workbuddy/credential", payload);
        Assert.Equal(HttpStatusCode.Unauthorized, wrong.StatusCode);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", raw);
        using var accepted = await client.PostAsJsonAsync("/admin/oauth/workbuddy/credential", payload);
        Assert.Equal(HttpStatusCode.OK, accepted.StatusCode);
        await app.StopAsync();
    }

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }
}
