using LLMGateway.Core;
using System.Collections.Concurrent;
using System.Data;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;

namespace LLMGateway.Infrastructure.Persistence;

public sealed record StoredProvider(string Id, string Name, string BaseUrl, string ProtectedApiKey, bool Enabled, int SortOrder, int TestConcurrency = 20, int? TimeoutSeconds = 30, ProviderKind Kind = ProviderKind.OpenAiCompatibleApiKey, string? QuotaReferenceJson = null, UpstreamProtocol? Protocol = null, ProviderCredentialStrategy CredentialStrategy = ProviderCredentialStrategy.LegacySingle, string? PrimaryCredentialId = null, int CredentialRevision = 0, bool ConfirmCredentialEndpointRebind = false);
public sealed record ProviderEditableMetadata(string Name, bool Enabled, int TestConcurrency, int? TimeoutSeconds);
public sealed record StoredProviderCredential(string Id, string ProviderId, string Alias, string ProtectedApiKey, string BaseUrlBinding, UpstreamProtocol ProtocolBinding, bool Enabled, int SortOrder, DateTime? LastTestedAtUtc = null, bool? LastTestSucceeded = null, string? LastTestCode = null);
public sealed record ProviderConfigurationSaveRequest(
    StoredProvider? Provider,
    string? ProviderId,
    int ExpectedCredentialRevision,
    ProviderCredentialStrategy CredentialStrategy,
    IReadOnlyList<StoredProviderCredential> Credentials,
    string? PrimaryCredentialId,
    bool LegacyKeyIsUnconfigured,
    string? AppSettingKey = null,
    string? AppSettingValue = null,
    StoredProvider? ExpectedProvider = null);
public sealed record StoredProviderModel(string Id, string ProviderId, string UpstreamModelId, string DisplayName, string CapabilitiesJson, bool Enabled, int SortOrder, string? PricingJson = null, string? PublicModelId = null, string? TestResultsJson = null, string? ReasoningEffortsJson = null, string? ReasoningHandlingJson = null, UpstreamProtocol? Protocol = null, bool UseFastMode = false, int? ContextWindowTokens = null, string? ModelTypesJson = null, ModelType? PrimaryModelType = null, string? CustomConnectionJson = null, string? DefaultParametersJson = null);
public sealed record StoredExposedModel(string Id, string PublicModelId, string DisplayName, string Kind, string? DirectProviderModelId, string? RaceConfigJson, bool Enabled, int SortOrder, string? RacePoolId = null);
public sealed record StoredLocalApiKey(
    string Id,
    string Name,
    string KeyHash,
    bool Enabled,
    DateTime CreatedAtUtc,
    DateTime? LastUsedAtUtc,
    string? ProtectedRawKey = null);
public sealed record StoredRacePoolMember(string Id, string PoolId, string ProviderModelId, int Priority, bool IsEnabled, RaceMemberStage Stage = RaceMemberStage.Competition);
public sealed record StoredRacePool(string Id, string Name, bool AllowUnknownCapabilities, IReadOnlyList<StoredRacePoolMember> Members, RaceFallbackMode FallbackMode = RaceFallbackMode.Serial, bool EnableInternalReuse = false, int CompetitionFirstOutputTimeoutSeconds = 30, int FallbackFirstOutputTimeoutSeconds = 30, ReasoningEffort? DefaultReasoningEffort = null);
public sealed record StoredSearchProvider(string Id, string Name, string Kind, string EndpointUrl, string ProtectedApiKey, int Priority, int Weight, decimal? CostPerSearch, int? DailyLimit, int? MonthlyLimit, long? TotalLimit, int? RequestsPerMinute, string? CustomJsonConfig, bool Enabled, int SortOrder);
public sealed record StoredSearchQuota(string ProviderId, int UsedToday, int UsedThisMonth, long TotalUsed, string LastResetDate, int ConsecutiveFailures, DateTime? CircuitBreakerUntilUtc);
public sealed record StoredProviderCredentialDispatchState(StoredProvider Provider, StoredProviderCredential? Credential);
public sealed record StoredGatewaySnapshot(
    IReadOnlyList<StoredProvider> Providers,
    IReadOnlyList<StoredProviderModel> ProviderModels,
    IReadOnlyList<StoredExposedModel> ExposedModels,
    IReadOnlyList<StoredLocalApiKey> LocalApiKeys,
    IReadOnlyList<StoredRacePool> RacePools,
    IReadOnlyList<StoredSearchProvider>? SearchProviders = null,
    IReadOnlyList<StoredSearchQuota>? SearchQuotas = null,
    IReadOnlyList<StoredProviderCredential>? ProviderCredentials = null,
    IReadOnlyDictionary<string, string?>? AppSettings = null,
    long ConfigurationRevision = 1,
    string ConfigurationFingerprint = "");

