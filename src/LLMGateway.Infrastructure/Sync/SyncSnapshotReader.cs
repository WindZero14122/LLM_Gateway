using LLMGateway.Core.Sync;
using LLMGateway.Core.Inspirations;
using Microsoft.EntityFrameworkCore;

using LLMGateway.Infrastructure.Persistence;
namespace LLMGateway.Infrastructure.Sync;

public sealed record LocalSyncSnapshot(
    long DataRevision,
    PortableConfigurationGraph? ConfigurationGraph,
    IReadOnlyList<PortableProject> Projects,
    IReadOnlyList<PortableInspiration> Inspirations,
    IReadOnlyList<PortableSetting> Settings,
    IReadOnlyList<PortableSecret> Secrets);

public static class SyncSnapshotReader
{
    public static async Task<LocalSyncSnapshot> ReadSnapshotAsync(
        GatewayDbContext db,
        SyncScopeOptions scope,
        IReversibleSecretProtector secretProtector,
        CancellationToken cancellationToken = default)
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

            var membersByPool = members.GroupBy(m => m.PoolId).ToDictionary(g => g.Key, g => g.ToArray());

            var pProviders = providers.Select(p => new PortableProvider(
                p.Id, p.Name, p.BaseUrl, p.Kind, p.Enabled, p.SortOrder, p.TestConcurrency, p.TimeoutSeconds, p.QuotaReferenceJson, p.Protocol)).ToArray();

            var pModels = models.Select(m => new PortableProviderModel(
                m.Id, m.ProviderId, m.UpstreamModelId, m.DisplayName, m.CapabilitiesJson, m.Enabled, m.SortOrder, m.PricingJson, m.PublicModelId, m.ReasoningEffortsJson, m.ReasoningHandlingJson, m.Protocol, m.UseFastMode, m.ContextWindowTokens)).ToArray();

            var pExposed = exposed.Select(e => new PortableExposedModel(
                e.Id, e.PublicModelId, e.DisplayName, e.Kind, e.DirectProviderModelId, e.RaceConfigJson, e.Enabled, e.SortOrder, e.RacePoolId)).ToArray();

            var pPools = pools.Select(p => new PortableRacePool(
                p.Id, p.Name, p.AllowUnknownCapabilities,
                membersByPool.TryGetValue(p.Id, out var pmList)
                    ? pmList.Select(pm => new PortableRacePoolMember(pm.Id, pm.PoolId, pm.ProviderModelId, pm.Priority, pm.IsEnabled, pm.Stage)).ToArray()
                    : Array.Empty<PortableRacePoolMember>(),
                p.FallbackMode, p.EnableInternalReuse, p.CompetitionFirstOutputTimeoutSeconds, p.FallbackFirstOutputTimeoutSeconds)).ToArray();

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

                var pAtts = attachmentsByItem.TryGetValue(item.Id, out var attList)
                    ? attList.Select(a => new PortableInspirationAttachment(a.Id, a.FileName, a.MediaType, a.Length, a.RelativePath, a.CreatedAtUtc)).ToArray()
                    : Array.Empty<PortableInspirationAttachment>();

                inspirations.Add(new PortableInspiration(
                    item.Id, item.WorkspaceId, item.Title, item.Body, item.Priority, item.IsReviewing, item.Source, item.CreatedAtUtc, item.UpdatedAtUtc, item.ArchivedAtUtc, false, pRev, pAtts));
            }
        }

        var settings = new List<PortableSetting>();
        if (scope.SyncSettings)
        {
            var allowed = SyncScopePolicy.AllowedSettingKeys;
            var appSettings = await db.AppSettings.AsNoTracking().Where(s => allowed.Contains(s.Key)).ToListAsync(cancellationToken).ConfigureAwait(false);
            settings.AddRange(appSettings.Select(s => new PortableSetting(s.Key, s.Value)));
        }

        var secrets = new List<PortableSecret>();
        if (scope.SyncApiKeys && secretProtector is not null)
        {
            var providers = await db.Providers.AsNoTracking().ToListAsync(cancellationToken).ConfigureAwait(false);
            foreach (var p in providers)
            {
                if (!string.IsNullOrWhiteSpace(p.ProtectedApiKey) && WindowsDpapiSecretProtector.IsProtectedEnvelope(p.ProtectedApiKey))
                {
                    try
                    {
                        var plain = secretProtector.Unprotect(p.ProtectedApiKey);
                        secrets.Add(new PortableSecret($"secret/provider/{p.Id}/apiKey", SyncSecretDisposition.Set, plain));
                    }
                    catch { }
                }
            }
        }

        return new LocalSyncSnapshot(dataRevision, configGraph, projects, inspirations, settings, secrets);
    }
}
