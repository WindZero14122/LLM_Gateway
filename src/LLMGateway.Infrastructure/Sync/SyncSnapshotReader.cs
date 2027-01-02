using LLMGateway.Core;
using LLMGateway.Core.Sync;
using LLMGateway.Core.Inspirations;
using Microsoft.EntityFrameworkCore;

using LLMGateway.Infrastructure.Persistence;
using System.Text.Json;
using System.Text.Json.Serialization;
namespace LLMGateway.Infrastructure.Sync;

public sealed record LocalSyncSnapshot(
    long DataRevision,
    PortableConfigurationGraph? ConfigurationGraph,
    IReadOnlyList<PortableProject> Projects,
    IReadOnlyList<PortableInspiration> Inspirations,
    IReadOnlyList<PortableSetting> Settings,
    IReadOnlyList<PortableSecret> Secrets,
    SyncScopeOptions? Scope = null)
{
    [JsonIgnore]
    public IReadOnlyDictionary<string, byte[]> AttachmentObjects { get; init; }
        = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);

    [JsonIgnore]
    public IReadOnlySet<string> LocalOnlyProviderCredentialIds { get; init; }
        = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
}

public static class SyncSnapshotReader
{
    public static async Task<LocalSyncSnapshot> ReadSnapshotAsync(
        GatewayDbContext db,
        SyncScopeOptions scope,
        IReversibleSecretProtector secretProtector,
        CancellationToken cancellationToken = default,
        IDataDirectoryProvider? dataDirectories = null)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(scope);

        var state = await db.SyncDatabaseStates.AsNoTracking().FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        var dataRevision = state?.DataRevision ?? 1L;

