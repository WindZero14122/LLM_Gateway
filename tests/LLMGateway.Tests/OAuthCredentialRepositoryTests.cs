using LLMGateway.Core;
using LLMGateway.Infrastructure;
using LLMGateway.Infrastructure.Persistence;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using LLMGateway.Server.OAuth;

namespace LLMGateway.Tests;

public sealed class OAuthCredentialRepositoryTests
{
    [Fact]
    public async Task Exact_codex_resolution_uses_persisted_login_metadata_and_local_credential_key()
    {
        var root = Path.Combine(Path.GetTempPath(), "LLMGateway-OAuth-" + Guid.NewGuid().ToString("N"));
        var directories = new LocalDataDirectoryProvider(dataDirectory: root);
        var repository = new SqliteOAuthCredentialRepository(directories);
        try
        {
            await new SqliteGatewayConfigurationRepository(directories).InitializeAsync();
            await EnsureProviderAsync(directories);
            var account = Account() with
            {
                Id = "provider",
                MetadataJson = """{"chatgptAccountId":"upstream-account"}""",
            };
            await repository.SaveAsync(account, new OAuthCredential(account.Id, "protected-test-access", null,
                null, "Bearer", DateTimeOffset.UtcNow.AddHours(1), null, 1));
            var resolver = new CodexAccountResolver(repository);
            var token = new CodexClientToken("upstream-account", "subject", null, DateTimeOffset.UtcNow.AddHours(1));
            var provider = new Provider("provider", "Codex", string.Empty, ProviderKind.CodexOAuth);

            var localKey = await resolver.ResolveExactAsync(provider, token);

            Assert.Equal("provider", localKey);
            Assert.NotNull(await repository.GetCredentialAsync(localKey!));
            Assert.Null(await repository.FindAccountAsync(token.AccountId));
            Assert.Null(await resolver.ResolveExactAsync(provider, token with { AccountId = "other-account" }));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task Save_and_load_round_trips_account_and_protected_credential()
    {
        var root = Path.Combine(Path.GetTempPath(), "LLMGateway-OAuth-" + Guid.NewGuid().ToString("N"));
        var directories = new LocalDataDirectoryProvider(dataDirectory: root);
        var repository = new SqliteOAuthCredentialRepository(directories);
        var account = Account();
        var protector = new OAuthSecretProtector(new TestSecretProtector());
        var credential = new OAuthCredential(account.Id, protector.Protect("access"), protector.Protect("refresh"), null, "Bearer", DateTimeOffset.UtcNow.AddHours(1), "scope", 1);

        try
        {
            var configuration = new SqliteGatewayConfigurationRepository(directories);
            await configuration.InitializeAsync();
            await EnsureProviderAsync(directories);
            await repository.SaveAsync(account, credential);

            var loadedAccount = await repository.FindAccountAsync(account.Id);
            var loadedCredential = await repository.GetCredentialAsync(account.Id);

            Assert.Equal(account.Id, loadedAccount!.Id);
            Assert.Equal(OAuthAccountState.Ready, loadedAccount.State);
            Assert.Equal(credential.ProtectedAccessToken, loadedCredential!.ProtectedAccessToken);
            Assert.Equal("access", protector.Unprotect(loadedCredential.ProtectedAccessToken));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task Update_uses_revision_and_rejects_stale_writer()
    {
        var root = Path.Combine(Path.GetTempPath(), "LLMGateway-OAuth-" + Guid.NewGuid().ToString("N"));
        var directories = new LocalDataDirectoryProvider(dataDirectory: root);
        var repository = new SqliteOAuthCredentialRepository(directories);
        var configuration = new SqliteGatewayConfigurationRepository(directories);
        var account = Account();
        var credential = new OAuthCredential(account.Id, "access-v1", "refresh-v1", null, "Bearer", DateTimeOffset.UtcNow.AddHours(1), null, 1);

        try
        {
            await configuration.InitializeAsync();
            await EnsureProviderAsync(directories);
            await repository.SaveAsync(account, credential);
            await repository.UpdateCredentialAsync(credential with { ProtectedAccessToken = "access-v2", Revision = 2 }, 1);

            await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => repository.UpdateCredentialAsync(
                credential with { ProtectedAccessToken = "access-stale", Revision = 3 }, 1));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task Deleting_account_cascades_to_credential()
    {
        var root = Path.Combine(Path.GetTempPath(), "LLMGateway-OAuth-" + Guid.NewGuid().ToString("N"));
        var directories = new LocalDataDirectoryProvider(dataDirectory: root);
        var repository = new SqliteOAuthCredentialRepository(directories);
        var configuration = new SqliteGatewayConfigurationRepository(directories);
        var account = Account();

        try
        {
            await configuration.InitializeAsync();
            await EnsureProviderAsync(directories);
            await repository.SaveAsync(account, new OAuthCredential(account.Id, "access", null, null, "Bearer", DateTimeOffset.UtcNow.AddHours(1), null, 1));
            await repository.DeleteAsync(account.Id);

            Assert.Null(await repository.FindAccountAsync(account.Id));
            Assert.Null(await repository.GetCredentialAsync(account.Id));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    private static OAuthAccount Account()
        => new("oauth-account", "provider", OAuthProviderKind.Codex, "Codex", "user@example.test", "subject", true, OAuthAccountState.Ready,
            DateTimeOffset.UtcNow.AddHours(1), null, null, null, null, null, "{}");

    private static async Task EnsureProviderAsync(LocalDataDirectoryProvider directories)
    {
        var options = new DbContextOptionsBuilder<GatewayDbContext>()
            .UseSqlite($"Data Source={directories.GetFilePath("gateway.db")}")
            .Options;
        await using var db = new GatewayDbContext(options);
        db.Providers.Add(new ProviderRow
        {
            Id = "provider",
            Name = "OAuth test provider",
            BaseUrl = "https://provider.example.test",
            ProtectedApiKey = "dpapi:v1:test",
            Kind = ProviderKind.CodexOAuth,
            Enabled = true,
            CreatedAtUtc = DateTime.UtcNow,
            UpdatedAtUtc = DateTime.UtcNow
        });
        await db.SaveChangesAsync();
    }

    private sealed class TestSecretProtector : IBytesSecretProtector
    {
        public byte[] Protect(ReadOnlySpan<byte> plaintext) => plaintext.ToArray();
        public byte[] Unprotect(ReadOnlySpan<byte> protectedData) => protectedData.ToArray();
    }
}
