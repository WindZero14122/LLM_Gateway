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
            ClearDatabasePool(directories);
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
            ClearDatabasePool(directories);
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
            ClearDatabasePool(directories);
            Directory.Delete(root, recursive: true);
        }
    }

    [Theory]
    [InlineData(OAuthProviderKind.Codex)]
    [InlineData(OAuthProviderKind.Antigravity)]
    [InlineData(OAuthProviderKind.WorkBuddy)]
    public async Task Relogin_advances_credential_revision_and_blocks_stale_refresh_outcomes(OAuthProviderKind kind)
    {
        var root = Path.Combine(Path.GetTempPath(), "LLMGateway-OAuth-" + Guid.NewGuid().ToString("N"));
        var directories = new LocalDataDirectoryProvider(dataDirectory: root);
        var repository = new SqliteOAuthCredentialRepository(directories);
        var configuration = new SqliteGatewayConfigurationRepository(directories);
        var expiresAt = DateTimeOffset.UtcNow.AddHours(1);
        var account = Account() with { Id = "provider", Kind = kind, SubjectId = "old-subject", ExpiresAtUtc = expiresAt };
        var oldCredential = new OAuthCredential("provider", "old-access", "old-refresh", null, "Bearer", expiresAt, null, 1);
        var replacementCredential = oldCredential with
        {
            ProtectedAccessToken = "new-access",
            ProtectedRefreshToken = "new-refresh"
        };

        try
        {
            await configuration.InitializeAsync();
            await EnsureProviderAsync(directories);
            await repository.SaveAsync(account, oldCredential);
            await repository.SaveAsync(account with { SubjectId = "new-subject" }, replacementCredential);

            var persisted = await repository.GetCredentialAsync("provider");
            Assert.Equal(2, persisted!.Revision);
            Assert.Equal("new-access", persisted.ProtectedAccessToken);
            Assert.Equal("new-refresh", persisted.ProtectedRefreshToken);

            await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => repository.UpdateCredentialAsync(
                oldCredential with { ProtectedAccessToken = "stale-refresh-access", Revision = 2 },
                expectedRevision: oldCredential.Revision));

            Assert.False(await repository.TryCommitRefreshOutcomeAsync(account, oldCredential, null,
                OAuthAccountState.LoginRequired, "invalid_grant"));
            Assert.False(await repository.TryCommitRefreshOutcomeAsync(account, oldCredential,
                oldCredential with { ProtectedAccessToken = "stale-refresh-access", Revision = 2 }, OAuthAccountState.Ready));
            Assert.Equal(OAuthAccountState.Ready, (await repository.FindAccountAsync("provider"))!.State);
            Assert.Equal("new-subject", (await repository.FindAccountAsync("provider"))!.SubjectId);

            persisted = await repository.GetCredentialAsync("provider");
            Assert.Equal(2, persisted!.Revision);
            Assert.Equal("new-access", persisted.ProtectedAccessToken);

            var currentAccount = (await repository.FindAccountAsync("provider"))!;
            var refreshed = persisted with { ProtectedAccessToken = "new-access-refreshed", Revision = 3 };
            Assert.True(await repository.TryCommitRefreshOutcomeAsync(
                currentAccount, persisted, refreshed, OAuthAccountState.Ready));
            Assert.Equal(refreshed, await repository.GetCredentialAsync("provider"));
        }
        finally
        {
            ClearDatabasePool(directories);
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
            ClearDatabasePool(directories);
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task Arbitrary_oauth_errors_are_not_persisted_but_known_status_codes_are()
    {
        var root = Path.Combine(Path.GetTempPath(), "LLMGateway-OAuth-" + Guid.NewGuid().ToString("N"));
        var directories = new LocalDataDirectoryProvider(dataDirectory: root);
        var repository = new SqliteOAuthCredentialRepository(directories);
        const string sensitive = "synthetic_access_token";
        var account = Account() with { LastErrorCode = sensitive };
        try
        {
            await new SqliteGatewayConfigurationRepository(directories).InitializeAsync();
            await EnsureProviderAsync(directories);
            await repository.SaveAsync(account, new OAuthCredential(account.Id, "protected-fixture", null,
                null, "Bearer", DateTimeOffset.UtcNow.AddHours(1), null, 1));
            await using var connection = new SqliteConnection($"Data Source={directories.GetFilePath("gateway.db")};Pooling=False");
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = "SELECT LastErrorCode FROM oauth_accounts";
            Assert.Equal("unclassified_error", await command.ExecuteScalarAsync());
            await repository.UpdateAccountStateAsync(account.Id, OAuthAccountState.LoginRequired, "invalid_grant");
            Assert.Equal("invalid_grant", await command.ExecuteScalarAsync());
            await repository.UpdateAccountStateAsync(account.Id, OAuthAccountState.LoginRequired, sensitive);
            Assert.Equal("unclassified_error", await command.ExecuteScalarAsync());
        }
        finally
        {
            ClearDatabasePool(directories);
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

    private static void ClearDatabasePool(LocalDataDirectoryProvider directories)
    {
        using var connection = new SqliteConnection($"Data Source={directories.GetFilePath("gateway.db")}");
        SqliteConnection.ClearPool(connection);
    }

    private sealed class TestSecretProtector : IBytesSecretProtector
    {
        public byte[] Protect(ReadOnlySpan<byte> plaintext) => plaintext.ToArray();
        public byte[] Unprotect(ReadOnlySpan<byte> protectedData) => protectedData.ToArray();
    }
}