        PortableConfigurationGraph? configGraph = null;
        if (scope.SyncConfiguration)
        {
            var providers = await db.Providers.AsNoTracking().OrderBy(p => p.SortOrder).ToListAsync(cancellationToken).ConfigureAwait(false);
            var models = await db.ProviderModels.AsNoTracking().OrderBy(m => m.SortOrder).ToListAsync(cancellationToken).ConfigureAwait(false);
            var exposed = await db.ExposedModels.AsNoTracking().OrderBy(e => e.SortOrder).ToListAsync(cancellationToken).ConfigureAwait(false);
            var pools = await db.RacePools.AsNoTracking().ToListAsync(cancellationToken).ConfigureAwait(false);
            var members = await db.RacePoolMembers.AsNoTracking().OrderBy(m => m.Priority).ToListAsync(cancellationToken).ConfigureAwait(false);
            var search = await db.SearchProviders.AsNoTracking().OrderBy(s => s.SortOrder).ToListAsync(cancellationToken).ConfigureAwait(false);

            var basaltIds = providers.Where(p => p.Kind == ProviderKind.Basalt).Select(p => p.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var basaltModelIds = models.Where(m => basaltIds.Contains(m.ProviderId)).Select(m => m.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var basaltPoolIds = members.Where(m => basaltModelIds.Contains(m.ProviderModelId)).Select(m => m.PoolId).ToHashSet(StringComparer.OrdinalIgnoreCase);
            providers.RemoveAll(p => basaltIds.Contains(p.Id));
            models.RemoveAll(m => basaltModelIds.Contains(m.Id));
            pools.RemoveAll(p => basaltPoolIds.Contains(p.Id));
            exposed.RemoveAll(e => e.DirectProviderModelId is { } direct && basaltModelIds.Contains(direct) ||
                e.RacePoolId is { } pool && basaltPoolIds.Contains(pool));

            var membersByPool = members.GroupBy(m => m.PoolId).ToDictionary(g => g.Key, g => g.ToArray());

            var pProviders = providers.Select(p => new PortableProvider(
                p.Id, p.Name, p.BaseUrl, p.Kind, p.Enabled, p.SortOrder, p.TestConcurrency, p.TimeoutSeconds, p.QuotaReferenceJson, p.Protocol)).ToArray();

            var pModels = models.Select(m => new PortableProviderModel(
                m.Id, m.ProviderId, m.UpstreamModelId, m.DisplayName, m.CapabilitiesJson, m.Enabled, m.SortOrder,
                m.PricingJson, m.PublicModelId, m.ReasoningEffortsJson, m.ReasoningHandlingJson, m.Protocol,
                m.UseFastMode, m.ContextWindowTokens, m.ModelTypesJson, m.PrimaryModelType, m.DefaultParametersJson)).ToArray();

            var pExposed = exposed.Select(e => new PortableExposedModel(
                e.Id, e.PublicModelId, e.DisplayName, e.Kind, e.DirectProviderModelId, e.RaceConfigJson, e.Enabled, e.SortOrder, e.RacePoolId)).ToArray();

            var pPools = pools.Select(p => new PortableRacePool(
                p.Id, p.Name, p.AllowUnknownCapabilities,
                membersByPool.TryGetValue(p.Id, out var pmList)
                    ? pmList.Select(pm => new PortableRacePoolMember(pm.Id, pm.PoolId, pm.ProviderModelId, pm.Priority, pm.IsEnabled, pm.Stage)).ToArray()
                    : Array.Empty<PortableRacePoolMember>(),
                p.FallbackMode, p.EnableInternalReuse, p.CompetitionFirstOutputTimeoutSeconds, p.FallbackFirstOutputTimeoutSeconds, p.DefaultReasoningEffort)).ToArray();

            var pSearch = search.Select(s => new PortableSearchProvider(
                s.Id, s.Name, s.Kind, s.EndpointUrl, s.Priority, s.Weight, s.CostPerSearch, s.DailyLimit, s.MonthlyLimit, s.TotalLimit, s.RequestsPerMinute, s.CustomJsonConfig, s.Enabled, s.SortOrder)).ToArray();

            configGraph = new PortableConfigurationGraph(pProviders, pModels, pExposed, pPools, pSearch, null);
        }

        var projects = new List<PortableProject>();
        if (scope.SyncProjects)
        {
            var dbProjects = await db.InspirationProjects.AsNoTracking().OrderBy(p => p.SortOrder).ToListAsync(cancellationToken).ConfigureAwait(false);
            projects.AddRange(dbProjects.Select(p => new PortableProject(p.Id, p.Name, p.SortOrder, p.CreatedAtUtc, false)));
        }

        var inspirations = new List<PortableInspiration>();
        var attachmentObjects = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
        if (scope.SyncInspirations)
        {
            var items = await db.InspirationItems.AsNoTracking().ToListAsync(cancellationToken).ConfigureAwait(false);
            var reviews = await db.InspirationReviews.AsNoTracking().ToListAsync(cancellationToken).ConfigureAwait(false);
            var attachments = await db.InspirationAttachments.AsNoTracking().ToListAsync(cancellationToken).ConfigureAwait(false);

            var reviewsByItem = reviews.ToDictionary(r => r.ItemId, r => r);
            var attachmentsByItem = attachments.GroupBy(a => a.ItemId).ToDictionary(g => g.Key, g => g.ToArray());

            foreach (var item in items)
            {
                PortableInspirationReview? pRev = null;
                if (reviewsByItem.TryGetValue(item.Id, out var rRow) && rRow.State != InspirationReviewState.None)
                {
                    pRev = new PortableInspirationReview(
                        rRow.State, rRow.Text, rRow.SuggestedPriority, rRow.ModelId, rRow.ReviewedAtUtc, rRow.PriorityDecisionMetadataJson, null);
                }

                var pAtts = new List<PortableInspirationAttachment>();
                if (attachmentsByItem.TryGetValue(item.Id, out var attList))
                {
                    foreach (var attachment in attList)
                    {
                        if (dataDirectories is null)
                        {
                            throw new InvalidOperationException("读取灵感附件同步数据需要数据目录服务。");
                        }

                        var filePath = SyncAttachmentPathPolicy.Resolve(dataDirectories, attachment.RelativePath);
                        if (!File.Exists(filePath))
                        {
                            throw new FileNotFoundException("灵感附件文件不存在，已取消同步以避免丢失附件。", filePath);
                        }
                        if (attachment.Length is <= 0 or > SqliteInspirationRepository.MaximumAttachmentBytes)
                        {
                            throw new InvalidDataException("灵感附件长度超出允许范围，已取消同步。");
                        }

                        var bytes = await File.ReadAllBytesAsync(filePath, cancellationToken).ConfigureAwait(false);
                        if (bytes.LongLength != attachment.Length)
                        {
                            throw new InvalidDataException("灵感附件文件长度与数据库记录不匹配，已取消同步。");
                        }
                        var portableAttachment = new PortableInspirationAttachment(attachment.Id, attachment.FileName, attachment.MediaType,
                            attachment.Length, string.Empty, attachment.CreatedAtUtc);
                        SyncDocumentValidator.ValidateAttachmentBytes(portableAttachment, bytes);
                        var objectHash = SyncMergeEngine.ComputeSha256(bytes);
                        attachmentObjects.TryAdd(objectHash, bytes);
                        pAtts.Add(new PortableInspirationAttachment(
                            attachment.Id, attachment.FileName, attachment.MediaType, attachment.Length, objectHash, attachment.CreatedAtUtc));
                    }
                }

                inspirations.Add(new PortableInspiration(
                    item.Id, item.WorkspaceId, item.Title, item.Body, item.Priority, item.IsReviewing, item.Source, item.CreatedAtUtc, item.UpdatedAtUtc, item.ArchivedAtUtc, false, pRev, pAtts));
            }
        }

        var settings = new List<PortableSetting>();
        if (scope.SyncSettings)
        {
            var allowed = SyncScopePolicy.AllowedSettingKeys;
            var appSettings = await db.AppSettings.AsNoTracking().Where(s => allowed.Contains(s.Key)).ToListAsync(cancellationToken).ConfigureAwait(false);
            settings.AddRange(appSettings.Select(s => new PortableSetting(s.Key, SanitizeSettingValue(s.Key, s.Value))));
        }

        var localOnlyProviderCredentialIds = await db.Providers.AsNoTracking()
            .Where(static provider => provider.CredentialStrategy != ProviderCredentialStrategy.LegacySingle)
            .Select(static provider => provider.Id).ToHashSetAsync(StringComparer.OrdinalIgnoreCase, cancellationToken).ConfigureAwait(false);

        var secrets = new List<PortableSecret>();
        if (scope.SyncApiKeys && secretProtector is not null)
        {
            var providers = await db.Providers.AsNoTracking().ToListAsync(cancellationToken).ConfigureAwait(false);
            foreach (var p in providers)
            {
                if (p.Kind == ProviderKind.Basalt) continue;
                if (p.CredentialStrategy != ProviderCredentialStrategy.LegacySingle)
                {
                    secrets.Add(new PortableSecret($"secret/provider/{p.Id}/apiKey", SyncSecretDisposition.Omitted, null));
                    continue;
                }
                TryAddSecret(secrets, secretProtector, $"secret/provider/{p.Id}/apiKey", p.ProtectedApiKey);
            }

            var searchProviders = await db.SearchProviders.AsNoTracking().ToListAsync(cancellationToken).ConfigureAwait(false);
            foreach (var p in searchProviders)
            {
                TryAddSecret(secrets, secretProtector, $"secret/search-provider/{p.Id}/apiKey", p.ProtectedApiKey);
            }

            var priorityDecisionJson = await db.AppSettings.AsNoTracking()
                .Where(setting => setting.Key == InspirationPriorityDecisionSettings.SettingKey)
                .Select(setting => setting.Value)
                .SingleOrDefaultAsync(cancellationToken).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(priorityDecisionJson))
            {
                var priorityDecision = JsonSerializer.Deserialize<InspirationPriorityDecisionSettings>(priorityDecisionJson)
                    ?? throw new InvalidDataException("优先级决策配置无法读取，已取消同步以保护其 API Key。");
                TryAddSecret(secrets, secretProtector, SyncScopePolicy.InspirationPriorityOpenAiSecretKey, priorityDecision.OpenAiApiKeyProtected);
                TryAddSecret(secrets, secretProtector, SyncScopePolicy.InspirationPriorityTypeSafeSecretKey, priorityDecision.TypeSafeApiKeyProtected);
            }
        }

        return new LocalSyncSnapshot(dataRevision, configGraph, projects, inspirations, settings, secrets, scope)
        {
            AttachmentObjects = attachmentObjects,
            LocalOnlyProviderCredentialIds = localOnlyProviderCredentialIds
        };
    }

