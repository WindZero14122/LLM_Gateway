using System.Security.Cryptography;
using System.Text.Json;
using LLMGateway.Core;
using LLMGateway.Core.Sync;
using LLMGateway.Core.Inspirations;
using Microsoft.EntityFrameworkCore;

using LLMGateway.Infrastructure.Persistence;
using LLMGateway.Infrastructure.ProjectContext;
namespace LLMGateway.Infrastructure.Sync;

public static class SyncImportWriter
{
    public static async Task<bool> TryApplySnapshotAsync(
        GatewayDbContext db,
        LocalSyncSnapshot mergedSnapshot,
        IReversibleSecretProtector secretProtector,
        long expectedDataRevision,
        CancellationToken cancellationToken = default,
        IDataDirectoryProvider? dataDirectories = null)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(mergedSnapshot);
        ArgumentNullException.ThrowIfNull(secretProtector);

        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        using var stagedAttachmentFiles = new AttachmentStaging();
        var filesToDelete = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        var currentState = await db.SyncDatabaseStates.FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        var currentRevision = currentState?.DataRevision ?? 1L;

        if (currentRevision != expectedDataRevision)
        {
            await transaction.RollbackAsync(cancellationToken).ConfigureAwait(false);
            return false; // Concurrent local change detected
        }

        var secretsByKey = mergedSnapshot.Secrets.ToDictionary(s => s.Key, s => s);
        var scope = mergedSnapshot.Scope ?? new SyncScopeOptions();

