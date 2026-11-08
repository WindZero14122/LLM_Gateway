namespace LLMGateway.Infrastructure.Persistence;

/// <summary>Resumes default-key creation only for a database first created by this installation.</summary>
public sealed class FreshInstallLocalKeyBootstrap(IDataDirectoryProvider directories)
{
    private readonly string _databasePath = directories.GetFilePath("gateway.db");
    private readonly string _pendingPath = directories.GetFilePath("default-local-key.pending");

    // Call before anything opens the database. The marker permits recovery if startup
    // fails after SQLite creates the file but before the key has been stored.
    public void Prepare()
    {
        if (File.Exists(_pendingPath) || File.Exists(_databasePath)) return;
        using var marker = new FileStream(_pendingPath, FileMode.CreateNew, FileAccess.Write, FileShare.None);
    }

    // Run after legacy configuration import, before the runtime accepts the key.
    public async Task CompleteAsync(
        SqliteGatewayConfigurationRepository repository,
        ILocalApiKeyService keys,
        IReversibleSecretProtector protector,
        Func<Task> reloadRuntime,
        CancellationToken cancellationToken = default)
    {
        if (!File.Exists(_pendingPath)) return;
        var snapshot = await repository.LoadAsync(cancellationToken).ConfigureAwait(false);
        if (snapshot.LocalApiKeys.Count == 0)
        {
            var raw = keys.GenerateKey();
            await repository.InsertInitialLocalApiKeyIfEmptyAsync(new StoredLocalApiKey(
                "local-key-" + Guid.NewGuid().ToString("N"), "默认本机 Key",
                keys.HashKey(raw), true, DateTime.UtcNow, null, protector.Protect(raw)), cancellationToken).ConfigureAwait(false);
        }

        await reloadRuntime().ConfigureAwait(false);
        File.Delete(_pendingPath);
    }
}