public interface IStoredGatewayConfigurationRepository
{
    Task InitializeAsync(CancellationToken cancellationToken = default);
    Task<StoredGatewaySnapshot> LoadAsync(CancellationToken cancellationToken = default);
    async Task<IReadOnlyList<StoredProviderModel>> ReadProviderModelBindingsAsync(string modelId, CancellationToken cancellationToken)
        => (await LoadAsync(cancellationToken).ConfigureAwait(false)).ProviderModels
            .Where(model => string.Equals(model.Id, modelId, StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
    async Task<StoredGatewaySnapshot> LoadRuntimeSnapshotAsync(
        IReadOnlyCollection<string> appSettingKeys,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(appSettingKeys);
        var snapshot = await LoadAsync(cancellationToken).ConfigureAwait(false);
        return snapshot with { AppSettings = await GetAppSettingsAsync(appSettingKeys.ToArray(), cancellationToken).ConfigureAwait(false) };
    }
    Task<long> GetConfigurationRevisionAsync(CancellationToken cancellationToken = default) => Task.FromResult(1L);
    async Task<bool> TryPublishIfConfigurationRevisionMatchesAsync(
        long expectedRevision,
        string expectedFingerprint,
        IReadOnlyCollection<string> appSettingKeys,
        Action publish,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(publish);
        var current = await LoadRuntimeSnapshotAsync(appSettingKeys, cancellationToken).ConfigureAwait(false);
        if (current.ConfigurationRevision != expectedRevision ||
            !string.Equals(current.ConfigurationFingerprint, expectedFingerprint, StringComparison.Ordinal))
            return false;
        publish();
        return true;
    }
    Task<StoredProviderCredentialDispatchState?> GetProviderCredentialForDispatchAsync(
        string providerId, string? credentialId, CancellationToken cancellationToken = default)
        => Task.FromResult<StoredProviderCredentialDispatchState?>(null);
    Task<StoredSearchProvider?> GetSearchProviderForDispatchAsync(
        string providerId, CancellationToken cancellationToken = default)
        => Task.FromResult<StoredSearchProvider?>(null);
    Task UpsertProviderAsync(StoredProvider provider, CancellationToken cancellationToken = default);
    Task<StoredProvider> SaveProviderMetadataAsync(
        StoredProvider expected, ProviderEditableMetadata metadata, CancellationToken cancellationToken = default)
        => throw new NotSupportedException("This repository does not support independent provider metadata saves.");
    Task SaveProviderCredentialsAsync(
        string providerId,
        int expectedRevision,
        ProviderCredentialStrategy strategy,
        IReadOnlyList<StoredProviderCredential> credentials,
        string? migratedLegacyCredentialId,
        bool legacyKeyIsUnconfigured,
        CancellationToken cancellationToken = default)
        => throw new NotSupportedException("This repository does not support multi-key provider credentials.");
    Task SaveProviderConfigurationAsync(
        ProviderConfigurationSaveRequest request,
        CancellationToken cancellationToken = default)
        => throw new NotSupportedException("This repository does not support atomic provider configuration saves.");
    Task UpdateProviderCredentialTestResultAsync(string providerId, string credentialId, bool succeeded, string resultCode, DateTime testedAtUtc, CancellationToken cancellationToken = default)
        => throw new NotSupportedException("This repository does not support provider credential test results.");
    Task SaveProviderAndAppSettingAsync(StoredProvider provider, string settingKey, string settingValue, CancellationToken cancellationToken = default)
        => throw new NotSupportedException("This repository does not support atomic provider-setting saves.");
    Task UpsertProviderModelAsync(StoredProviderModel providerModel, CancellationToken cancellationToken = default);
    Task SaveProviderModelConnectionAsync(StoredProviderModel expected, StoredProviderModel updated, CancellationToken cancellationToken = default)
        => throw new NotSupportedException("This repository does not support custom model connections.");
    Task MergeProviderModelTestResultsAsync(string providerModelId, CapabilityProfile capabilities, string testResultsJson, CancellationToken cancellationToken = default)
        => throw new NotSupportedException("This repository does not support atomic test-result merges.");
    Task UpsertExposedModelAsync(StoredExposedModel exposedModel, CancellationToken cancellationToken = default);
    Task ReorderRacePoolsAsync(IReadOnlyList<string> exposedModelIds, CancellationToken cancellationToken = default);
    Task UpsertLocalApiKeyAsync(StoredLocalApiKey localApiKey, CancellationToken cancellationToken = default);
    Task UpsertRacePoolAsync(StoredRacePool racePool, CancellationToken cancellationToken = default);
    Task SaveRacePoolAsync(StoredRacePool pool, StoredExposedModel exposed, CancellationToken cancellationToken = default)
        => throw new NotSupportedException("This repository does not support atomic race-pool saves.");
    Task<bool> RecordLocalApiKeyUseAsync(string localApiKeyId, DateTime usedAtUtc, CancellationToken cancellationToken = default);
    Task UpdateProviderQuotaReferenceAsync(string providerId, string? quotaReferenceJson, CancellationToken cancellationToken = default);
    Task DeleteProviderAsync(string providerId, CancellationToken cancellationToken = default);
    Task DeleteProviderModelAsync(string providerModelId, CancellationToken cancellationToken = default);
    Task DeleteExposedModelAsync(string exposedModelId, CancellationToken cancellationToken = default);
    Task DeleteLocalApiKeyAsync(string localApiKeyId, CancellationToken cancellationToken = default);
    Task DeleteRacePoolAsync(string racePoolId, CancellationToken cancellationToken = default);
    Task UpsertSearchProviderAsync(StoredSearchProvider provider, CancellationToken cancellationToken = default);
    Task DeleteSearchProviderAsync(string providerId, CancellationToken cancellationToken = default);
    Task UpdateSearchQuotaAsync(StoredSearchQuota quota, CancellationToken cancellationToken = default);
    Task<string?> GetAppSettingAsync(string key, CancellationToken cancellationToken = default);
    async Task<IReadOnlyDictionary<string, string?>> GetAppSettingsAsync(IReadOnlyList<string> keys, CancellationToken cancellationToken = default)
    {
        var values = new Dictionary<string, string?>();
        foreach (var key in keys) values[key] = await GetAppSettingAsync(key, cancellationToken).ConfigureAwait(false);
        return values;
    }
    Task SetAppSettingAsync(string key, string value, CancellationToken cancellationToken = default);
}

/// <summary>SQLite-backed configuration store. Provider credentials arrive already DPAPI-protected.</summary>
public sealed class SqliteGatewayConfigurationRepository : IStoredGatewayConfigurationRepository
{
    public const string ProviderCardOrderSettingKey = "Provider.CardOrder";

    public async Task ReorderProviderCardsAsync(IReadOnlyList<string> visibleIds, IReadOnlyList<string> persistedIds, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(visibleIds);
        ArgumentNullException.ThrowIfNull(persistedIds);
        if (visibleIds.Any(string.IsNullOrWhiteSpace) || visibleIds.Distinct(StringComparer.OrdinalIgnoreCase).Count() != visibleIds.Count)
            throw new ArgumentException("Provider order must contain unique nonempty IDs.", nameof(visibleIds));
        if (persistedIds.Any(string.IsNullOrWhiteSpace) || persistedIds.Distinct(StringComparer.OrdinalIgnoreCase).Count() != persistedIds.Count)
            throw new ArgumentException("Persisted provider IDs must be unique and nonempty.", nameof(persistedIds));
        await using var db = new GatewayDbContext(_options);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var rows = await db.Providers.ToListAsync(cancellationToken).ConfigureAwait(false);
        var indexById = visibleIds.Select((id, index) => (id, index)).ToDictionary(x => x.id, x => x.index, StringComparer.OrdinalIgnoreCase);
        var persisted = new HashSet<string>(persistedIds, StringComparer.OrdinalIgnoreCase);
        var current = rows.Where(row => row.Id is not ("provider-builtin-sensenova" or "provider-builtin-sensenova-legacy"))
            .Select(row => row.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (!persisted.SetEquals(current) || persisted.Any(id => !indexById.ContainsKey(id)))
            throw new InvalidOperationException("The provider list changed while sorting.");
        // Retired providers may intentionally be hidden. Preserve their existing order.
        foreach (var row in rows)
            if (indexById.TryGetValue(row.Id, out var index)) row.SortOrder = checked(index * 10);
        var setting = await db.AppSettings.FindAsync([ProviderCardOrderSettingKey], cancellationToken).ConfigureAwait(false)
            ?? new AppSettingRow { Key = ProviderCardOrderSettingKey };
        setting.Value = System.Text.Json.JsonSerializer.Serialize(visibleIds);
        setting.UpdatedAtUtc = DateTime.UtcNow;
        if (db.Entry(setting).State == EntityState.Detached) db.AppSettings.Add(setting);
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task ReorderProviderModelsAsync(string providerId, IReadOnlyList<string> modelIds, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(providerId);
        ArgumentNullException.ThrowIfNull(modelIds);
        if (modelIds.Any(string.IsNullOrWhiteSpace) || modelIds.Distinct(StringComparer.OrdinalIgnoreCase).Count() != modelIds.Count)
            throw new ArgumentException("Model order must contain unique nonempty IDs.", nameof(modelIds));
        await using var db = new GatewayDbContext(_options);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var rows = await db.ProviderModels.Where(row => row.ProviderId == providerId).ToListAsync(cancellationToken).ConfigureAwait(false);
        var indexById = modelIds.Select((id, index) => (id, index)).ToDictionary(x => x.id, x => x.index, StringComparer.OrdinalIgnoreCase);
        if (rows.Count != modelIds.Count || rows.Any(row => !indexById.ContainsKey(row.Id)))
            throw new InvalidOperationException("The provider's model list changed while sorting.");
        foreach (var row in rows) row.SortOrder = checked(indexById[row.Id] * 10);
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }
    private const string BuiltInAntigravityOAuthProviderId = "provider-builtin-antigravity-oauth";
    private const string BuiltInCodexOAuthProviderId = "provider-builtin-codex-oauth";
    private const string LegacyCodexOAuthProviderName = "GPT OAuth";
    private const string OpenAIOAuthProviderName = "OpenAI OAuth";
    private const string LegacyAntigravityOAuthProviderName = "Antigravity OAuth";
    private const string LegacyGeminiOAuthProviderName = "Gemini OAuth";
    private const string GoogleOAuthProviderName = "Google OAuth";
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> MigrationLocks = new(StringComparer.OrdinalIgnoreCase);
    private readonly DbContextOptions<GatewayDbContext> _options;

    internal DbContextOptions<GatewayDbContext> DatabaseOptions => _options;
    private readonly string _databasePath;

    public SqliteGatewayConfigurationRepository(IDataDirectoryProvider dataDirectories)
    {
        ArgumentNullException.ThrowIfNull(dataDirectories);
        _databasePath = Path.GetFullPath(dataDirectories.GetFilePath("gateway.db"));
        _options = new DbContextOptionsBuilder<GatewayDbContext>().UseSqlite($"Data Source={_databasePath}").Options;
    }

    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        var migrationLock = MigrationLocks.GetOrAdd(_databasePath, static _ => new SemaphoreSlim(1, 1));
        await migrationLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var db = new GatewayDbContext(_options);
            await db.Database.MigrateAsync(cancellationToken).ConfigureAwait(false);

            await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
            var legacyCommandCodeProviders = await db.Providers
                .Where(row => row.Kind == ProviderKind.OpenAiCompatibleApiKey)
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);

            foreach (var provider in legacyCommandCodeProviders)
            {
                if (CommandCodeProviderIdentity.IsCanonicalEndpoint(provider.BaseUrl))
                {
                    provider.Kind = ProviderKind.CommandCodeApiKey;
                }
            }

            var builtInCodexProvider = await db.Providers
                .FirstOrDefaultAsync(
                    row => row.Id == BuiltInCodexOAuthProviderId &&
                           row.Kind == ProviderKind.CodexOAuth,
                    cancellationToken)
                .ConfigureAwait(false);
            if (builtInCodexProvider is not null &&
                string.Equals(builtInCodexProvider.Name, LegacyCodexOAuthProviderName, StringComparison.Ordinal))
            {
                builtInCodexProvider.Name = OpenAIOAuthProviderName;
                builtInCodexProvider.UpdatedAtUtc = DateTime.UtcNow;
            }

            var builtInAntigravityProvider = await db.Providers
                .FirstOrDefaultAsync(
                    row => row.Id == BuiltInAntigravityOAuthProviderId &&
                           row.Kind == ProviderKind.AntigravityOAuth,
                    cancellationToken)
                .ConfigureAwait(false);
            if (builtInAntigravityProvider is not null &&
                (string.Equals(builtInAntigravityProvider.Name, LegacyGeminiOAuthProviderName, StringComparison.Ordinal) ||
                 string.Equals(builtInAntigravityProvider.Name, LegacyAntigravityOAuthProviderName, StringComparison.Ordinal)))
            {
                builtInAntigravityProvider.Name = GoogleOAuthProviderName;
                builtInAntigravityProvider.UpdatedAtUtc = DateTime.UtcNow;
            }

            var builtInOpenCodeGoProvider = await db.Providers
                .FirstOrDefaultAsync(
                    row => row.Id == "provider-builtin-opencode-go" &&
                           row.Kind == ProviderKind.OpenCodeGoApiKey &&
                           row.BaseUrl == OpenCodeProviderEndpoints.LegacyGoBaseUrl,
                    cancellationToken)
                .ConfigureAwait(false);
            if (builtInOpenCodeGoProvider is not null)
            {
                builtInOpenCodeGoProvider.BaseUrl = OpenCodeProviderEndpoints.GoBaseUrl;
                builtInOpenCodeGoProvider.UpdatedAtUtc = DateTime.UtcNow;
            }

            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            migrationLock.Release();
        }
    }


    public async Task<StoredGatewaySnapshot> LoadAsync(CancellationToken cancellationToken = default)
    {
        await using var db = new GatewayDbContext(_options);
        return await LoadSnapshotCoreAsync(db, appSettingKeys: null, cancellationToken).ConfigureAwait(false);
    }

    public async Task<StoredGatewaySnapshot> LoadRuntimeSnapshotAsync(
        IReadOnlyCollection<string> appSettingKeys,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(appSettingKeys);
        await using var db = new GatewayDbContext(_options);
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken)
            .ConfigureAwait(false);
        var snapshot = await LoadSnapshotCoreAsync(db, appSettingKeys, cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return snapshot;
    }

    private static async Task<StoredGatewaySnapshot> LoadSnapshotCoreAsync(
        GatewayDbContext db,
        IReadOnlyCollection<string>? appSettingKeys,
        CancellationToken cancellationToken)
    {
        var configurationRevision = await db.SyncDatabaseStates.AsNoTracking()
            .Select(static row => (long?)row.DataRevision)
            .FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false) ?? 1L;
        var providers = await db.Providers.AsNoTracking().OrderBy(row => row.SortOrder).ThenBy(row => row.Name).ToListAsync(cancellationToken).ConfigureAwait(false);
        var providerModels = await db.ProviderModels.AsNoTracking().OrderBy(row => row.ProviderId).ThenBy(row => row.SortOrder).ThenBy(row => row.DisplayName).ToListAsync(cancellationToken).ConfigureAwait(false);
        var exposedModels = await db.ExposedModels.AsNoTracking().OrderBy(row => row.SortOrder).ThenBy(row => row.PublicModelId).ToListAsync(cancellationToken).ConfigureAwait(false);
        var localApiKeys = await db.LocalApiKeys.AsNoTracking().OrderBy(row => row.CreatedAtUtc).ToListAsync(cancellationToken).ConfigureAwait(false);
        var pools = await db.RacePools.AsNoTracking().OrderBy(row => row.Name).ToListAsync(cancellationToken).ConfigureAwait(false);
        var members = await db.RacePoolMembers.AsNoTracking().OrderBy(row => row.PoolId).ThenBy(row => row.Priority).ToListAsync(cancellationToken).ConfigureAwait(false);
        var poolsByMember = members.GroupBy(static row => row.PoolId).ToDictionary(static g => g.Key, static g => g.ToArray(), StringComparer.Ordinal);
        var storedPools = pools.Select(row => ToStored(row, poolsByMember.TryGetValue(row.Id, out var poolMembers) ? poolMembers : [])).ToArray();
        var searchProviders = await db.SearchProviders.AsNoTracking().OrderBy(row => row.SortOrder).ThenBy(row => row.Priority).ToListAsync(cancellationToken).ConfigureAwait(false);
        var searchQuotas = await db.SearchQuotas.AsNoTracking().ToListAsync(cancellationToken).ConfigureAwait(false);
        var providerCredentials = await db.ProviderCredentials.AsNoTracking()
            .OrderBy(row => row.ProviderId).ThenBy(row => row.SortOrder).ToListAsync(cancellationToken).ConfigureAwait(false);
        var credentialsByProvider = providerCredentials.Select(ToStored)
            .GroupBy(static credential => credential.ProviderId, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(static group => group.Key, static group => group.ToList(), StringComparer.OrdinalIgnoreCase);
        foreach (var provider in providers.Where(static provider => provider.CredentialStrategy == ProviderCredentialStrategy.LegacySingle))
        {
            if (!credentialsByProvider.TryGetValue(provider.Id, out var credentials))
            {
                credentials = [];
                credentialsByProvider.Add(provider.Id, credentials);
            }
            if (!string.IsNullOrWhiteSpace(provider.ProtectedApiKey) && provider.PrimaryCredentialId is { Length: > 0 } credentialId)
            {
                credentials.Add(new StoredProviderCredential(
                    credentialId, provider.Id, "主 Key", provider.ProtectedApiKey, provider.BaseUrl,
                    provider.Protocol ?? UpstreamProtocol.ChatCompletions,
                    Enabled: true, SortOrder: 0));
            }
        }
        var allProviderCredentials = credentialsByProvider.Values.SelectMany(static items => items).ToArray();
        IReadOnlyDictionary<string, string?>? appSettings = null;
        if (appSettingKeys is not null)
        {
            var relevantKeys = appSettingKeys
                .Concat(providers.Select(static provider => ProviderNetworkSettings.Key(provider.Id)))
                .Distinct(StringComparer.Ordinal)
                .ToArray();
            appSettings = await db.AppSettings.AsNoTracking()
                .Where(row => relevantKeys.Contains(row.Key))
                .ToDictionaryAsync(static row => row.Key, static row => (string?)row.Value, StringComparer.Ordinal, cancellationToken)
                .ConfigureAwait(false);
        }

        var snapshot = new StoredGatewaySnapshot(
            providers.Select(ToStored).ToArray(),
            providerModels.Select(ToStored).ToArray(),
            exposedModels.Select(ToStored).ToArray(),
            localApiKeys.Select(ToStored).ToArray(),
            storedPools,
            searchProviders.Select(ToStored).ToArray(),
            searchQuotas.Select(ToStored).ToArray(),
            allProviderCredentials,
            appSettings,
            configurationRevision);
        return snapshot with { ConfigurationFingerprint = ComputeConfigurationFingerprint(snapshot) };
    }

    public async Task<long> GetConfigurationRevisionAsync(CancellationToken cancellationToken = default)
    {
        await using var db = new GatewayDbContext(_options);
        return await db.SyncDatabaseStates.AsNoTracking()
            .Select(static row => (long?)row.DataRevision)
            .FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false) ?? 1L;
    }