        if (scope.SyncConfiguration && mergedSnapshot.ConfigurationGraph is { } config)
        {
            var existingProviders = await db.Providers.ToListAsync(cancellationToken).ConfigureAwait(false);
            var incomingProviderIds = config.Providers.Select(p => p.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var incomingProvidersById = config.Providers.ToDictionary(static provider => provider.Id, StringComparer.OrdinalIgnoreCase);
            var localOnlyProviders = existingProviders.Where(static provider =>
                provider.CredentialStrategy != ProviderCredentialStrategy.LegacySingle).ToArray();

            var oauthAccounts = await db.OAuthAccounts.AsNoTracking().ToListAsync(cancellationToken).ConfigureAwait(false);
            var oauthProviderIds = oauthAccounts.Select(o => o.ProviderId).ToHashSet(StringComparer.OrdinalIgnoreCase);

            foreach (var localProvider in localOnlyProviders)
            {
                if (!incomingProvidersById.TryGetValue(localProvider.Id, out var incoming) ||
                    !string.Equals(localProvider.BaseUrl.TrimEnd('/'), incoming.BaseUrl.TrimEnd('/'), StringComparison.OrdinalIgnoreCase) ||
                    localProvider.Protocol != incoming.Protocol ||
                    localProvider.Kind != incoming.Kind)
                {
                    await transaction.RollbackAsync(cancellationToken).ConfigureAwait(false);
                    return false;
                }
                var legacySecretKey = $"secret/provider/{localProvider.Id}/apiKey";
                if (scope.SyncApiKeys && secretsByKey.TryGetValue(legacySecretKey, out var remoteLegacySecret) &&
                    remoteLegacySecret.Disposition != SyncSecretDisposition.Omitted)
                {
                    await transaction.RollbackAsync(cancellationToken).ConfigureAwait(false);
                    return false;
                }
            }

            // Basalt processes, descriptors and their routes remain local to each device.
            var localBasaltIds = existingProviders.Where(p => p.Kind == ProviderKind.Basalt)
                .Select(p => p.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (config.Providers.Any(p => p.Kind == ProviderKind.Basalt || localBasaltIds.Contains(p.Id)))
            {
                await transaction.RollbackAsync(cancellationToken).ConfigureAwait(false);
                return false;
            }

            foreach (var existing in existingProviders)
            {
                if (!incomingProviderIds.Contains(existing.Id))
                {
                    if (existing.Kind == ProviderKind.Basalt || oauthProviderIds.Contains(existing.Id))
                    {
                        // Protect local OAuth accounts from accidental cascade deletion
                        continue;
                    }
                    db.Providers.Remove(existing);
                }
            }

            foreach (var p in config.Providers)
            {
                var row = existingProviders.FirstOrDefault(e => string.Equals(e.Id, p.Id, StringComparison.OrdinalIgnoreCase));
                var secretKey = $"secret/provider/{p.Id}/apiKey";

                string protectedApiKey = row?.ProtectedApiKey ?? string.Empty;
                if (row is not null && row.CredentialStrategy != ProviderCredentialStrategy.LegacySingle)
                {
                    protectedApiKey = row.ProtectedApiKey;
                }
                else if (scope.SyncApiKeys && secretsByKey.TryGetValue(secretKey, out var sec) && sec.Disposition == SyncSecretDisposition.Clear)
                {
                    protectedApiKey = p.Kind is ProviderKind.CodexOAuth or ProviderKind.AntigravityOAuth or ProviderKind.AcpAgent
                        ? string.Empty
                        : secretProtector!.Protect(ProviderApiKeyConstants.UnconfiguredMarker);
                }
                else if (scope.SyncApiKeys && secretsByKey.TryGetValue(secretKey, out sec) && sec.Disposition == SyncSecretDisposition.Set && !string.IsNullOrWhiteSpace(sec.PlaintextSecret))
                {
                    protectedApiKey = secretProtector!.Protect(sec!.PlaintextSecret!);
                }
                else if (string.IsNullOrWhiteSpace(protectedApiKey))
                {
                    protectedApiKey = p.Kind is ProviderKind.CodexOAuth or ProviderKind.AntigravityOAuth or ProviderKind.AcpAgent
                        ? string.Empty
                        : WindowsDpapiSecretProtector.IsProtectedEnvelope(row?.ProtectedApiKey)
                            ? row!.ProtectedApiKey
                            : secretProtector!.Protect(ProviderApiKeyConstants.UnconfiguredMarker);
                }

                if (row is null)
                {
                    row = new ProviderRow
                    {
                        Id = p.Id,
                        Name = p.Name,
                        BaseUrl = p.BaseUrl,
                        ProtectedApiKey = protectedApiKey,
                        Kind = p.Kind,
                        Enabled = p.Enabled,
                        SortOrder = p.SortOrder,
                        TestConcurrency = p.TestConcurrency,
                        TimeoutSeconds = p.TimeoutSeconds,
                        QuotaReferenceJson = p.QuotaReferenceJson,
                        Protocol = p.Protocol,
                        CreatedAtUtc = DateTime.UtcNow,
                        UpdatedAtUtc = DateTime.UtcNow
                    };
                    db.Providers.Add(row);
                }
                else
                {
                    row.Name = p.Name;
                    row.BaseUrl = p.BaseUrl;
                    row.Kind = p.Kind;
                    row.Enabled = p.Enabled;
                    row.SortOrder = p.SortOrder;
                    row.TestConcurrency = p.TestConcurrency;
                    row.TimeoutSeconds = p.TimeoutSeconds;
                    row.QuotaReferenceJson = p.QuotaReferenceJson;
                    row.Protocol = p.Protocol;
                    row.ProtectedApiKey = protectedApiKey;
                    row.UpdatedAtUtc = DateTime.UtcNow;
                }
            }

            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

            var existingModels = await db.ProviderModels.ToListAsync(cancellationToken).ConfigureAwait(false);
            var localBasaltModelIds = existingModels.Where(m => localBasaltIds.Contains(m.ProviderId))
                .Select(m => m.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (config.ProviderModels.Any(m => localBasaltIds.Contains(m.ProviderId) || localBasaltModelIds.Contains(m.Id)))
            {
                await transaction.RollbackAsync(cancellationToken).ConfigureAwait(false);
                return false;
            }
            var incomingModelIds = config.ProviderModels.Select(m => m.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);

            foreach (var em in existingModels)
            {
                if (!localBasaltIds.Contains(em.ProviderId) && !incomingModelIds.Contains(em.Id))
                {
                    db.ProviderModels.Remove(em);
                }
            }

            foreach (var m in config.ProviderModels)
            {
                var row = existingModels.FirstOrDefault(e => string.Equals(e.Id, m.Id, StringComparison.OrdinalIgnoreCase));
                if (row is null)
                {
                    row = new ProviderModelRow
                    {
                        Id = m.Id,
                        ProviderId = m.ProviderId,
                        UpstreamModelId = m.UpstreamModelId,
                        DisplayName = m.DisplayName,
                        CapabilitiesJson = m.CapabilitiesJson,
                        Enabled = m.Enabled,
                        SortOrder = m.SortOrder,
                        PricingJson = m.PricingJson,
                        PublicModelId = m.PublicModelId,
                        ReasoningEffortsJson = m.ReasoningEffortsJson,
                        ReasoningHandlingJson = m.ReasoningHandlingJson,
                        Protocol = m.Protocol,
                        UseFastMode = m.UseFastMode,
                        ContextWindowTokens = m.ContextWindowTokens,
                        ModelTypesJson = m.ModelTypesJson,
                        PrimaryModelType = m.PrimaryModelType,
                        DefaultParametersJson = m.DefaultParametersJson,
                        CreatedAtUtc = DateTime.UtcNow,
                        UpdatedAtUtc = DateTime.UtcNow
                    };
                    db.ProviderModels.Add(row);
                }
                else
                {
                    row.DisplayName = m.DisplayName;
                    row.CapabilitiesJson = m.CapabilitiesJson;
                    row.Enabled = m.Enabled;
                    row.SortOrder = m.SortOrder;
                    row.PricingJson = m.PricingJson;
                    row.PublicModelId = m.PublicModelId;
                    row.ReasoningEffortsJson = m.ReasoningEffortsJson;
                    row.ReasoningHandlingJson = m.ReasoningHandlingJson;
                    row.Protocol = m.Protocol;
                    row.UseFastMode = m.UseFastMode;
                    row.ContextWindowTokens = m.ContextWindowTokens;
                    row.ModelTypesJson = m.ModelTypesJson;
                    row.PrimaryModelType = m.PrimaryModelType;
                    row.DefaultParametersJson = m.DefaultParametersJson;
                    row.UpdatedAtUtc = DateTime.UtcNow;
                }
            }

            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

            var existingPools = await db.RacePools.ToListAsync(cancellationToken).ConfigureAwait(false);
            var existingMembers = await db.RacePoolMembers.ToListAsync(cancellationToken).ConfigureAwait(false);
            var localBasaltPoolIds = existingMembers.Where(m => localBasaltModelIds.Contains(m.ProviderModelId))
                .Select(m => m.PoolId).ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (config.RacePools.Any(p => localBasaltPoolIds.Contains(p.Id) ||
                p.Members.Any(m => localBasaltModelIds.Contains(m.ProviderModelId))))
            {
                await transaction.RollbackAsync(cancellationToken).ConfigureAwait(false);
                return false;
            }
            var incomingPoolIds = config.RacePools.Select(p => p.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);

            foreach (var ep in existingPools)
            {
                if (!localBasaltPoolIds.Contains(ep.Id) && !incomingPoolIds.Contains(ep.Id))
                {
                    db.RacePools.Remove(ep);
                }
            }

            foreach (var pool in config.RacePools)
            {
                var pRow = existingPools.FirstOrDefault(e => string.Equals(e.Id, pool.Id, StringComparison.OrdinalIgnoreCase));
                if (pRow is null)
                {
                    pRow = new RacePoolRow
                    {
                        Id = pool.Id,
                        Name = pool.Name,
                        AllowUnknownCapabilities = pool.AllowUnknownCapabilities,
                        FallbackMode = pool.FallbackMode,
                        EnableInternalReuse = pool.EnableInternalReuse,
                        CompetitionFirstOutputTimeoutSeconds = pool.CompetitionFirstOutputTimeoutSeconds,
                        FallbackFirstOutputTimeoutSeconds = pool.FallbackFirstOutputTimeoutSeconds,
                        DefaultReasoningEffort = ReasoningDefaults.Normalize(pool.DefaultReasoningEffort),
                        CreatedAtUtc = DateTime.UtcNow,
                        UpdatedAtUtc = DateTime.UtcNow
                    };
                    db.RacePools.Add(pRow);
                }
                else
                {
                    pRow.Name = pool.Name;
                    pRow.AllowUnknownCapabilities = pool.AllowUnknownCapabilities;
                    pRow.FallbackMode = pool.FallbackMode;
                    pRow.EnableInternalReuse = pool.EnableInternalReuse;
                    pRow.CompetitionFirstOutputTimeoutSeconds = pool.CompetitionFirstOutputTimeoutSeconds;
                    pRow.FallbackFirstOutputTimeoutSeconds = pool.FallbackFirstOutputTimeoutSeconds;
                    pRow.DefaultReasoningEffort = ReasoningDefaults.Normalize(pool.DefaultReasoningEffort);
                    pRow.UpdatedAtUtc = DateTime.UtcNow;
                }

                var poolMembers = existingMembers.Where(m => string.Equals(m.PoolId, pool.Id, StringComparison.OrdinalIgnoreCase)).ToList();
                var incomingMemberIds = pool.Members.Select(m => m.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);

                foreach (var em in poolMembers)
                {
                    if (!incomingMemberIds.Contains(em.Id))
                    {
                        db.RacePoolMembers.Remove(em);
                    }
                }

                foreach (var pm in pool.Members)
                {
                    var mRow = poolMembers.FirstOrDefault(e => string.Equals(e.Id, pm.Id, StringComparison.OrdinalIgnoreCase));
                    if (mRow is null)
                    {
                        mRow = new RacePoolMemberRow
                        {
                            Id = pm.Id,
                            PoolId = pm.PoolId,
                            ProviderModelId = pm.ProviderModelId,
                            Priority = pm.Priority,
                            IsEnabled = pm.IsEnabled,
                            Stage = pm.Stage,
                            CreatedAtUtc = DateTime.UtcNow,
                            UpdatedAtUtc = DateTime.UtcNow
                        };
                        db.RacePoolMembers.Add(mRow);
                    }
                    else
                    {
                        mRow.Priority = pm.Priority;
                        mRow.IsEnabled = pm.IsEnabled;
                        mRow.Stage = pm.Stage;
                        mRow.UpdatedAtUtc = DateTime.UtcNow;
                    }
                }
            }

            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

            var existingExposed = await db.ExposedModels.ToListAsync(cancellationToken).ConfigureAwait(false);
            bool IsLocalRoute(string? direct, string? pool) =>
                direct is not null && localBasaltModelIds.Contains(direct) || pool is not null && localBasaltPoolIds.Contains(pool);
            var localBasaltRouteIds = existingExposed.Where(e => IsLocalRoute(e.DirectProviderModelId, e.RacePoolId))
                .Select(e => e.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (config.ExposedModels.Any(e => localBasaltRouteIds.Contains(e.Id) || IsLocalRoute(e.DirectProviderModelId, e.RacePoolId)))
            {
                await transaction.RollbackAsync(cancellationToken).ConfigureAwait(false);
                return false;
            }
            var incomingExposedIds = config.ExposedModels.Select(e => e.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);

            foreach (var ee in existingExposed)
            {
                if (!localBasaltRouteIds.Contains(ee.Id) && !incomingExposedIds.Contains(ee.Id))
                {
                    db.ExposedModels.Remove(ee);
                }
            }

            foreach (var em in config.ExposedModels)
            {
                var row = existingExposed.FirstOrDefault(e => string.Equals(e.Id, em.Id, StringComparison.OrdinalIgnoreCase));
                if (row is null)
                {
                    row = new ExposedModelRow
                    {
                        Id = em.Id,
                        PublicModelId = em.PublicModelId,
                        DisplayName = em.DisplayName,
                        Kind = em.Kind,
                        DirectProviderModelId = em.DirectProviderModelId,
                        RaceConfigJson = em.RaceConfigJson,
                        RacePoolId = em.RacePoolId,
                        Enabled = em.Enabled,
                        SortOrder = em.SortOrder,
                        CreatedAtUtc = DateTime.UtcNow,
                        UpdatedAtUtc = DateTime.UtcNow
                    };
                    db.ExposedModels.Add(row);
                }
                else
                {
                    row.PublicModelId = em.PublicModelId;
                    row.DisplayName = em.DisplayName;
                    row.Kind = em.Kind;
                    row.DirectProviderModelId = em.DirectProviderModelId;
                    row.RaceConfigJson = em.RaceConfigJson;
                    row.RacePoolId = em.RacePoolId;
                    row.Enabled = em.Enabled;
                    row.SortOrder = em.SortOrder;
                    row.UpdatedAtUtc = DateTime.UtcNow;
                }
            }

            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

            var existingSearchProviders = await db.SearchProviders.ToListAsync(cancellationToken).ConfigureAwait(false);
            var incomingSearchProviderIds = config.SearchProviders.Select(p => p.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var existing in existingSearchProviders)
            {
                if (!incomingSearchProviderIds.Contains(existing.Id)) db.SearchProviders.Remove(existing);
            }
            foreach (var p in config.SearchProviders)
            {
                var row = existingSearchProviders.FirstOrDefault(e => string.Equals(e.Id, p.Id, StringComparison.OrdinalIgnoreCase));
                var secretKey = $"secret/search-provider/{p.Id}/apiKey";
                var protectedApiKey = row?.ProtectedApiKey ?? string.Empty;
                if (scope.SyncApiKeys && secretsByKey.TryGetValue(secretKey, out var searchSecret) && searchSecret.Disposition == SyncSecretDisposition.Clear)
                {
                    protectedApiKey = secretProtector!.Protect(ProviderApiKeyConstants.UnconfiguredMarker);
                }
                else if (scope.SyncApiKeys && secretsByKey.TryGetValue(secretKey, out searchSecret) && searchSecret.Disposition == SyncSecretDisposition.Set && !string.IsNullOrWhiteSpace(searchSecret.PlaintextSecret))
                {
                    protectedApiKey = secretProtector!.Protect(searchSecret!.PlaintextSecret!);
                }
                else if (string.IsNullOrWhiteSpace(protectedApiKey))
                {
                    protectedApiKey = secretProtector!.Protect(ProviderApiKeyConstants.UnconfiguredMarker);
                }

                if (row is null)
                {
                    row = new SearchProviderRow { Id = p.Id, CreatedAtUtc = DateTime.UtcNow };
                    db.SearchProviders.Add(row);
                }
                row.Name = p.Name;
                row.Kind = p.Kind;
                row.EndpointUrl = p.EndpointUrl;
                row.ProtectedApiKey = protectedApiKey;
                row.Priority = p.Priority;
                row.Weight = p.Weight;
                row.CostPerSearch = p.CostPerSearch;
                row.DailyLimit = p.DailyLimit;
                row.MonthlyLimit = p.MonthlyLimit;
                row.TotalLimit = p.TotalLimit;
                row.RequestsPerMinute = p.RequestsPerMinute;
                row.CustomJsonConfig = p.CustomJsonConfig;
                row.Enabled = p.Enabled;
                row.SortOrder = p.SortOrder;
                row.UpdatedAtUtc = DateTime.UtcNow;
            }
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }

        if (scope.SyncProjects)
        {
            var existingProjects = await db.InspirationProjects.ToListAsync(cancellationToken).ConfigureAwait(false);
            foreach (var proj in mergedSnapshot.Projects)
            {
                var row = existingProjects.FirstOrDefault(p => string.Equals(p.Id, proj.Id, StringComparison.OrdinalIgnoreCase));
                if (proj.IsDeleted)
                {
                    var localId = row?.Id ?? proj.Id;
                    if (row is not null)
                    {
                        var bindings = await SqliteInspirationProjectRepository.LoadBindingsAsync(db, localId, cancellationToken)
                            .ConfigureAwait(false);
                        db.InspirationProjectBindings.RemoveRange(bindings);
                        db.InspirationProjects.Remove(row);
                    }
                    await ProjectCatalogSynchronizer.ArchiveDeletedSourceAsync(db, localId, DateTime.UtcNow, cancellationToken)
                        .ConfigureAwait(false);
                }
                else if (row is null)
                {
                    row = new InspirationProjectRow
                    {
                        Id = proj.Id,
                        Name = proj.Name,
                        FolderPath = string.Empty,
                        NormalizedFolderPath = $"unbound://{proj.Id}",
                        CreatedAtUtc = proj.CreatedAtUtc,
                        SortOrder = proj.SortOrder
                    };
                    db.InspirationProjects.Add(row);
                }
                else if (row.Name != proj.Name || row.SortOrder != proj.SortOrder)
                {
                    row.Name = proj.Name;
                    row.SortOrder = proj.SortOrder;
                    row.CatalogRevision = checked(row.CatalogRevision + 1);
                }
            }

            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }

        if (scope.SyncInspirations)
        {
            var existingItems = await db.InspirationItems.ToListAsync(cancellationToken).ConfigureAwait(false);
            var existingReviews = await db.InspirationReviews.ToListAsync(cancellationToken).ConfigureAwait(false);
            var existingAttachments = await db.InspirationAttachments.ToListAsync(cancellationToken).ConfigureAwait(false);
            foreach (var item in mergedSnapshot.Inspirations)
            {
                var row = existingItems.FirstOrDefault(i => string.Equals(i.Id, item.Id, StringComparison.OrdinalIgnoreCase));
                if (item.IsDeleted)
                {
                    if (row is not null)
                    {
                        foreach (var attachment in existingAttachments.Where(a => string.Equals(a.ItemId, item.Id, StringComparison.OrdinalIgnoreCase)))
                        {
                            filesToDelete.Add(attachment.RelativePath);
                        }
                        db.InspirationItems.Remove(row);
                    }
                }
                else if (row is null)
                {
                    row = new InspirationItemRow
                    {
                        Id = item.Id,
                        WorkspaceId = item.WorkspaceId ?? string.Empty,
                        Title = item.Title,
                        Body = item.Body,
                        Priority = item.Priority,
                        IsReviewing = item.IsReviewing,
                        Source = item.Source,
                        CreatedAtUtc = item.CreatedAtUtc,
                        UpdatedAtUtc = item.UpdatedAtUtc,
                        ArchivedAtUtc = item.ArchivedAtUtc
                    };
                    db.InspirationItems.Add(row);

                    var rRow = new InspirationReviewRow
                    {
                        ItemId = item.Id,
                        State = item.Review?.State ?? InspirationReviewState.None,
                        Text = item.Review?.Text ?? string.Empty,
                        SuggestedPriority = item.Review?.SuggestedPriority,
                        ModelId = item.Review?.ModelId,
                        ReviewedAtUtc = item.Review?.ReviewedAtUtc,
                        PriorityDecisionMetadataJson = item.Review?.PriorityDecisionMetadataJson
                    };
                    db.InspirationReviews.Add(rRow);
                }
                else
                {
                    row.WorkspaceId = item.WorkspaceId ?? string.Empty;
                    row.Title = item.Title;
                    row.Body = item.Body;
                    row.Priority = item.Priority;
                    row.IsReviewing = item.IsReviewing;
                    row.Source = item.Source;
                    row.UpdatedAtUtc = item.UpdatedAtUtc;
                    row.ArchivedAtUtc = item.ArchivedAtUtc;

                    var rRow = existingReviews.FirstOrDefault(r => string.Equals(r.ItemId, item.Id, StringComparison.OrdinalIgnoreCase));
                    if (rRow is null && item.Review is not null)
                    {
                        db.InspirationReviews.Add(new InspirationReviewRow
                        {
                            ItemId = item.Id,
                            State = item.Review.State,
                            Text = item.Review.Text ?? string.Empty,
                            SuggestedPriority = item.Review.SuggestedPriority,
                            ModelId = item.Review.ModelId,
                            ReviewedAtUtc = item.Review.ReviewedAtUtc,
                            PriorityDecisionMetadataJson = item.Review.PriorityDecisionMetadataJson
                        });
                    }
                    else if (rRow is not null && item.Review is not null)
                    {
                        rRow.State = item.Review.State;
                        rRow.Text = item.Review.Text ?? string.Empty;
                        rRow.SuggestedPriority = item.Review.SuggestedPriority;
                        rRow.ModelId = item.Review.ModelId;
                        rRow.ReviewedAtUtc = item.Review.ReviewedAtUtc;
                        rRow.PriorityDecisionMetadataJson = item.Review.PriorityDecisionMetadataJson;
                    }
                }

                if (!item.IsDeleted)
                {
                    await ApplyAttachmentsAsync(db, item, existingAttachments, mergedSnapshot.AttachmentObjects,
                        dataDirectories, stagedAttachmentFiles.Files, filesToDelete, cancellationToken).ConfigureAwait(false);
                }
            }

            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }

        if (scope.SyncSettings)
        {
            var existingSettings = await db.AppSettings.ToListAsync(cancellationToken).ConfigureAwait(false);
            foreach (var s in mergedSnapshot.Settings)
            {
                if (!SyncScopePolicy.IsAllowedSetting(s.Key)) continue;
                if (s.IsDeleted)
                {
                    var deleted = existingSettings.FirstOrDefault(e => string.Equals(e.Key, s.Key, StringComparison.OrdinalIgnoreCase));
                    if (deleted is not null) db.AppSettings.Remove(deleted);
                    continue;
                }

                var row = existingSettings.FirstOrDefault(e => string.Equals(e.Key, s.Key, StringComparison.OrdinalIgnoreCase));
                var value = s.Value;
                if (string.Equals(s.Key, InspirationPriorityDecisionSettings.SettingKey, StringComparison.Ordinal))
                {
                    value = MergePriorityDecisionSetting(s.Value, row?.Value, secretsByKey, scope.SyncApiKeys, secretProtector);
                }

                if (row is null)
                {
                    row = new AppSettingRow
                    {
                        Key = s.Key,
                        Value = value,
                        UpdatedAtUtc = DateTime.UtcNow
                    };
                    db.AppSettings.Add(row);
                }
                else
                {
                    row.Value = value;
                    row.UpdatedAtUtc = DateTime.UtcNow;
                }
            }

            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }

        if (scope.SyncApiKeys && !scope.SyncSettings)
        {
            var priorityDecisionRow = await db.AppSettings.FindAsync([InspirationPriorityDecisionSettings.SettingKey], cancellationToken).ConfigureAwait(false);
            if (priorityDecisionRow is not null)
            {
                priorityDecisionRow.Value = MergePriorityDecisionSetting(
                    SanitizePriorityDecisionSetting(priorityDecisionRow.Value),
                    priorityDecisionRow.Value,
                    secretsByKey,
                    syncApiKeys: true,
                    secretProtector);
                priorityDecisionRow.UpdatedAtUtc = DateTime.UtcNow;
                await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            }
        }

        // DataRevision and per-unit revisions are advanced by SQLite triggers
        // for the same rows written above. Manually setting this tracked value
        // would overwrite those increments with an EF stale snapshot.
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        var publishedFiles = new List<(string Path, string? Previous)>();
        try
        {
            foreach (var (temporaryPath, finalPath) in stagedAttachmentFiles.Files)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var directory = Path.GetDirectoryName(finalPath)!;
                Directory.CreateDirectory(directory);
                string? previous = null;
                if (File.Exists(finalPath))
                {
                    previous = Path.Combine(directory, $".sync-{Guid.NewGuid():N}.bak");
                    File.Replace(temporaryPath, finalPath, previous);
                }
                else
                {
                    File.Move(temporaryPath, finalPath, overwrite: false);
                }
                publishedFiles.Add((finalPath, previous));
            }
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            try
            {
                await transaction.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
            }
            finally
            {
                for (var index = publishedFiles.Count - 1; index >= 0; index--)
                {
                    var (path, previous) = publishedFiles[index];
                    try
                    {
                        if (previous is null)
                            File.Delete(path);
                        else
                            File.Move(previous, path, overwrite: true);
                    }
                    catch (IOException) { /* Keep any backup that could not be restored. */ }
                    catch (UnauthorizedAccessException) { /* Keep any backup that could not be restored. */ }
                }
            }
            throw;
        }

        // There is no remaining rollback after the database commit.
        foreach (var (_, previous) in publishedFiles)
        {
            if (previous is null) continue;
            try { File.Delete(previous); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }

        if (dataDirectories is not null)
        {
            foreach (var relativePath in filesToDelete)
            {
                try
                {
                var path = SyncAttachmentPathPolicy.Resolve(dataDirectories, relativePath);
                    if (File.Exists(path)) File.Delete(path);
                }
                catch
                {
                    // Rows are committed; stale attachment files can be cleaned later.
                }
            }
        }

        return true;
    }

    private static async Task ApplyAttachmentsAsync(
        GatewayDbContext db,
        PortableInspiration item,
        IReadOnlyList<InspirationAttachmentRow> allExisting,
        IReadOnlyDictionary<string, byte[]> objects,
        IDataDirectoryProvider? dataDirectories,
        ICollection<(string TemporaryPath, string FinalPath)> stagedFiles,
        ISet<string> filesToDelete,
        CancellationToken cancellationToken)
    {
        var existing = allExisting.Where(a => string.Equals(a.ItemId, item.Id, StringComparison.OrdinalIgnoreCase)).ToArray();
        var incomingIds = item.Attachments.Select(static attachment => attachment.Id)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var attachment in existing)
        {
            if (!incomingIds.Contains(attachment.Id))
            {
                db.InspirationAttachments.Remove(attachment);
                filesToDelete.Add(attachment.RelativePath);
            }
        }

        foreach (var portable in item.Attachments)
        {
            if (!objects.TryGetValue(portable.ObjectRefSha256, out var bytes))
            {
                throw new InvalidDataException($"缺少灵感附件数据：{portable.ObjectRefSha256}");
            }
            if (bytes.LongLength != portable.Length ||
                !string.Equals(SyncMergeEngine.ComputeSha256(bytes), portable.ObjectRefSha256, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException($"灵感附件数据校验失败：{portable.Id}");
            }
            SyncDocumentValidator.ValidateAttachmentBytes(portable, bytes);

            var row = existing.FirstOrDefault(a => string.Equals(a.Id, portable.Id, StringComparison.OrdinalIgnoreCase));
            var relativePath = row is not null && await FileMatchesHashAsync(dataDirectories, row.RelativePath, portable.ObjectRefSha256, cancellationToken).ConfigureAwait(false)
                ? row.RelativePath
                : BuildAttachmentRelativePath(item.Id, portable.Id, portable.FileName, portable.MediaType, portable.ObjectRefSha256);
            if (row is null)
            {
                row = new InspirationAttachmentRow { Id = portable.Id, ItemId = item.Id };
                db.InspirationAttachments.Add(row);
            }
            else if (!string.Equals(row.RelativePath, relativePath, StringComparison.OrdinalIgnoreCase))
            {
                filesToDelete.Add(row.RelativePath);
            }

            row.FileName = portable.FileName;
            row.MediaType = portable.MediaType;
            row.Length = portable.Length;
            row.RelativePath = relativePath;
            row.CreatedAtUtc = portable.CreatedAtUtc;

            if (!await FileMatchesHashAsync(dataDirectories, relativePath, portable.ObjectRefSha256, cancellationToken).ConfigureAwait(false))
            {
                if (dataDirectories is null)
                    throw new InvalidOperationException("写入灵感附件需要数据目录服务。");
                var finalPath = SyncAttachmentPathPolicy.Resolve(dataDirectories, relativePath);
                var directory = Path.GetDirectoryName(finalPath)
                    ?? throw new InvalidOperationException("灵感附件目标路径无效。");
                Directory.CreateDirectory(directory);
                var temporaryPath = Path.Combine(directory, $".sync-{Guid.NewGuid():N}.tmp");
                await using var staged = new FileStream(temporaryPath, FileMode.CreateNew, FileAccess.Write,
                    FileShare.None, bufferSize: 4096, useAsync: true);
                // Claim ownership before writing, so cancellation or partial writes are cleaned up.
                stagedFiles.Add((temporaryPath, finalPath));
                await staged.WriteAsync(bytes, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private sealed class AttachmentStaging : IDisposable
    {
        public List<(string TemporaryPath, string FinalPath)> Files { get; } = new();

        public void Dispose()
        {
            foreach (var (temporaryPath, _) in Files)
            {
                // Moved files no longer exist at their staging path. Never remove a final path here.
                try { File.Delete(temporaryPath); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            }
        }
    }

    private static async Task<bool> FileMatchesHashAsync(
        IDataDirectoryProvider? dataDirectories,
        string relativePath,
        string expectedHash,
        CancellationToken cancellationToken)
    {
        if (dataDirectories is null) return false;
        try
        {
            var path = SyncAttachmentPathPolicy.Resolve(dataDirectories, relativePath);
            if (!File.Exists(path)) return false;
            await using var stream = File.OpenRead(path);
            var hash = await SHA256.HashDataAsync(stream, cancellationToken).ConfigureAwait(false);
            return string.Equals(Convert.ToHexStringLower(hash), expectedHash, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    private static string BuildAttachmentRelativePath(string itemId, string attachmentId, string fileName, string mediaType, string hash)
    {
        static string SafeId(string value) => value.All(static ch => char.IsAsciiLetterOrDigit(ch) || ch is '-' or '_')
            ? value
            : throw new InvalidDataException("同步附件标识包含无效路径字符。");

        var extension = mediaType.ToLowerInvariant() switch
        {
            "image/png" => ".png",
            "image/jpeg" => ".jpg",
            "image/webp" => ".webp",
            "image/gif" => ".gif",
            _ => throw new InvalidDataException("同步附件媒体类型不受支持。")
        };
        _ = fileName;
        return $"inspirations/{SafeId(itemId)}/{SafeId(attachmentId)}-{hash[..16]}{extension}";
    }

    private static string MergePriorityDecisionSetting(
        string incomingJson,
        string? existingJson,
        IReadOnlyDictionary<string, PortableSecret> secrets,
        bool syncApiKeys,
        IReversibleSecretProtector secretProtector)
    {
        var incoming = JsonSerializer.Deserialize<InspirationPriorityDecisionSettings>(incomingJson)
            ?? throw new InvalidDataException("同步优先级决策设置无效。");
        InspirationPriorityDecisionSettings? existing = null;
        if (!string.IsNullOrWhiteSpace(existingJson))
        {
            try { existing = JsonSerializer.Deserialize<InspirationPriorityDecisionSettings>(existingJson); }
            catch (JsonException) { }
        }

        var openAiProtected = existing?.OpenAiApiKeyProtected;
        var typeSafeProtected = existing?.TypeSafeApiKeyProtected;
        if (syncApiKeys)
        {
            openAiProtected = ApplySecretDisposition(openAiProtected, secrets, SyncScopePolicy.InspirationPriorityOpenAiSecretKey, secretProtector);
            typeSafeProtected = ApplySecretDisposition(typeSafeProtected, secrets, SyncScopePolicy.InspirationPriorityTypeSafeSecretKey, secretProtector);
        }

        return JsonSerializer.Serialize(incoming with
        {
            OpenAiApiKeyProtected = openAiProtected,
            TypeSafeApiKeyProtected = typeSafeProtected
        });
    }

    private static string SanitizePriorityDecisionSetting(string currentJson)
    {
        try
        {
            var current = JsonSerializer.Deserialize<InspirationPriorityDecisionSettings>(currentJson)
                ?? throw new InvalidDataException("本地优先级决策设置无效。");
            return JsonSerializer.Serialize(current with { OpenAiApiKeyProtected = null, TypeSafeApiKeyProtected = null });
        }
        catch (JsonException exception)
        {
            throw new InvalidDataException("本地优先级决策设置格式无效。", exception);
        }
    }

    private static string? ApplySecretDisposition(
        string? currentProtectedValue,
        IReadOnlyDictionary<string, PortableSecret> secrets,
        string key,
        IReversibleSecretProtector secretProtector)
    {
        if (!secrets.TryGetValue(key, out var secret) || secret.Disposition == SyncSecretDisposition.Omitted)
            return currentProtectedValue;
        if (secret.Disposition == SyncSecretDisposition.Clear) return null;
        return string.IsNullOrWhiteSpace(secret.PlaintextSecret)
            ? currentProtectedValue
            : secretProtector.Protect(secret.PlaintextSecret);
    }
}