    private static void TryAddSecret(
        ICollection<PortableSecret> secrets,
        IReversibleSecretProtector protector,
        string key,
        string? protectedValue)
    {
        if (string.IsNullOrWhiteSpace(protectedValue))
        {
            secrets.Add(new PortableSecret(key, SyncSecretDisposition.Clear, null));
            return;
        }
        if (!WindowsDpapiSecretProtector.IsProtectedEnvelope(protectedValue)) return;
        try
        {
            var plaintext = protector.Unprotect(protectedValue);
            secrets.Add(string.Equals(plaintext, ProviderApiKeyConstants.UnconfiguredMarker, StringComparison.Ordinal)
                ? new PortableSecret(key, SyncSecretDisposition.Clear, null)
                : new PortableSecret(key, SyncSecretDisposition.Set, plaintext));
        }
        catch
        {
            // A credential that cannot be decrypted is omitted so sync never clears a valid destination key.
        }
    }

    private static string SanitizeSettingValue(string key, string value)
    {
        if (!string.Equals(key, InspirationPriorityDecisionSettings.SettingKey, StringComparison.Ordinal) || string.IsNullOrWhiteSpace(value))
        {
            return value;
        }

        try
        {
            var settings = JsonSerializer.Deserialize<InspirationPriorityDecisionSettings>(value)
                ?? throw new InvalidDataException("优先级决策配置为空，已取消同步。");
            return JsonSerializer.Serialize(settings with { OpenAiApiKeyProtected = null, TypeSafeApiKeyProtected = null });
        }
        catch (JsonException exception)
        {
            throw new InvalidDataException("优先级决策配置格式无效，已取消同步以保护其 API Key。", exception);
        }
    }
}
