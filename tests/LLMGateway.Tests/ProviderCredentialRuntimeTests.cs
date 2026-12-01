using LLMGateway.Core;
using LLMGateway.Infrastructure;
using LLMGateway.Infrastructure.Persistence;
using LLMGateway.Server;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Data.Sqlite;

namespace LLMGateway.Tests;

public sealed class ProviderCredentialRuntimeTests
{
    [Fact]
    public async Task Primary_backup_is_default_round_robin_is_explicit_and_protocol_mismatch_fails_closed()
    {
        var temporaryRoot = Path.Combine(Path.GetTempPath(), "LLMGateway.Tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temporaryRoot);
        try
        {
            var directories = new LocalAppDataDirectoryProvider("GatewayData", temporaryRoot);
            await using var app = GatewayHost.CreateHost("http://127.0.0.1:0", directories);
            await app.StartAsync();
            var repository = app.Services.GetRequiredService<SqliteGatewayConfigurationRepository>();
            var protector = app.Services.GetRequiredService<IReversibleSecretProtector>();
            var runtime = app.Services.GetRequiredService<GatewayRuntimeConfiguration>();
            const string providerId = "provider-multi-runtime";
            const string baseUrl = "https://provider.example/v1";
            await repository.UpsertProviderAsync(new StoredProvider(
                providerId, "Provider", baseUrl, protector.Protect("primary-secret"), true, 0,
                Protocol: UpstreamProtocol.ChatCompletions));

            var initial = await repository.LoadAsync();
            var primary = Assert.Single(initial.ProviderCredentials!);
            var secondary = new StoredProviderCredential(
                "credential-secondary", providerId, "Backup", protector.Protect("backup-secret"),
                baseUrl, UpstreamProtocol.ChatCompletions, Enabled: true, SortOrder: 10);
            await repository.SaveProviderCredentialsAsync(
                providerId, Assert.Single(initial.Providers).CredentialRevision,
                ProviderCredentialStrategy.PrimaryBackup,
                [primary with { Enabled = true }, secondary], primary.Id, legacyKeyIsUnconfigured: false);
            await runtime.ReloadAsync();

            var defaultSelection = runtime.SelectProviderCredential(providerId);
            Assert.Equal(primary.Id, defaultSelection.CredentialId);
            Assert.True(defaultSelection.AllowsAuthenticationFailover);
            var staleRoute = new Provider(providerId, "Provider", "https://provider.example/V1");
            var staleProtocol = new Provider(providerId, "Provider", baseUrl, protocol: UpstreamProtocol.Responses);
            var observedRoute = new Provider(providerId, "Provider", "https://PROVIDER.example/v1/");
            var excluded = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { primary.Id };
            Assert.Null(runtime.SelectAlternativeProviderCredential(staleRoute, excluded, primary.Id));
            Assert.Null(runtime.SelectAlternativeProviderCredential(staleProtocol, excluded, primary.Id));
            Assert.Equal(secondary.Id, runtime.SelectAlternativeProviderCredential(observedRoute, excluded, primary.Id)?.CredentialId);
            Assert.Equal("provider_credential_binding_mismatch", Assert.Throws<ProviderCredentialUnavailableException>(
                () => runtime.SelectProviderCredential(providerId, expectedRoute: staleRoute)).Code);

            var saved = await repository.LoadAsync();
            var provider = Assert.Single(saved.Providers);
            var credentials = saved.ProviderCredentials!.ToArray();
            await repository.SaveProviderCredentialsAsync(
                providerId, provider.CredentialRevision,
                ProviderCredentialStrategy.RoundRobin, credentials, primary.Id,
                legacyKeyIsUnconfigured: false);
            await runtime.ReloadAsync();

            Assert.Equal(primary.Id, runtime.SelectProviderCredential(providerId).CredentialId);
            Assert.Equal(secondary.Id, runtime.SelectProviderCredential(providerId).CredentialId);
            Assert.Equal(primary.Id, runtime.SelectProviderCredential(providerId).CredentialId);

            await using (var db = new GatewayDbContext(repository.DatabaseOptions))
            {
                var persistedPrimary = await db.ProviderCredentials.SingleAsync(row => row.Id == primary.Id);
                persistedPrimary.ProtocolBinding = UpstreamProtocol.Responses;
                await db.SaveChangesAsync();
            }
            await runtime.ReloadAsync();

            var mismatch = Assert.Throws<ProviderCredentialUnavailableException>(
                () => runtime.SelectProviderCredential(providerId, primary.Id));
            Assert.Equal("native_credential_unavailable", mismatch.Code);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(temporaryRoot, recursive: true);
        }
    }
}