    public async Task<IReadOnlyList<StoredProviderModel>> ReadProviderModelBindingsAsync(string modelId, CancellationToken cancellationToken)
    {
        await using var db = new GatewayDbContext(_options);
        var rows = await db.ProviderModels.AsNoTracking()
            .Where(row => EF.Functions.Collate(row.Id, "NOCASE") == modelId).Take(2)
            .ToArrayAsync(cancellationToken).ConfigureAwait(false);
        return rows.Select(ToStored).ToArray();
    }

    public async Task<bool> TryPublishIfConfigurationRevisionMatchesAsync(
        long expectedRevision,
        string expectedFingerprint,
        IReadOnlyCollection<string> appSettingKeys,
        Action publish,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(publish);
        ArgumentNullException.ThrowIfNull(expectedFingerprint);
        ArgumentNullException.ThrowIfNull(appSettingKeys);
        await using var db = new GatewayDbContext(_options);
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken)
            .ConfigureAwait(false);
        var current = await LoadSnapshotCoreAsync(db, appSettingKeys, cancellationToken).ConfigureAwait(false);
        if (current.ConfigurationRevision != expectedRevision ||
            !string.Equals(current.ConfigurationFingerprint, expectedFingerprint, StringComparison.Ordinal))
        {
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            return false;
        }

