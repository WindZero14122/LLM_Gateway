using Microsoft.Data.Sqlite;

namespace LLMGateway.Infrastructure.Persistence;

/// <summary>
/// Reads the saved configuration watermark shared by all processes using this data directory.
/// The configuration repository must initialize/migrate the database before this is read.
/// </summary>
public sealed class GatewayConfigurationRevisionStore
{
    private readonly string _connectionString;

    public GatewayConfigurationRevisionStore(IDataDirectoryProvider directories)
    {
        ArgumentNullException.ThrowIfNull(directories);
        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = Path.GetFullPath(directories.GetFilePath("gateway.db")),
            Mode = SqliteOpenMode.ReadWrite,
            // Microsoft.Data.Sqlite uses synchronous native I/O. Bound the wait
            // for an exclusive writer; the watcher can retry transient failures.
            DefaultTimeout = 2,
        }.ToString();
    }

    public async Task<long> ReadSavedRevisionAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT SavedRevision FROM gateway_configuration_revision WHERE Id = 1;";
        var result = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        return result is long revision and >= 0
            ? revision
            : throw new InvalidOperationException("The gateway configuration revision singleton is missing.");
    }
}