        publish();
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return true;
    }

    private static string ComputeConfigurationFingerprint(StoredGatewaySnapshot snapshot)
    {
        var canonicalConfiguration = new
        {
            snapshot.Providers,
            snapshot.ProviderModels,
            snapshot.ExposedModels,
            LocalApiKeys = snapshot.LocalApiKeys.Select(static key => key with { LastUsedAtUtc = null }).ToArray(),
            snapshot.RacePools,
            snapshot.SearchProviders,
            ProviderCredentials = (snapshot.ProviderCredentials ?? Array.Empty<StoredProviderCredential>())
                .OrderBy(static credential => credential.ProviderId, StringComparer.Ordinal)
                .ThenBy(static credential => credential.SortOrder)
                .ThenBy(static credential => credential.Id, StringComparer.Ordinal),
            AppSettings = snapshot.AppSettings?.OrderBy(static pair => pair.Key, StringComparer.Ordinal)
                .Select(static pair => new KeyValuePair<string, string?>(pair.Key, pair.Value)).ToArray()
        };
        return Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(canonicalConfiguration)));
    }

    public async Task<StoredProviderCredentialDispatchState?> GetProviderCredentialForDispatchAsync(
        string providerId,
        string? credentialId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(providerId);
        await using var db = new GatewayDbContext(_options);
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken)
            .ConfigureAwait(false);
        if (StoredCustomModelConnection.TryGetModelId(providerId, out var modelId))
        {
            if (await db.Providers.AsNoTracking().AnyAsync(row => row.Id.ToUpper() == providerId.ToUpperInvariant(), cancellationToken).ConfigureAwait(false))
                return null;
            var model = await db.ProviderModels.AsNoTracking().SingleOrDefaultAsync(row => row.Id == modelId, cancellationToken)
                .ConfigureAwait(false);
            var owner = model is null ? null : await db.Providers.AsNoTracking()
                .SingleOrDefaultAsync(row => row.Id == model.ProviderId, cancellationToken).ConfigureAwait(false);
            var custom = owner is null || model is null ? null :
                StoredCustomModelConnection.Read(model.CustomConnectionJson)?.Bind(ToStored(model), ToStored(owner));
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            if (custom?.PrimaryCredentialId is not { } id || custom.Id != providerId || custom.Protocol is not { } protocol)
                return null;
            return new StoredProviderCredentialDispatchState(custom, credentialId == id
                ? new StoredProviderCredential(id, custom.Id, "Custom", custom.ProtectedApiKey, custom.BaseUrl, protocol, true, 0)
                : null);
        }
        var providerRow = await db.Providers.AsNoTracking()
            .SingleOrDefaultAsync(row => row.Id == providerId, cancellationToken).ConfigureAwait(false);
        if (providerRow is null)
        {
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            return null;
        }

        var provider = ToStored(providerRow);
        StoredProviderCredential? credential = null;
        if (provider.CredentialStrategy == ProviderCredentialStrategy.LegacySingle)
        {
            if (credentialId is not null && !string.Equals(credentialId, provider.PrimaryCredentialId, StringComparison.OrdinalIgnoreCase))
            {
                await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
                return new StoredProviderCredentialDispatchState(provider, null);
            }

            if (!string.IsNullOrWhiteSpace(provider.ProtectedApiKey) && provider.PrimaryCredentialId is { Length: > 0 } primaryId)
            {
                credential = new StoredProviderCredential(primaryId, provider.Id, "主 Key", provider.ProtectedApiKey,
                    provider.BaseUrl, provider.Protocol ?? UpstreamProtocol.ChatCompletions, Enabled: true, SortOrder: 0);
            }
        }
        else
        {
            credentialId ??= provider.PrimaryCredentialId;
            if (credentialId is null)
            {
                await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
                return new StoredProviderCredentialDispatchState(provider, null);
            }
            var row = await db.ProviderCredentials.AsNoTracking()
                .SingleOrDefaultAsync(item => item.ProviderId == providerId && item.Id == credentialId, cancellationToken)
                .ConfigureAwait(false);
            if (row is not null) credential = ToStored(row);
        }

        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return new StoredProviderCredentialDispatchState(provider, credential);
    }

    public async Task<StoredSearchProvider?> GetSearchProviderForDispatchAsync(
        string providerId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(providerId);
        await using var db = new GatewayDbContext(_options);
        var row = await db.SearchProviders.AsNoTracking()
            .SingleOrDefaultAsync(provider => provider.Id == providerId, cancellationToken).ConfigureAwait(false);
        return row is null ? null : ToStored(row);
    }

    public async Task SaveProviderCredentialsAsync(
        string providerId,
        int expectedRevision,
        ProviderCredentialStrategy strategy,
        IReadOnlyList<StoredProviderCredential> credentials,
        string? primaryCredentialId,
        bool legacyKeyIsUnconfigured,
        CancellationToken cancellationToken = default)
    {
        await SaveProviderConfigurationAsync(
            new ProviderConfigurationSaveRequest(
                Provider: null!,
                ProviderId: providerId,
                ExpectedCredentialRevision: expectedRevision,
                CredentialStrategy: strategy,
                Credentials: credentials,
                PrimaryCredentialId: primaryCredentialId,
                LegacyKeyIsUnconfigured: legacyKeyIsUnconfigured),
            cancellationToken).ConfigureAwait(false);
    }

    public Task SaveProviderConfigurationAsync(
        ProviderConfigurationSaveRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var providerId = request.Provider?.Id ?? request.ProviderId;
        ArgumentException.ThrowIfNullOrWhiteSpace(providerId);
        if (request.Provider is null != (request.ExpectedProvider is null))
            throw new ArgumentException("Saving provider details requires the original editor snapshot.", nameof(request));
        return SaveProviderConfigurationCoreAsync(request, providerId, cancellationToken);
    }

    private async Task SaveProviderConfigurationCoreAsync(
        ProviderConfigurationSaveRequest request,
        string providerId,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(providerId);
        var strategy = request.CredentialStrategy;
        var credentials = request.Credentials;
        ArgumentNullException.ThrowIfNull(credentials);
        if (strategy is not (ProviderCredentialStrategy.LegacySingle or ProviderCredentialStrategy.PrimaryBackup or ProviderCredentialStrategy.RoundRobin))
            throw new ArgumentOutOfRangeException(nameof(strategy));
        if (credentials.Count > 100)
            throw new ArgumentException("A provider may have at most 100 API keys.", nameof(credentials));
        if (credentials.Any(credential => !string.Equals(credential.ProviderId, providerId, StringComparison.OrdinalIgnoreCase)))
            throw new ArgumentException("All credentials must belong to the requested provider.", nameof(credentials));
        if (credentials.Select(static credential => credential.Id).Distinct(StringComparer.OrdinalIgnoreCase).Count() != credentials.Count)
            throw new ArgumentException("Credential IDs must be unique.", nameof(credentials));
        if (credentials.Select(static credential => credential.Alias.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).Count() != credentials.Count)
            throw new ArgumentException("Credential aliases must be unique.", nameof(credentials));
        if (credentials.Any(static credential => string.IsNullOrWhiteSpace(credential.Alias) || credential.Alias.Trim().Length > 128 ||
                string.IsNullOrWhiteSpace(credential.Id) || credential.Id.Length > 64 ||
                string.IsNullOrWhiteSpace(credential.BaseUrlBinding) || credential.BaseUrlBinding.Length > 2048 ||
                !Enum.IsDefined(credential.ProtocolBinding) ||
                !WindowsDpapiSecretProtector.IsProtectedEnvelope(credential.ProtectedApiKey)))
            throw new ArgumentException("Credential metadata or protected API key is invalid.", nameof(credentials));
        if (strategy == ProviderCredentialStrategy.LegacySingle && credentials.Count > 1)
            throw new ArgumentException("Legacy single-key mode supports at most one credential.", nameof(credentials));
        if (strategy != ProviderCredentialStrategy.LegacySingle && credentials.Count > 0 &&
            (request.PrimaryCredentialId is null || credentials.All(credential => !string.Equals(credential.Id, request.PrimaryCredentialId, StringComparison.OrdinalIgnoreCase))))
            throw new ArgumentException("The primary credential must exist in the credential set.", nameof(request.PrimaryCredentialId));
        if (request.AppSettingKey is null != (request.AppSettingValue is null))
            throw new ArgumentException("Provider network settings require both a key and value.");

        await using var db = new GatewayDbContext(_options);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var provider = await db.Providers.SingleOrDefaultAsync(row => row.Id == providerId, cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException("The provider no longer exists.");
        if (provider.CredentialRevision != request.ExpectedCredentialRevision)
            throw new InvalidOperationException("Provider credentials changed while this editor was open. Reload and try again.");
        if (provider.Kind != ProviderKind.OpenAiCompatibleApiKey)
            throw new InvalidOperationException("Multiple API keys are currently supported for OpenAI-compatible providers only.");
        if (provider.CredentialStrategy == ProviderCredentialStrategy.LegacySingle && strategy != ProviderCredentialStrategy.LegacySingle &&
            !request.LegacyKeyIsUnconfigured && WindowsDpapiSecretProtector.IsProtectedEnvelope(provider.ProtectedApiKey) &&
            !credentials.Any(credential => string.Equals(credential.Id, request.PrimaryCredentialId, StringComparison.OrdinalIgnoreCase) &&
                                           string.Equals(credential.ProtectedApiKey, provider.ProtectedApiKey, StringComparison.Ordinal)))
            throw new InvalidOperationException("The existing provider key must be migrated as the primary credential before multi-key mode can be enabled.");

        var now = DateTime.UtcNow;
        var requestedProvider = request.Provider;
        if (requestedProvider is not null)
        {
            if (!string.Equals(requestedProvider.Id, providerId, StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("The provider identity does not match the requested ID.", nameof(request));
            EnsureProviderEditSnapshot(provider, request.ExpectedProvider!);
            await RebindProviderCredentialsAsync(db, provider, requestedProvider, cancellationToken).ConfigureAwait(false);
            ApplyProvider(provider, PreserveIndependentProviderSettings(provider, requestedProvider), now);
            provider.CredentialStrategy = strategy;
            provider.PrimaryCredentialId = request.PrimaryCredentialId;
            provider.CredentialRevision = Math.Max(provider.CredentialRevision, request.ExpectedCredentialRevision) + 1;
            provider.UpdatedAtUtc = now;
        }

        var existing = await db.ProviderCredentials.Where(row => row.ProviderId == providerId).ToListAsync(cancellationToken).ConfigureAwait(false);
        if (strategy == ProviderCredentialStrategy.LegacySingle)
            db.ProviderCredentials.RemoveRange(existing);
        var incomingIds = credentials.Select(static credential => credential.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var row in existing.Where(row => strategy != ProviderCredentialStrategy.LegacySingle && !incomingIds.Contains(row.Id)))
            db.ProviderCredentials.Remove(row);

        var credentialById = existing.ToDictionary(static row => row.Id, StringComparer.OrdinalIgnoreCase);
        foreach (var credential in strategy == ProviderCredentialStrategy.LegacySingle ? Array.Empty<StoredProviderCredential>() : credentials)
        {
            if (!ProviderCredentialEndpoint.Matches(credential.BaseUrlBinding, provider.BaseUrl) ||
                credential.ProtocolBinding != (provider.Protocol ?? UpstreamProtocol.ChatCompletions))
                throw new InvalidOperationException("A credential is bound to a different provider endpoint. Reconfirm its endpoint before saving.");
            if (!credentialById.TryGetValue(credential.Id, out var row))
            {
                row = new ProviderCredentialRow { Id = credential.Id, ProviderId = providerId };
                db.ProviderCredentials.Add(row);
            }
            row.Alias = credential.Alias.Trim();
            row.ProtectedApiKey = credential.ProtectedApiKey;
            row.BaseUrlBinding = provider.BaseUrl;
            row.ProtocolBinding = provider.Protocol ?? UpstreamProtocol.ChatCompletions;
            row.Enabled = credential.Enabled;
            row.SortOrder = credential.SortOrder;
            row.LastTestedAtUtc = credential.LastTestedAtUtc;
            row.LastTestSucceeded = credential.LastTestSucceeded;
            row.LastTestCode = credential.LastTestCode;
        }

        if (strategy != ProviderCredentialStrategy.LegacySingle)
            provider.ProtectedApiKey = string.Empty;
        else if (credentials.Count == 1)
            provider.ProtectedApiKey = credentials[0].ProtectedApiKey;
        else if (request.LegacyKeyIsUnconfigured)
            provider.ProtectedApiKey = string.Empty;
        if (requestedProvider is null)
        {
            provider.CredentialStrategy = strategy;
            provider.PrimaryCredentialId = request.PrimaryCredentialId;
            provider.CredentialRevision++;
            provider.UpdatedAtUtc = now;
        }

        if (request.AppSettingKey is not null)
        {
            var setting = await db.AppSettings.FindAsync([request.AppSettingKey], cancellationToken).ConfigureAwait(false)
                ?? new AppSettingRow { Key = request.AppSettingKey };
            setting.Value = request.AppSettingValue!;
            setting.UpdatedAtUtc = now;
            if (db.Entry(setting).State == EntityState.Detached) db.AppSettings.Add(setting);
        }

        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task UpdateProviderCredentialTestResultAsync(
        string providerId,
        string credentialId,
        bool succeeded,
        string resultCode,
        DateTime testedAtUtc,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(providerId);
        ArgumentException.ThrowIfNullOrWhiteSpace(credentialId);
        ArgumentException.ThrowIfNullOrWhiteSpace(resultCode);
        if (resultCode.Length > 96 || resultCode.Any(char.IsControl))
            throw new ArgumentException("Credential test result must be a bounded code.", nameof(resultCode));
        await using var db = new GatewayDbContext(_options);
        var row = await db.ProviderCredentials.SingleOrDefaultAsync(
            credential => credential.Id == credentialId && credential.ProviderId == providerId,
            cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException("The provider credential no longer exists.");
        row.LastTestedAtUtc = testedAtUtc;
        row.LastTestSucceeded = succeeded;
        row.LastTestCode = resultCode;
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<StoredProvider> SaveProviderMetadataAsync(
        StoredProvider expected, ProviderEditableMetadata metadata, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(expected);
        ArgumentNullException.ThrowIfNull(metadata);
        var name = Required(metadata.Name);
        if (metadata.TestConcurrency is < 1 or > 128 || metadata.TimeoutSeconds is < 1 or > 600)
            throw new ArgumentOutOfRangeException(nameof(metadata));

        await using var db = new GatewayDbContext(_options);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var row = await db.Providers.FindAsync([expected.Id], cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException("The provider no longer exists.");
        EnsureProviderEditSnapshot(row, expected);

        row.Name = name;
        row.Enabled = metadata.Enabled;
        row.TestConcurrency = metadata.TestConcurrency;
        row.TimeoutSeconds = metadata.TimeoutSeconds;
        row.UpdatedAtUtc = DateTime.UtcNow;
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return ToStored(row);
    }

    private static void EnsureProviderEditSnapshot(ProviderRow row, StoredProvider expected)
    {
        // Sort order and quota settings are managed independently and are not part of this editor's snapshot.
        if (row.Id != expected.Id || row.Name != expected.Name || row.Enabled != expected.Enabled ||
            row.TestConcurrency != expected.TestConcurrency || row.TimeoutSeconds != expected.TimeoutSeconds ||
            row.Kind != expected.Kind || row.BaseUrl != expected.BaseUrl || row.Protocol != expected.Protocol ||
            row.ProtectedApiKey != expected.ProtectedApiKey || row.CredentialStrategy != expected.CredentialStrategy ||
            row.PrimaryCredentialId != expected.PrimaryCredentialId || row.CredentialRevision != expected.CredentialRevision)
            throw new InvalidOperationException("The provider changed while this editor was open. Reload and try again.");
    }

    private static StoredProvider PreserveIndependentProviderSettings(ProviderRow row, StoredProvider provider)
        => provider with { SortOrder = row.SortOrder, QuotaReferenceJson = row.QuotaReferenceJson };

    public Task UpsertProviderAsync(StoredProvider provider, CancellationToken cancellationToken = default)
        => UpsertProviderCoreAsync(provider, null, null, null, cancellationToken);

    public Task SaveExistingProviderDetailsAsync(
        StoredProvider expected, StoredProvider provider, string? settingKey = null, string? settingValue = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(expected);
        ArgumentNullException.ThrowIfNull(provider);
        if (expected.Id != provider.Id)
            throw new ArgumentException("The provider identity does not match the editor snapshot.", nameof(provider));
        if (settingKey is null != (settingValue is null))
            throw new ArgumentException("Provider network settings require both a key and value.");
        if (settingKey is not null) ArgumentException.ThrowIfNullOrWhiteSpace(settingKey);
        return UpsertProviderCoreAsync(provider, expected, settingKey, settingValue, cancellationToken);
    }

    private async Task UpsertProviderCoreAsync(
        StoredProvider provider, StoredProvider? expected, string? settingKey, string? settingValue,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(provider);
        var managedCredentials = provider.CredentialStrategy != ProviderCredentialStrategy.LegacySingle &&
            string.IsNullOrEmpty(provider.ProtectedApiKey);
        var oauthWithoutApiKey = provider.Kind is ProviderKind.CodexOAuth or ProviderKind.AntigravityOAuth or ProviderKind.WorkBuddyOAuth or ProviderKind.AcpAgent
            && string.IsNullOrEmpty(provider.ProtectedApiKey);
        var systemOneWithoutKey = provider.Protocol == UpstreamProtocol.SystemOne &&
            provider.Kind == ProviderKind.OpenAiCompatibleApiKey &&
            string.IsNullOrEmpty(provider.ProtectedApiKey);
        if (!oauthWithoutApiKey && !managedCredentials && !systemOneWithoutKey &&
            !WindowsDpapiSecretProtector.IsProtectedEnvelope(provider.ProtectedApiKey))
        {
            throw new ArgumentException("API-key provider credentials must be a valid DPAPI envelope; OAuth providers may omit the API key.", nameof(provider));
        }
        await using var db = new GatewayDbContext(_options);
        await using var transaction = expected is null ? null : await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var row = await db.Providers.FindAsync([provider.Id], cancellationToken).ConfigureAwait(false);
        if (expected is not null)
        {
            if (row is null) throw new InvalidOperationException("The provider no longer exists.");
            EnsureProviderEditSnapshot(row, expected);
            provider = PreserveIndependentProviderSettings(row, provider);
        }
        row ??= new ProviderRow { Id = provider.Id, CreatedAtUtc = DateTime.UtcNow };
        ValidateBailianProviderBinding(row, provider, db.Entry(row).State != EntityState.Detached);
        await RebindProviderCredentialsAsync(db, row, provider, cancellationToken).ConfigureAwait(false);
        row.Name = Required(provider.Name);
        row.BaseUrl = provider.Kind is ProviderKind.CodexOAuth or ProviderKind.AntigravityOAuth or ProviderKind.WorkBuddyOAuth or ProviderKind.AcpAgent || systemOneWithoutKey
            ? provider.BaseUrl.Trim()
            : Required(provider.BaseUrl);
        row.ProtectedApiKey = provider.ProtectedApiKey;
        row.CredentialStrategy = provider.CredentialStrategy;
        row.PrimaryCredentialId = provider.PrimaryCredentialId;
        row.CredentialRevision = Math.Max(row.CredentialRevision, provider.CredentialRevision);
        row.Kind = provider.Kind;
        row.Enabled = provider.Enabled;
        row.TestConcurrency = provider.TestConcurrency;
        row.TimeoutSeconds = provider.TimeoutSeconds;
        row.QuotaReferenceJson = provider.QuotaReferenceJson;
        row.Protocol = provider.Kind == ProviderKind.SenseNovaResponsesApiKey
            ? UpstreamProtocol.Responses
            : provider.Protocol ?? (provider.Kind == ProviderKind.CodexOAuth ? UpstreamProtocol.Responses : UpstreamProtocol.ChatCompletions);
        row.SortOrder = provider.SortOrder;
        if (row.CredentialStrategy == ProviderCredentialStrategy.LegacySingle && string.IsNullOrWhiteSpace(row.PrimaryCredentialId))
            row.PrimaryCredentialId = Guid.NewGuid().ToString("N");
        row.UpdatedAtUtc = DateTime.UtcNow;
        if (db.Entry(row).State == EntityState.Detached)
        {
            db.Providers.Add(row);
            if (provider.Kind == ProviderKind.BailianTokenPlan)
            {
                var model = new ProviderModelRow
                {
                    Id = BailianMediaProvider.TranscriptionModelId(provider.Id),
                    ProviderId = provider.Id,
                    UpstreamModelId = BailianMediaProvider.TranscriptionModel,
                    DisplayName = BailianMediaProvider.TranscriptionModel,
                    CapabilitiesJson = GatewayConfigurationJson.SerializeCapabilities(CapabilityProfile.FromStates(
                        new Dictionary<Capability, CapabilityState>
                        {
                            [Capability.TextGeneration] = CapabilityState.Unsupported,
                            [Capability.Audio] = CapabilityState.Supported
                        })),
                    ModelTypesJson = GatewayConfigurationJson.SerializeModelTypes([ModelType.SpeechRecognition]),
                    PrimaryModelType = ModelType.SpeechRecognition,
                    CreatedAtUtc = DateTime.UtcNow,
                    UpdatedAtUtc = DateTime.UtcNow
                };
                db.ProviderModels.Add(model);
            }
        }
        if (settingKey is not null)
        {
            var setting = await db.AppSettings.FindAsync([settingKey], cancellationToken).ConfigureAwait(false)
                ?? new AppSettingRow { Key = settingKey };
            setting.Value = settingValue!;
            setting.UpdatedAtUtc = DateTime.UtcNow;
            if (db.Entry(setting).State == EntityState.Detached) db.AppSettings.Add(setting);
        }
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        if (transaction is not null) await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    private static void ValidateBailianProviderBinding(ProviderRow row, StoredProvider provider, bool exists)
    {
        if (exists && row.Kind != provider.Kind && (row.Kind == ProviderKind.Basalt || provider.Kind == ProviderKind.Basalt))
            throw new ArgumentException("A managed Basalt provider cannot change kind.", nameof(provider));
        if (provider.Kind == ProviderKind.Basalt &&
            (!BasaltProvider.TryGetPort(provider.BaseUrl, out _) ||
             provider.Protocol is not (null or UpstreamProtocol.ChatCompletions) ||
             provider.CredentialStrategy != ProviderCredentialStrategy.LegacySingle ||
             exists && (!ProviderCredentialEndpoint.Matches(row.BaseUrl, provider.BaseUrl) ||
                        row.ProtectedApiKey != provider.ProtectedApiKey)))
            throw new ArgumentException("Managed Basalt requires its own loopback endpoint and local credential.", nameof(provider));
        if (exists && row.Kind != provider.Kind &&
            (BailianMediaProvider.IsNativeMedia(row.Kind) || BailianMediaProvider.IsNativeMedia(provider.Kind)))
            throw new ArgumentException("Create a separate Bailian instance to change billing mode.", nameof(provider));
        if (BailianMediaProvider.IsNativeMedia(provider.Kind) &&
            (!BailianMediaProvider.HasFixedEndpoint(provider.Kind, provider.BaseUrl) ||
             provider.CredentialStrategy != ProviderCredentialStrategy.LegacySingle))
            throw new ArgumentException("Bailian media providers require their fixed endpoint and a dedicated single key.", nameof(provider));
    }

    public async Task SaveProviderAndAppSettingAsync(StoredProvider provider, string settingKey, string settingValue, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(provider);
        ArgumentException.ThrowIfNullOrWhiteSpace(settingKey);
        ArgumentNullException.ThrowIfNull(settingValue);
        var managedCredentials = provider.CredentialStrategy != ProviderCredentialStrategy.LegacySingle &&
            string.IsNullOrEmpty(provider.ProtectedApiKey);
        var oauthWithoutApiKey = provider.Kind is ProviderKind.CodexOAuth or ProviderKind.AntigravityOAuth or ProviderKind.WorkBuddyOAuth or ProviderKind.AcpAgent
            && string.IsNullOrEmpty(provider.ProtectedApiKey);
        if (!oauthWithoutApiKey && !managedCredentials && !WindowsDpapiSecretProtector.IsProtectedEnvelope(provider.ProtectedApiKey))
        {
            throw new ArgumentException("API-key provider credentials must be a valid DPAPI envelope; OAuth providers may omit the API key.", nameof(provider));
        }

        await using var db = new GatewayDbContext(_options);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var now = DateTime.UtcNow;
        var row = await db.Providers.FindAsync([provider.Id], cancellationToken).ConfigureAwait(false)
            ?? new ProviderRow { Id = provider.Id, CreatedAtUtc = now };
        ValidateBailianProviderBinding(row, provider, db.Entry(row).State != EntityState.Detached);
        await RebindProviderCredentialsAsync(db, row, provider, cancellationToken).ConfigureAwait(false);
        ApplyProvider(row, provider, now);
        if (db.Entry(row).State == EntityState.Detached) db.Providers.Add(row);

        var settingRow = await db.AppSettings.FindAsync([settingKey], cancellationToken).ConfigureAwait(false);
        if (settingRow is null)
        {
            settingRow = new AppSettingRow { Key = settingKey };
            db.AppSettings.Add(settingRow);
        }
        settingRow.Value = settingValue;
        settingRow.UpdatedAtUtc = now;

        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task MergeProviderModelTestResultsAsync(string providerModelId, CapabilityProfile capabilities, string testResultsJson, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(providerModelId);
        ArgumentNullException.ThrowIfNull(capabilities);
        ArgumentNullException.ThrowIfNull(testResultsJson);
        await using var db = new GatewayDbContext(_options);
        var row = await db.ProviderModels.FindAsync([providerModelId], cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException("The provider model no longer exists.");
        row.CapabilitiesJson = GatewayConfigurationJson.SerializeCapabilities(capabilities);
        row.TestResultsJson = testResultsJson;
        row.UpdatedAtUtc = DateTime.UtcNow;
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<bool> TryAddBailianNativeModelAsync(
        StoredProvider expectedProvider, ModelType modelType, string displayName, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(expectedProvider);
        var providerId = expectedProvider.Id;
        var descriptor = GetBailianNativeDescriptor(modelType);
        if (!expectedProvider.Enabled || !WindowsDpapiSecretProtector.IsProtectedEnvelope(expectedProvider.ProtectedApiKey))
            return false;
        var id = descriptor.GetProviderModelId(providerId);
        var name = Required(displayName);

        await using var db = new GatewayDbContext(_options);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        // With no plaintext access, check the live enabled row and match the exact protected
        // credential generation that the provider UI already verified as configured.
        if (!await EligibleBailianNativeProviders(db, providerId).AnyAsync(row => row.Enabled &&
            row.CredentialRevision == expectedProvider.CredentialRevision &&
            row.ProtectedApiKey == expectedProvider.ProtectedApiKey, cancellationToken).ConfigureAwait(false))
            return false;
        var caseInsensitiveId = id.ToUpperInvariant();
        if (await db.ProviderModels.AnyAsync(row => row.Id == id || row.Id.ToUpper() == caseInsensitiveId, cancellationToken).ConfigureAwait(false))
            return false;

        var count = await db.ProviderModels.CountAsync(row => row.ProviderId == providerId, cancellationToken).ConfigureAwait(false);
        var states = new Dictionary<Capability, CapabilityState> { [Capability.TextGeneration] = CapabilityState.Unsupported };
        if (descriptor.ModelType == ModelType.SpeechRecognition)
            states[Capability.Audio] = CapabilityState.Supported;
        var now = DateTime.UtcNow;
        // Insert only: neither a disabled row nor a conflicting canonical identity may be replaced.
        db.ProviderModels.Add(new ProviderModelRow
        {
            Id = id,
            ProviderId = providerId,
            UpstreamModelId = descriptor.UpstreamModelId,
            DisplayName = name,
            CapabilitiesJson = GatewayConfigurationJson.SerializeCapabilities(CapabilityProfile.FromStates(states)),
            ModelTypesJson = GatewayConfigurationJson.SerializeModelTypes([descriptor.ModelType]),
            PrimaryModelType = descriptor.ModelType,
            Enabled = true,
            SortOrder = count * 10,
            CreatedAtUtc = now,
            UpdatedAtUtc = now
        });
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return true;
    }

    public async Task<bool> TryRenameBailianNativeModelAsync(
        string providerId, ModelType modelType, string displayName, CancellationToken cancellationToken = default)
    {
        var descriptor = GetBailianNativeDescriptor(modelType);
        var id = descriptor.GetProviderModelId(providerId);
        var caseInsensitiveId = id.ToUpperInvariant();
        var name = Required(displayName);
        var now = DateTime.UtcNow;
        await using var db = new GatewayDbContext(_options);
        var eligibleProviders = EligibleBailianNativeProviders(db, providerId);
        // Abort ambiguous legacy identities in the same SQL statement as the write.
        // Unlike checking the affected count afterward, this cannot rename two rows.
        var candidates = db.ProviderModels.Where(row => (row.Id == id || row.Id.ToUpper() == caseInsensitiveId) &&
            row.ProviderId == providerId);
        var updated = await candidates
            .Where(row => candidates.Count() == 1 &&
                row.PrimaryModelType == descriptor.ModelType && row.UpstreamModelId == descriptor.UpstreamModelId &&
                eligibleProviders.Any())
            .ExecuteUpdateAsync(setters => setters.SetProperty(row => row.DisplayName, name)
                .SetProperty(row => row.UpdatedAtUtc, now), cancellationToken).ConfigureAwait(false);
        return updated == 1;
    }

    private static BailianNativeModel GetBailianNativeDescriptor(ModelType modelType)
        => BailianNativeModelCatalog.Models.FirstOrDefault(model => model.ModelType == modelType)
            ?? throw new ArgumentOutOfRangeException(nameof(modelType), "This model type has no native Bailian Token Plan adapter.");

    private static IQueryable<ProviderRow> EligibleBailianNativeProviders(GatewayDbContext db, string providerId)
        => db.Providers.Where(row => row.Id == providerId && row.Kind == ProviderKind.BailianTokenPlan &&
            row.BaseUrl == BailianMediaProvider.TokenPlanBaseUrl &&
            row.CredentialStrategy == ProviderCredentialStrategy.LegacySingle);

    public Task UpsertProviderModelAsync(StoredProviderModel providerModel, CancellationToken cancellationToken = default)
        => UpsertAsync(providerModel, cancellationToken);

    public Task SaveProviderModelConnectionAsync(StoredProviderModel expected, StoredProviderModel updated, CancellationToken cancellationToken = default)
        => UpsertAsync(updated, cancellationToken, expected);

    public Task UpsertExposedModelAsync(StoredExposedModel exposedModel, CancellationToken cancellationToken = default)
        => UpsertAsync(exposedModel, cancellationToken);

    public async Task UpsertLocalApiKeyAsync(StoredLocalApiKey localApiKey, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(localApiKey);
        if (!LocalApiKey.IsSecretHash(localApiKey.KeyHash))
        {
            throw new ArgumentException("Local API keys must be persisted as SHA-256 hashes.", nameof(localApiKey));
        }
        if (localApiKey.ProtectedRawKey is not null &&
            !WindowsDpapiSecretProtector.IsProtectedEnvelope(localApiKey.ProtectedRawKey))
        {
            throw new ArgumentException("Recoverable local API keys must use a valid DPAPI envelope.", nameof(localApiKey));
        }

        await using var db = new GatewayDbContext(_options);
        var row = await db.LocalApiKeys.FindAsync([localApiKey.Id], cancellationToken).ConfigureAwait(false) ?? new LocalApiKeyRow { Id = localApiKey.Id };
        row.Name = Required(localApiKey.Name); row.KeyHash = Required(localApiKey.KeyHash); row.ProtectedRawKey = localApiKey.ProtectedRawKey; row.Enabled = localApiKey.Enabled; row.CreatedAtUtc = localApiKey.CreatedAtUtc; row.LastUsedAtUtc = localApiKey.LastUsedAtUtc;
        if (db.Entry(row).State == EntityState.Detached) db.LocalApiKeys.Add(row);
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task InsertInitialLocalApiKeyIfEmptyAsync(StoredLocalApiKey key, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(key);
        if (!LocalApiKey.IsSecretHash(key.KeyHash) || !WindowsDpapiSecretProtector.IsProtectedEnvelope(key.ProtectedRawKey))
            throw new ArgumentException("Initial local API key must contain a hash and DPAPI envelope.", nameof(key));

        await using var db = new GatewayDbContext(_options);
        await db.Database.ExecuteSqlInterpolatedAsync($"INSERT INTO local_api_keys (Id, Name, KeyHash, ProtectedRawKey, Enabled, CreatedAtUtc, LastUsedAtUtc) SELECT {key.Id}, {key.Name}, {key.KeyHash}, {key.ProtectedRawKey}, {key.Enabled}, {key.CreatedAtUtc}, {key.LastUsedAtUtc} WHERE NOT EXISTS (SELECT 1 FROM local_api_keys)", cancellationToken).ConfigureAwait(false);
    }

    public async Task<bool> RecordLocalApiKeyUseAsync(string localApiKeyId, DateTime usedAtUtc, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(localApiKeyId);
        await using var db = new GatewayDbContext(_options);
        var updatedRows = await db.LocalApiKeys
            .Where(row => row.Id == localApiKeyId)
            .ExecuteUpdateAsync(
                setters => setters.SetProperty(row => row.LastUsedAtUtc, usedAtUtc.ToUniversalTime()),
                cancellationToken)
            .ConfigureAwait(false);
        return updatedRows > 0;
    }

    /// <summary>
    /// 定向更新限额参考配置（校准入口）：只改 providers.QuotaReferenceJson，
    /// 不触碰名称、Base URL、Key 等其他列，也不会覆盖用户尚未保存的表单内容。
    /// 限额配置不被网关运行时读取，因此不需要热重载信号。
    /// </summary>
    public async Task UpdateProviderQuotaReferenceAsync(string providerId, string? quotaReferenceJson, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(providerId);
        await using var db = new GatewayDbContext(_options);
        await db.Providers
            .Where(row => row.Id == providerId)
            .ExecuteUpdateAsync(
                setters => setters
                    .SetProperty(row => row.QuotaReferenceJson, quotaReferenceJson)
                    .SetProperty(row => row.UpdatedAtUtc, DateTime.UtcNow),
                cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task UpsertRacePoolAsync(StoredRacePool racePool, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(racePool);
        ValidateRacePoolConfiguration(racePool);
        await using var db = new GatewayDbContext(_options);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var now = DateTime.UtcNow;
        var row = await db.RacePools.FindAsync([racePool.Id], cancellationToken).ConfigureAwait(false) ?? new RacePoolRow { Id = racePool.Id, CreatedAtUtc = now };
        row.Name = Required(racePool.Name);
        row.AllowUnknownCapabilities = racePool.AllowUnknownCapabilities;
        row.FallbackMode = racePool.FallbackMode;
        row.EnableInternalReuse = racePool.EnableInternalReuse;
        row.CompetitionFirstOutputTimeoutSeconds = racePool.CompetitionFirstOutputTimeoutSeconds;
        row.FallbackFirstOutputTimeoutSeconds = racePool.FallbackFirstOutputTimeoutSeconds;
        row.DefaultReasoningEffort = ReasoningDefaults.Normalize(racePool.DefaultReasoningEffort);
        row.UpdatedAtUtc = now;
        if (db.Entry(row).State == EntityState.Detached) db.RacePools.Add(row);
        await db.RacePoolMembers
            .Where(member => member.PoolId == racePool.Id)
            .ExecuteDeleteAsync(cancellationToken)
            .ConfigureAwait(false);
        db.RacePoolMembers.AddRange(racePool.Members.Select(member => new RacePoolMemberRow
        {
            Id = member.Id,
            PoolId = racePool.Id,
            ProviderModelId = Required(member.ProviderModelId),
            Priority = member.Priority,
            IsEnabled = member.IsEnabled,
            Stage = member.Stage,
            CreatedAtUtc = now,
            UpdatedAtUtc = now
        }));
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task ReorderRacePoolsAsync(IReadOnlyList<string> exposedModelIds, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(exposedModelIds);

        await using var db = new GatewayDbContext(_options);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var exposedRows = await db.ExposedModels.ToListAsync(cancellationToken).ConfigureAwait(false);
        var raceMappings = exposedRows
            .Where(row => string.Equals(row.Kind, ExposedModelKind.Race.ToString(), StringComparison.OrdinalIgnoreCase))
            .ToArray();
        var requestedIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var exposedModelId in exposedModelIds)
        {
            if (!requestedIds.Add(exposedModelId))
                throw new ArgumentException($"Race mapping ID '{exposedModelId}' appears more than once.", nameof(exposedModelIds));
        }

        var raceMappingIds = raceMappings.Select(static row => row.Id).ToHashSet(StringComparer.Ordinal);
        var unknownIds = requestedIds.Except(raceMappingIds, StringComparer.Ordinal).ToArray();
        if (unknownIds.Length > 0)
            throw new ArgumentException($"ID(s) do not identify a race mapping: {string.Join(", ", unknownIds)}.", nameof(exposedModelIds));

        var missingIds = raceMappingIds.Except(requestedIds, StringComparer.Ordinal).ToArray();
        if (missingIds.Length > 0)
            throw new ArgumentException($"The order is missing race mapping ID(s): {string.Join(", ", missingIds)}.", nameof(exposedModelIds));

        var mappingsById = raceMappings.ToDictionary(static row => row.Id, StringComparer.Ordinal);
        for (var index = 0; index < exposedModelIds.Count; index++)
            mappingsById[exposedModelIds[index]].SortOrder = checked(index * 10);

        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task SaveRacePoolAsync(StoredRacePool pool, StoredExposedModel exposed, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(pool);
        ArgumentNullException.ThrowIfNull(exposed);
        ValidateRacePool(pool, exposed);
        var publicModelId = Required(exposed.PublicModelId);
        await using var db = new GatewayDbContext(_options);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

        var providerModels = await db.ProviderModels.AsNoTracking().ToListAsync(cancellationToken).ConfigureAwait(false);
        var providers = await db.Providers.AsNoTracking().ToListAsync(cancellationToken).ConfigureAwait(false);
        var exposedRows = await db.ExposedModels.AsNoTracking().ToListAsync(cancellationToken).ConfigureAwait(false);
        var pools = await db.RacePools.AsNoTracking().ToListAsync(cancellationToken).ConfigureAwait(false);
        var exposedIdMatches = exposedRows.Where(row => string.Equals(row.Id, exposed.Id, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (exposedIdMatches.Length > 1)
            throw new ArgumentException("Exposed-model IDs cannot conflict, ignoring case.", nameof(exposed));
        var existingExposed = exposedIdMatches.SingleOrDefault();
        if (existingExposed is not null &&
            (!string.Equals(existingExposed.Id, exposed.Id, StringComparison.Ordinal) ||
             !string.Equals(existingExposed.Kind, ExposedModelKind.Race.ToString(), StringComparison.OrdinalIgnoreCase) ||
             !string.Equals(existingExposed.RacePoolId, pool.Id, StringComparison.OrdinalIgnoreCase)))
            throw new ArgumentException("An existing exposed model can only be updated when it already maps this race pool.", nameof(exposed));
        var providerModelById = providerModels.ToDictionary(static row => row.Id, StringComparer.OrdinalIgnoreCase);
        if (pool.Members.Any(member => !providerModelById.ContainsKey(member.ProviderModelId)))
            throw new ArgumentException("Every race member must reference an existing provider model.", nameof(pool));
        if (pools.Any(row => !string.Equals(row.Id, pool.Id, StringComparison.Ordinal) && string.Equals(row.Id, pool.Id, StringComparison.OrdinalIgnoreCase)))
            throw new ArgumentException("Race-pool IDs cannot differ only by case.", nameof(pool));

        var existingMapping = exposedRows.Where(row => string.Equals(row.RacePoolId, pool.Id, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (existingMapping.Any(row => !string.Equals(row.Id, exposed.Id, StringComparison.OrdinalIgnoreCase)))
            throw new ArgumentException("A race pool can be mapped to only one exposed model.", nameof(exposed));
        if (!string.Equals(exposed.Kind, ExposedModelKind.Race.ToString(), StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(exposed.RacePoolId, pool.Id, StringComparison.OrdinalIgnoreCase) || exposed.DirectProviderModelId is not null)
            throw new ArgumentException("The exposed model must map this race pool and cannot be a direct mapping.", nameof(exposed));
        if (exposedRows.Any(row => !string.Equals(row.Id, exposed.Id, StringComparison.OrdinalIgnoreCase) && string.Equals(row.PublicModelId, publicModelId, StringComparison.OrdinalIgnoreCase)))
            throw new ArgumentException("Public model IDs cannot conflict, ignoring case.", nameof(exposed));
        var naturalIds = from model in providerModels
                         join provider in providers on model.ProviderId equals provider.Id
                         select $"{provider.Name}/{model.DisplayName}";
        if (naturalIds.Any(id => string.Equals(id, publicModelId, StringComparison.OrdinalIgnoreCase)) ||
            providerModels.Any(model => string.Equals(model.PublicModelId, publicModelId, StringComparison.OrdinalIgnoreCase)))
            throw new ArgumentException("The public model ID conflicts with a provider model ID.", nameof(exposed));
        if (exposedRows.Any(row => !string.Equals(row.Id, exposed.Id, StringComparison.Ordinal) && string.Equals(row.Id, exposed.Id, StringComparison.OrdinalIgnoreCase)))
            throw new ArgumentException("Exposed-model IDs cannot differ only by case.", nameof(exposed));

        var now = DateTime.UtcNow;
        var oldPublicModelId = existingExposed?.PublicModelId;
        var poolRow = await db.RacePools.FindAsync([pool.Id], cancellationToken).ConfigureAwait(false)
            ?? new RacePoolRow { Id = pool.Id, CreatedAtUtc = now };
        poolRow.Name = Required(pool.Name);
        poolRow.AllowUnknownCapabilities = pool.AllowUnknownCapabilities;
        poolRow.FallbackMode = pool.FallbackMode;
        poolRow.EnableInternalReuse = pool.EnableInternalReuse;
        poolRow.CompetitionFirstOutputTimeoutSeconds = pool.CompetitionFirstOutputTimeoutSeconds;
        poolRow.FallbackFirstOutputTimeoutSeconds = pool.FallbackFirstOutputTimeoutSeconds;
        poolRow.DefaultReasoningEffort = ReasoningDefaults.Normalize(pool.DefaultReasoningEffort);
        poolRow.UpdatedAtUtc = now;
        if (db.Entry(poolRow).State == EntityState.Detached) db.RacePools.Add(poolRow);
        await db.RacePoolMembers.Where(row => row.PoolId == pool.Id).ExecuteDeleteAsync(cancellationToken).ConfigureAwait(false);
        db.RacePoolMembers.AddRange(pool.Members.Select(member => new RacePoolMemberRow
        {
            Id = member.Id, PoolId = pool.Id, ProviderModelId = Required(member.ProviderModelId), Priority = member.Priority,
            IsEnabled = member.IsEnabled, Stage = member.Stage, CreatedAtUtc = now, UpdatedAtUtc = now
        }));
        var exposedRow = await db.ExposedModels.FindAsync([exposed.Id], cancellationToken).ConfigureAwait(false)
            ?? new ExposedModelRow { Id = exposed.Id, CreatedAtUtc = now };
        exposedRow.PublicModelId = publicModelId;
        exposedRow.DisplayName = Required(exposed.DisplayName);
        exposedRow.Kind = ExposedModelKind.Race.ToString();
        exposedRow.DirectProviderModelId = null;
        exposedRow.RaceConfigJson = exposed.RaceConfigJson;
        exposedRow.RacePoolId = pool.Id;
        exposedRow.Enabled = exposed.Enabled;
        exposedRow.SortOrder = exposed.SortOrder;
        exposedRow.UpdatedAtUtc = now;
        if (db.Entry(exposedRow).State == EntityState.Detached) db.ExposedModels.Add(exposedRow);

        if (oldPublicModelId is not null && !string.Equals(oldPublicModelId, publicModelId, StringComparison.Ordinal))
        {
            var settingKeys = new[] { "Inspiration.ReviewModel", "Mcp.VisionModel", "Video.AnalysisModel" };
            var matchingSettings = await db.AppSettings
                .Where(row => settingKeys.Contains(row.Key))
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);
            foreach (var setting in matchingSettings.Where(row => string.Equals(row.Value, oldPublicModelId, StringComparison.OrdinalIgnoreCase)))
            {
                setting.Value = publicModelId;
                setting.UpdatedAtUtc = now;
            }
        }

        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    private static void ValidateRacePool(StoredRacePool pool, StoredExposedModel exposed)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(pool.Id);
        ArgumentException.ThrowIfNullOrWhiteSpace(pool.Name);
        ArgumentException.ThrowIfNullOrWhiteSpace(exposed.Id);
        ArgumentException.ThrowIfNullOrWhiteSpace(exposed.PublicModelId);
        ArgumentException.ThrowIfNullOrWhiteSpace(exposed.DisplayName);
        ValidateRacePoolConfiguration(pool);
        if (pool.Members.Any(static member => member is null))
            throw new ArgumentException("Race-pool mode, member stage, and first-output timeouts must be valid.", nameof(pool));
        if (pool.Members.Select(static member => member.ProviderModelId).Distinct(StringComparer.OrdinalIgnoreCase).Count() != pool.Members.Count)
            throw new ArgumentException("Race members cannot repeat across stages.", nameof(pool));
        if (pool.Members.Any(member => !string.Equals(member.PoolId, pool.Id, StringComparison.OrdinalIgnoreCase)))
            throw new ArgumentException("Every member must belong to the saved pool.", nameof(pool));
        if (pool.Members.Select(static member => member.Id).Distinct(StringComparer.OrdinalIgnoreCase).Count() != pool.Members.Count)
            throw new ArgumentException("Race member IDs cannot conflict, ignoring case.", nameof(pool));
    }

    private static void ApplyProvider(ProviderRow row, StoredProvider provider, DateTime now)
    {
        row.Name = Required(provider.Name);
        row.BaseUrl = provider.Kind is ProviderKind.CodexOAuth or ProviderKind.AntigravityOAuth or ProviderKind.WorkBuddyOAuth or ProviderKind.AcpAgent
            ? provider.BaseUrl.Trim()
            : Required(provider.BaseUrl);
        row.ProtectedApiKey = provider.ProtectedApiKey;
        row.CredentialStrategy = provider.CredentialStrategy;
        row.PrimaryCredentialId = provider.PrimaryCredentialId;
        row.CredentialRevision = Math.Max(row.CredentialRevision, provider.CredentialRevision);
        row.Kind = provider.Kind;
        row.Enabled = provider.Enabled;
        row.TestConcurrency = provider.TestConcurrency;
        row.TimeoutSeconds = provider.TimeoutSeconds;
        row.QuotaReferenceJson = provider.QuotaReferenceJson;
        row.Protocol = provider.Kind == ProviderKind.SenseNovaResponsesApiKey
            ? UpstreamProtocol.Responses
            : provider.Protocol ?? (provider.Kind == ProviderKind.CodexOAuth ? UpstreamProtocol.Responses : UpstreamProtocol.ChatCompletions);
        row.SortOrder = provider.SortOrder;
        if (row.CredentialStrategy == ProviderCredentialStrategy.LegacySingle && string.IsNullOrWhiteSpace(row.PrimaryCredentialId))
            row.PrimaryCredentialId = Guid.NewGuid().ToString("N");
        row.UpdatedAtUtc = now;
    }

    private static async Task RebindProviderCredentialsAsync(
        GatewayDbContext db,
        ProviderRow row,
        StoredProvider provider,
        CancellationToken cancellationToken)
    {
        if (row.CredentialStrategy == ProviderCredentialStrategy.LegacySingle)
            return;
        var newBaseUrl = provider.BaseUrl.Trim();
        var newProtocol = provider.Kind == ProviderKind.SenseNovaResponsesApiKey
            ? UpstreamProtocol.Responses
            : provider.Protocol ?? (provider.Kind == ProviderKind.CodexOAuth ? UpstreamProtocol.Responses : UpstreamProtocol.ChatCompletions);
        if (ProviderCredentialEndpoint.Matches(row.BaseUrl, newBaseUrl) &&
            (row.Protocol ?? UpstreamProtocol.ChatCompletions) == newProtocol)
            return;
        if (!provider.ConfirmCredentialEndpointRebind)
            throw new InvalidOperationException("Changing this provider endpoint requires explicit credential rebinding confirmation.");

        var credentials = await db.ProviderCredentials.Where(credential => credential.ProviderId == provider.Id)
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        foreach (var credential in credentials)
        {
            credential.BaseUrlBinding = newBaseUrl;
            credential.ProtocolBinding = newProtocol;
            credential.LastTestedAtUtc = null;
            credential.LastTestSucceeded = null;
            credential.LastTestCode = null;
        }
        row.CredentialRevision++;
    }

    private static void ValidateRacePoolConfiguration(StoredRacePool pool)
    {
        ArgumentNullException.ThrowIfNull(pool.Members);
        if (!Enum.IsDefined(pool.FallbackMode) ||
            pool.CompetitionFirstOutputTimeoutSeconds is <= 0 or > RaceModelConfig.MaximumFirstOutputTimeoutSeconds ||
            pool.FallbackFirstOutputTimeoutSeconds is <= 0 or > RaceModelConfig.MaximumFirstOutputTimeoutSeconds ||
            pool.Members.Any(static member => member is null || !Enum.IsDefined(member.Stage)))
            throw new ArgumentException("Race-pool mode, member stage, and first-output timeouts must be valid.", nameof(pool));
    }

    public async Task DeleteRacePoolAsync(string racePoolId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(racePoolId);
        await using var db = new GatewayDbContext(_options);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await db.ExposedModels
            .Where(row => row.RacePoolId == racePoolId)
            .ExecuteDeleteAsync(cancellationToken)
            .ConfigureAwait(false);
        await db.RacePools
            .Where(row => row.Id == racePoolId)
            .ExecuteDeleteAsync(cancellationToken)
            .ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task DeleteProviderAsync(string providerId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(providerId);
        await using var db = new GatewayDbContext(_options);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var providerModelIds = await db.ProviderModels
            .Where(row => row.ProviderId == providerId)
            .Select(row => row.Id)
            .ToArrayAsync(cancellationToken)
            .ConfigureAwait(false);
        if (providerModelIds.Length > 0)
        {
            var affectedPoolIds = await db.RacePoolMembers
                .Where(row => providerModelIds.Contains(row.ProviderModelId))
                .Select(row => row.PoolId)
                .Distinct()
                .ToArrayAsync(cancellationToken)
                .ConfigureAwait(false);
            await db.ExposedModels
                .Where(row => row.DirectProviderModelId != null && providerModelIds.Contains(row.DirectProviderModelId!))
                .ExecuteDeleteAsync(cancellationToken)
                .ConfigureAwait(false);
            await db.RacePoolMembers
                .Where(row => providerModelIds.Contains(row.ProviderModelId))
                .ExecuteDeleteAsync(cancellationToken)
                .ConfigureAwait(false);
            await DeleteEmptyRacePoolsAsync(db, affectedPoolIds, cancellationToken).ConfigureAwait(false);
        }

        await db.Providers.Where(row => row.Id == providerId).ExecuteDeleteAsync(cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task DeleteProviderModelAsync(string providerModelId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(providerModelId);
        await using var db = new GatewayDbContext(_options);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var affectedPoolIds = await db.RacePoolMembers
            .Where(row => row.ProviderModelId == providerModelId)
            .Select(row => row.PoolId)
            .Distinct()
            .ToArrayAsync(cancellationToken)
            .ConfigureAwait(false);
        await db.ExposedModels
            .Where(row => row.DirectProviderModelId == providerModelId)
            .ExecuteDeleteAsync(cancellationToken)
            .ConfigureAwait(false);
        await db.RacePoolMembers
            .Where(row => row.ProviderModelId == providerModelId)
            .ExecuteDeleteAsync(cancellationToken)
            .ConfigureAwait(false);
        await db.ProviderModels.Where(row => row.Id == providerModelId).ExecuteDeleteAsync(cancellationToken).ConfigureAwait(false);
        await DeleteEmptyRacePoolsAsync(db, affectedPoolIds, cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }
    public async Task DeleteExposedModelAsync(string exposedModelId, CancellationToken cancellationToken = default) { await using var db = new GatewayDbContext(_options); await db.ExposedModels.Where(row => row.Id == exposedModelId).ExecuteDeleteAsync(cancellationToken).ConfigureAwait(false); }
    public async Task DeleteLocalApiKeyAsync(string localApiKeyId, CancellationToken cancellationToken = default) { await using var db = new GatewayDbContext(_options); await db.LocalApiKeys.Where(row => row.Id == localApiKeyId).ExecuteDeleteAsync(cancellationToken).ConfigureAwait(false); }

    public async Task<string?> GetAppSettingAsync(string key, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        await using var db = new GatewayDbContext(_options);
        return await db.AppSettings.AsNoTracking()
            .Where(row => row.Key == key)
            .Select(row => row.Value)
            .FirstOrDefaultAsync(cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task<IReadOnlyDictionary<string, string?>> GetAppSettingsAsync(IReadOnlyList<string> keys, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(keys);
        await using var db = new GatewayDbContext(_options);
        var rows = await db.AppSettings.AsNoTracking().Where(row => keys.Contains(row.Key)).ToListAsync(cancellationToken).ConfigureAwait(false);
        var values = keys.ToDictionary(key => key, _ => (string?)null, StringComparer.Ordinal);
        foreach (var row in rows) values[row.Key] = row.Value;
        return values;
    }

    /// <summary>Checks and replaces one settings snapshot in a single SQLite transaction.</summary>
    public async Task<bool> TrySetAppSettingsAsync(IReadOnlyDictionary<string, string?> expected,
        IReadOnlyDictionary<string, string> updated, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(expected);
        ArgumentNullException.ThrowIfNull(updated);
        if (expected.Count != updated.Count || expected.Keys.Any(key => !updated.ContainsKey(key)))
            throw new ArgumentException("settings_snapshot_keys_mismatch");
        await using var db = new GatewayDbContext(_options);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var keys = expected.Keys.ToArray();
        var rows = await db.AppSettings.Where(row => keys.Contains(row.Key)).ToListAsync(cancellationToken).ConfigureAwait(false);
        foreach (var key in keys)
            if (!string.Equals(rows.FirstOrDefault(row => row.Key == key)?.Value, expected[key], StringComparison.Ordinal))
                return false;
        foreach (var pair in updated)
        {
            var row = rows.FirstOrDefault(row => row.Key == pair.Key);
            if (row is null) { row = new AppSettingRow { Key = pair.Key }; db.AppSettings.Add(row); }
            row.Value = pair.Value; row.UpdatedAtUtc = DateTime.UtcNow;
        }
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return true;
    }

    public async Task SetAppSettingAsync(string key, string value, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        ArgumentNullException.ThrowIfNull(value);
        await using var db = new GatewayDbContext(_options);
        var row = await db.AppSettings.FindAsync([key], cancellationToken).ConfigureAwait(false) ?? new AppSettingRow { Key = key };
        row.Value = value;
        row.UpdatedAtUtc = DateTime.UtcNow;
        if (db.Entry(row).State == EntityState.Detached) db.AppSettings.Add(row);
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task SetAppSettingsAsync(
        IReadOnlyDictionary<string, string> values,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(values);
        if (values.Count == 0)
            return;
        if (values.Any(pair => string.IsNullOrWhiteSpace(pair.Key) || pair.Value is null))
            throw new ArgumentException("App setting keys and values must be valid.", nameof(values));

        await using var db = new GatewayDbContext(_options);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var now = DateTime.UtcNow;
        foreach (var (key, value) in values)
        {
            var row = await db.AppSettings.FindAsync([key], cancellationToken).ConfigureAwait(false)
                      ?? new AppSettingRow { Key = key };
            row.Value = value;
            row.UpdatedAtUtc = now;
            if (db.Entry(row).State == EntityState.Detached)
                db.AppSettings.Add(row);
        }

        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task UpsertAsync(StoredProviderModel source, CancellationToken cancellationToken, StoredProviderModel? expected = null)
    {
        await using var db = new GatewayDbContext(_options);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var row = await db.ProviderModels.FindAsync([source.Id], cancellationToken).ConfigureAwait(false) ?? new ProviderModelRow { Id = source.Id, CreatedAtUtc = DateTime.UtcNow };
        if (expected is not null)
        {
            if (db.Entry(row).State == EntityState.Detached || ToStored(row) != expected || source.ProviderId != expected.ProviderId)
                throw new InvalidOperationException("The model settings changed. Reopen the editor and try again.");
            var owner = await db.Providers.FindAsync([source.ProviderId], cancellationToken).ConfigureAwait(false);
            var next = StoredCustomModelConnection.Read(source.CustomConnectionJson);
            if (owner is null || source.CustomConnectionJson is not null && next?.Bind(source, ToStored(owner)) is null)
                throw new InvalidOperationException("The custom model connection is invalid.");
            var previous = StoredCustomModelConnection.Read(row.CustomConnectionJson);
            if (next is not null && previous is not null && next != previous &&
                (next.CredentialId == previous.CredentialId || next.ProtectedApiKey == previous.ProtectedApiKey))
                throw new InvalidOperationException("A changed custom model connection requires a new credential.");
            row.CustomConnectionJson = source.CustomConnectionJson;
        }
        var oldPublicModelId = row.PublicModelId;
        row.ProviderId = Required(source.ProviderId); row.UpstreamModelId = Required(source.UpstreamModelId); row.DisplayName = Required(source.DisplayName); row.PublicModelId = source.PublicModelId; row.CapabilitiesJson = Required(source.CapabilitiesJson); row.PricingJson = source.PricingJson; row.TestResultsJson = source.TestResultsJson; row.ReasoningEffortsJson = source.ReasoningEffortsJson; row.ReasoningHandlingJson = source.ReasoningHandlingJson; row.Protocol = source.Protocol; row.UseFastMode = source.UseFastMode; row.ContextWindowTokens = source.ContextWindowTokens; row.ModelTypesJson = source.ModelTypesJson; row.PrimaryModelType = source.PrimaryModelType; row.DefaultParametersJson = source.DefaultParametersJson; row.Enabled = source.Enabled; row.SortOrder = source.SortOrder; row.UpdatedAtUtc = DateTime.UtcNow;
        if (db.Entry(row).State == EntityState.Detached) db.ProviderModels.Add(row);
        if (!string.IsNullOrWhiteSpace(oldPublicModelId) && !string.Equals(oldPublicModelId, row.PublicModelId, StringComparison.Ordinal) && !string.IsNullOrWhiteSpace(row.PublicModelId))
        {
            var setting = await db.AppSettings.FindAsync(["Video.AnalysisModel"], cancellationToken).ConfigureAwait(false);
            if (setting is not null && string.Equals(setting.Value, oldPublicModelId, StringComparison.OrdinalIgnoreCase))
            {
                setting.Value = row.PublicModelId;
                setting.UpdatedAtUtc = DateTime.UtcNow;
            }
        }
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task UpsertAsync(StoredExposedModel source, CancellationToken cancellationToken)
    {
        await using var db = new GatewayDbContext(_options);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var row = await db.ExposedModels.FindAsync([source.Id], cancellationToken).ConfigureAwait(false) ?? new ExposedModelRow { Id = source.Id, CreatedAtUtc = DateTime.UtcNow };
        var oldPublicModelId = row.PublicModelId;
        row.PublicModelId = Required(source.PublicModelId); row.DisplayName = Required(source.DisplayName); row.Kind = Required(source.Kind); row.DirectProviderModelId = source.DirectProviderModelId; row.RaceConfigJson = source.RaceConfigJson; row.RacePoolId = source.RacePoolId; row.Enabled = source.Enabled; row.SortOrder = source.SortOrder; row.UpdatedAtUtc = DateTime.UtcNow;
        if (db.Entry(row).State == EntityState.Detached) db.ExposedModels.Add(row);
        if (!string.IsNullOrWhiteSpace(oldPublicModelId) && !string.Equals(oldPublicModelId, row.PublicModelId, StringComparison.Ordinal))
        {
            var setting = await db.AppSettings.FindAsync(["Video.AnalysisModel"], cancellationToken).ConfigureAwait(false);
            if (setting is not null && string.Equals(setting.Value, oldPublicModelId, StringComparison.OrdinalIgnoreCase))
            {
                setting.Value = row.PublicModelId;
                setting.UpdatedAtUtc = DateTime.UtcNow;
            }
        }
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    private static string Required(string value) => string.IsNullOrWhiteSpace(value) ? throw new ArgumentException("A required persisted value is empty.") : value.Trim();

    private static async Task DeleteEmptyRacePoolsAsync(
        GatewayDbContext db,
        IReadOnlyCollection<string> candidatePoolIds,
        CancellationToken cancellationToken)
    {
        if (candidatePoolIds.Count == 0)
        {
            return;
        }

        // A pool can be shared by multiple exposed models. Only remove the
        // pool (and its race exposures) once all of its members are gone.
        var emptyPoolIds = await db.RacePools
            .Where(pool => candidatePoolIds.Contains(pool.Id) &&
                           !db.RacePoolMembers.Any(member => member.PoolId == pool.Id))
            .Select(pool => pool.Id)
            .ToArrayAsync(cancellationToken)
            .ConfigureAwait(false);
        if (emptyPoolIds.Length == 0)
        {
            return;
        }

        await db.ExposedModels
            .Where(row => row.RacePoolId != null && emptyPoolIds.Contains(row.RacePoolId!))
            .ExecuteDeleteAsync(cancellationToken)
            .ConfigureAwait(false);
        await db.RacePools
            .Where(pool => emptyPoolIds.Contains(pool.Id))
            .ExecuteDeleteAsync(cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task UpsertSearchProviderAsync(StoredSearchProvider provider, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(provider);
        if (!WindowsDpapiSecretProtector.IsProtectedEnvelope(provider.ProtectedApiKey))
        {
            throw new ArgumentException("Search provider keys must be a valid DPAPI envelope.", nameof(provider));
        }

        await using var db = new GatewayDbContext(_options);
        var row = await db.SearchProviders.FindAsync([provider.Id], cancellationToken).ConfigureAwait(false)
            ?? new SearchProviderRow { Id = provider.Id, CreatedAtUtc = DateTime.UtcNow };

        row.Name = Required(provider.Name);
        row.Kind = Required(provider.Kind);
        row.EndpointUrl = Required(provider.EndpointUrl);
        row.ProtectedApiKey = provider.ProtectedApiKey;
        row.Priority = provider.Priority;
        row.Weight = provider.Weight;
        row.CostPerSearch = provider.CostPerSearch;
        row.DailyLimit = provider.DailyLimit;
        row.MonthlyLimit = provider.MonthlyLimit;
        row.TotalLimit = provider.TotalLimit;
        row.RequestsPerMinute = provider.RequestsPerMinute;
        row.CustomJsonConfig = provider.CustomJsonConfig;
        row.Enabled = provider.Enabled;
        row.SortOrder = provider.SortOrder;
        row.UpdatedAtUtc = DateTime.UtcNow;

        if (db.Entry(row).State == EntityState.Detached)
        {
            db.SearchProviders.Add(row);
        }

        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task DeleteSearchProviderAsync(string providerId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(providerId);
        await using var db = new GatewayDbContext(_options);
        await db.SearchProviders.Where(row => row.Id == providerId).ExecuteDeleteAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task UpdateSearchQuotaAsync(StoredSearchQuota quota, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(quota);
        await using var db = new GatewayDbContext(_options);
        var row = await db.SearchQuotas.FindAsync([quota.ProviderId], cancellationToken).ConfigureAwait(false)
            ?? new SearchQuotaUsageRow { ProviderId = quota.ProviderId };

        row.UsedToday = quota.UsedToday;
        row.UsedThisMonth = quota.UsedThisMonth;
        row.TotalUsed = quota.TotalUsed;
        row.LastResetDate = Required(quota.LastResetDate);
        row.ConsecutiveFailures = quota.ConsecutiveFailures;
        row.CircuitBreakerUntilUtc = quota.CircuitBreakerUntilUtc;
        row.UpdatedAtUtc = DateTime.UtcNow;

        if (db.Entry(row).State == EntityState.Detached)
        {
            db.SearchQuotas.Add(row);
        }

        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
    }

    private static StoredProvider ToStored(ProviderRow row) => new(row.Id, row.Name, row.BaseUrl, row.ProtectedApiKey, row.Enabled, row.SortOrder, row.TestConcurrency, row.TimeoutSeconds, row.Kind, row.QuotaReferenceJson, row.Protocol, row.CredentialStrategy, row.PrimaryCredentialId, row.CredentialRevision);
    private static StoredProviderCredential ToStored(ProviderCredentialRow row) => new(row.Id, row.ProviderId, row.Alias, row.ProtectedApiKey, row.BaseUrlBinding, row.ProtocolBinding, row.Enabled, row.SortOrder, row.LastTestedAtUtc, row.LastTestSucceeded, row.LastTestCode);
    private static StoredProviderModel ToStored(ProviderModelRow row) => new(row.Id, row.ProviderId, row.UpstreamModelId, row.DisplayName, row.CapabilitiesJson, row.Enabled, row.SortOrder, row.PricingJson, row.PublicModelId, row.TestResultsJson, row.ReasoningEffortsJson, row.ReasoningHandlingJson, row.Protocol, row.UseFastMode, row.ContextWindowTokens, row.ModelTypesJson, row.PrimaryModelType, row.CustomConnectionJson, row.DefaultParametersJson);
    private static StoredExposedModel ToStored(ExposedModelRow row) => new(row.Id, row.PublicModelId, row.DisplayName, row.Kind, row.DirectProviderModelId, row.RaceConfigJson, row.Enabled, row.SortOrder, row.RacePoolId);
    private static StoredLocalApiKey ToStored(LocalApiKeyRow row) => new(row.Id, row.Name, row.KeyHash, row.Enabled, row.CreatedAtUtc, row.LastUsedAtUtc, row.ProtectedRawKey);
    private static StoredRacePool ToStored(RacePoolRow row, RacePoolMemberRow[] members) => new(row.Id, row.Name, row.AllowUnknownCapabilities, members.Select(member => new StoredRacePoolMember(member.Id, member.PoolId, member.ProviderModelId, member.Priority, member.IsEnabled, member.Stage)).ToArray(), row.FallbackMode, row.EnableInternalReuse, row.CompetitionFirstOutputTimeoutSeconds, row.FallbackFirstOutputTimeoutSeconds, ReasoningDefaults.Normalize(row.DefaultReasoningEffort));
    private static StoredSearchProvider ToStored(SearchProviderRow row) => new(row.Id, row.Name, row.Kind, row.EndpointUrl, row.ProtectedApiKey, row.Priority, row.Weight, row.CostPerSearch, row.DailyLimit, row.MonthlyLimit, row.TotalLimit, row.RequestsPerMinute, row.CustomJsonConfig, row.Enabled, row.SortOrder);
    private static StoredSearchQuota ToStored(SearchQuotaUsageRow row) => new(row.ProviderId, row.UsedToday, row.UsedThisMonth, row.TotalUsed, row.LastResetDate, row.ConsecutiveFailures, row.CircuitBreakerUntilUtc);
}
