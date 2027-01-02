using LLMGateway.Core;
using Microsoft.EntityFrameworkCore;

namespace LLMGateway.Infrastructure.Persistence;

public sealed class GatewayDbContext(DbContextOptions<GatewayDbContext> options) : DbContext(options)
{
    public DbSet<ProviderRow> Providers => Set<ProviderRow>();
    public DbSet<ProviderCredentialRow> ProviderCredentials => Set<ProviderCredentialRow>();
    public DbSet<ProviderModelRow> ProviderModels => Set<ProviderModelRow>();
    public DbSet<ExposedModelRow> ExposedModels => Set<ExposedModelRow>();
    public DbSet<LocalApiKeyRow> LocalApiKeys => Set<LocalApiKeyRow>();
    public DbSet<LogicalRequestRow> LogicalRequests => Set<LogicalRequestRow>();
    public DbSet<UpstreamAttemptRow> UpstreamAttempts => Set<UpstreamAttemptRow>();
    public DbSet<RacePoolRow> RacePools => Set<RacePoolRow>();
    public DbSet<RacePoolMemberRow> RacePoolMembers => Set<RacePoolMemberRow>();
    public DbSet<AppSettingRow> AppSettings => Set<AppSettingRow>();
    public DbSet<SearchProviderRow> SearchProviders => Set<SearchProviderRow>();
    public DbSet<SearchQuotaUsageRow> SearchQuotas => Set<SearchQuotaUsageRow>();
    public DbSet<SearchRequestRow> SearchRequests => Set<SearchRequestRow>();
    public DbSet<OAuthAccountRow> OAuthAccounts => Set<OAuthAccountRow>();
    public DbSet<OAuthCredentialRow> OAuthCredentials => Set<OAuthCredentialRow>();
    public DbSet<CodexOAuthQuotaSnapshotRow> CodexOAuthQuotaSnapshots => Set<CodexOAuthQuotaSnapshotRow>();
    public DbSet<AntigravityOAuthQuotaSnapshotRow> AntigravityOAuthQuotaSnapshots => Set<AntigravityOAuthQuotaSnapshotRow>();
    public DbSet<InspirationItemRow> InspirationItems => Set<InspirationItemRow>();
    public DbSet<InspirationReviewRow> InspirationReviews => Set<InspirationReviewRow>();
    public DbSet<InspirationAttachmentRow> InspirationAttachments => Set<InspirationAttachmentRow>();
    public DbSet<InspirationProjectRow> InspirationProjects => Set<InspirationProjectRow>();
    public DbSet<ProjectContextProjectRow> ProjectContextProjects => Set<ProjectContextProjectRow>();
    public DbSet<ProjectContextWorkspaceRow> ProjectContextWorkspaces => Set<ProjectContextWorkspaceRow>();
    public DbSet<ProjectContextWorkstreamRow> ProjectContextWorkstreams => Set<ProjectContextWorkstreamRow>();
    public DbSet<ProjectContextSessionRow> ProjectContextSessions => Set<ProjectContextSessionRow>();
    public DbSet<ProjectContextDocumentRow> ProjectContextDocuments => Set<ProjectContextDocumentRow>();
    public DbSet<ProjectContextTextRevisionRow> ProjectContextTextRevisions => Set<ProjectContextTextRevisionRow>();
    public DbSet<ProjectContextCheckpointRow> ProjectContextCheckpoints => Set<ProjectContextCheckpointRow>();
    public DbSet<ProjectContextMemoryItemRow> ProjectContextMemories => Set<ProjectContextMemoryItemRow>();
    public DbSet<ProjectContextProposalRow> ProjectContextProposals => Set<ProjectContextProposalRow>();
    public DbSet<ProjectContextCredentialRow> ProjectContextCredentials => Set<ProjectContextCredentialRow>();
    public DbSet<ProjectContextEventRow> ProjectContextEvents => Set<ProjectContextEventRow>();
    public DbSet<InspirationProjectBindingRow> InspirationProjectBindings => Set<InspirationProjectBindingRow>();
    public DbSet<InspirationProjectContextLinkRow> InspirationProjectContextLinks => Set<InspirationProjectContextLinkRow>();
    public DbSet<SyncDatabaseStateRow> SyncDatabaseStates => Set<SyncDatabaseStateRow>();
    public DbSet<SyncChangeRow> SyncChanges => Set<SyncChangeRow>();
    public DbSet<SyncUnitRow> SyncUnits => Set<SyncUnitRow>();
    public DbSet<SyncSpaceRow> SyncSpaces => Set<SyncSpaceRow>();
    public DbSet<SyncBaselineRow> SyncBaselines => Set<SyncBaselineRow>();
    public DbSet<SyncConflictRow> SyncConflicts => Set<SyncConflictRow>();
    public DbSet<SyncPendingPublicationRow> SyncPendingPublications => Set<SyncPendingPublicationRow>();
    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<ProviderRow>(entity =>
        {
            entity.ToTable("providers");
            entity.HasKey(row => row.Id);
            entity.Property(row => row.Id).HasMaxLength(128);
            entity.Property(row => row.Name).HasMaxLength(256).IsRequired();
            entity.Property(row => row.BaseUrl).HasMaxLength(2048).IsRequired();
            entity.Property(row => row.ProtectedApiKey).HasMaxLength(8192).IsRequired();
            entity.Property(row => row.Kind).HasConversion<string>().HasMaxLength(64).IsRequired();
            entity.Property(row => row.Protocol).HasConversion<string>().HasMaxLength(64);
            // 限额参考配置（v0.9.10）：纯展示功能，网关运行时（GatewayCatalog/路由）永不读取。
            entity.Property(row => row.QuotaReferenceJson).HasMaxLength(8192);
            entity.HasIndex(row => row.SortOrder);
        });

        modelBuilder.Entity<ProviderCredentialRow>(entity =>
        {
            entity.ToTable("provider_credentials");
            entity.HasKey(row => row.Id);
            entity.Property(row => row.Id).HasMaxLength(64);
            entity.Property(row => row.ProviderId).HasMaxLength(128).IsRequired();
            entity.Property(row => row.Alias).HasMaxLength(128).IsRequired();
            entity.Property(row => row.ProtectedApiKey).HasMaxLength(8192).IsRequired();
            entity.Property(row => row.BaseUrlBinding).HasMaxLength(2048).IsRequired();
            entity.Property(row => row.ProtocolBinding).HasConversion<string>().HasMaxLength(64).IsRequired();
            entity.Property(row => row.LastTestCode).HasMaxLength(96);
            entity.HasIndex(row => new { row.ProviderId, row.SortOrder });
            entity.HasOne<ProviderRow>().WithMany().HasForeignKey(row => row.ProviderId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<InspirationProjectBindingRow>(entity =>
        {
            entity.ToTable("inspiration_project_bindings");
            entity.HasKey(row => row.Id);
            entity.Property(row => row.Id).HasMaxLength(128);
            entity.Property(row => row.ProjectId).HasMaxLength(128).IsRequired();
            entity.Property(row => row.FolderPath).HasMaxLength(4096).IsRequired();
            entity.Property(row => row.NormalizedFolderPath).HasMaxLength(4096).IsRequired();
            entity.Property(row => row.ContextWorkspaceId).HasMaxLength(128);
            entity.HasIndex(row => row.NormalizedFolderPath).IsUnique();
            entity.HasIndex(row => new { row.ProjectId, row.SortOrder });
            entity.HasOne<InspirationProjectRow>().WithMany().HasForeignKey(row => row.ProjectId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<SyncDatabaseStateRow>(entity =>
        {
            entity.ToTable("sync_database_state");
            entity.HasKey(row => row.Id);
        });

        modelBuilder.Entity<SyncChangeRow>(entity =>
        {
            entity.ToTable("sync_changes");
            entity.HasKey(row => row.Sequence);
            entity.Property(row => row.Sequence).ValueGeneratedOnAdd();
            entity.Property(row => row.UnitKind).HasMaxLength(64).IsRequired();
            entity.Property(row => row.UnitKey).HasMaxLength(256).IsRequired();
            entity.Property(row => row.Operation).HasMaxLength(32).IsRequired();
            entity.Property(row => row.Origin).HasMaxLength(32).IsRequired();
            entity.HasIndex(row => row.UnitKey);
        });

        modelBuilder.Entity<SyncUnitRow>(entity =>
        {
            entity.ToTable("sync_units");
            entity.HasKey(row => row.UnitKey);
            entity.Property(row => row.UnitKey).HasMaxLength(256);
            entity.Property(row => row.UnitKind).HasMaxLength(64).IsRequired();
        });

        modelBuilder.Entity<SyncSpaceRow>(entity =>
        {
            entity.ToTable("sync_spaces");
            entity.HasKey(row => row.SpaceId);
            entity.Property(row => row.SpaceId).HasMaxLength(128);
            entity.Property(row => row.DeviceId).HasMaxLength(128).IsRequired();
        });

        modelBuilder.Entity<SyncBaselineRow>(entity =>
        {
            entity.ToTable("sync_baselines");
            entity.HasKey(row => row.Id);
            entity.Property(row => row.Id).HasMaxLength(128);
            entity.Property(row => row.SpaceId).HasMaxLength(128).IsRequired();
            entity.Property(row => row.UnitKey).HasMaxLength(256).IsRequired();
            entity.HasIndex(row => new { row.SpaceId, row.UnitKey }).IsUnique();
        });

        modelBuilder.Entity<SyncConflictRow>(entity =>
        {
            entity.ToTable("sync_conflicts");
            entity.HasKey(row => row.ConflictId);
            entity.Property(row => row.ConflictId).HasMaxLength(128);
            entity.Property(row => row.UnitKind).HasMaxLength(64).IsRequired();
            entity.Property(row => row.UnitKey).HasMaxLength(256).IsRequired();
            entity.Property(row => row.Reason).HasMaxLength(1024).IsRequired();
            entity.Property(row => row.ResolutionApplied).HasDefaultValue(false);
        });

        modelBuilder.Entity<SyncPendingPublicationRow>(entity =>
        {
            entity.ToTable("sync_pending_publications");
            entity.HasKey(row => row.CommitId);
            entity.Property(row => row.CommitId).HasMaxLength(128);
            entity.Property(row => row.SpaceId).HasMaxLength(128).IsRequired();
        });

        modelBuilder.Entity<ProviderModelRow>(entity =>
        {
            entity.ToTable("provider_models");
            entity.HasKey(row => row.Id);
            entity.Property(row => row.Id).HasMaxLength(128);
            entity.Property(row => row.ProviderId).HasMaxLength(128).IsRequired();
            entity.Property(row => row.UpstreamModelId).HasMaxLength(256).IsRequired();
            entity.Property(row => row.DisplayName).HasMaxLength(256).IsRequired();
            entity.Property(row => row.PublicModelId).HasMaxLength(256);
            entity.Property(row => row.CapabilitiesJson).HasMaxLength(8192).IsRequired();
            entity.Property(row => row.PricingJson).HasMaxLength(8192);
            entity.Property(row => row.TestResultsJson).HasMaxLength(16384);
            entity.Property(row => row.ReasoningEffortsJson).HasMaxLength(1024);
            entity.Property(row => row.ReasoningHandlingJson).HasMaxLength(1024);
            entity.Property(row => row.Protocol).HasConversion<string>().HasMaxLength(64);
            entity.Property(row => row.UseFastMode).IsRequired();
            entity.Property(row => row.ContextWindowTokens);
            entity.Property(row => row.ModelTypesJson).HasMaxLength(1024);
            entity.Property(row => row.PrimaryModelType).HasConversion<string>().HasMaxLength(64);
            entity.Property(row => row.CustomConnectionJson).HasMaxLength(32768);
            entity.Property(row => row.DefaultParametersJson).HasMaxLength(4096);
            entity.HasIndex(row => new { row.ProviderId, row.SortOrder });
            entity.HasOne<ProviderRow>().WithMany().HasForeignKey(row => row.ProviderId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<ExposedModelRow>(entity =>
        {
            entity.ToTable("exposed_models");
            entity.HasKey(row => row.Id);
            entity.Property(row => row.Id).HasMaxLength(128);
            entity.Property(row => row.PublicModelId).HasMaxLength(256).IsRequired();
            entity.Property(row => row.DisplayName).HasMaxLength(256).IsRequired();
            entity.Property(row => row.Kind).HasMaxLength(32).IsRequired();
            entity.Property(row => row.RacePoolId).HasMaxLength(128);
            entity.HasIndex(row => row.PublicModelId).IsUnique();
            entity.HasIndex(row => row.SortOrder);
        });

        modelBuilder.Entity<RacePoolRow>(entity =>
        {
            entity.ToTable("race_pools");
            entity.HasKey(row => row.Id);
            entity.Property(row => row.Id).HasMaxLength(128);
            entity.Property(row => row.Name).HasMaxLength(256).IsRequired();
            entity.Property(row => row.FallbackMode).HasConversion<string>().HasMaxLength(32).IsRequired();
            entity.Property(row => row.EnableInternalReuse).IsRequired();
            entity.Property(row => row.CompetitionFirstOutputTimeoutSeconds).IsRequired();
            entity.Property(row => row.FallbackFirstOutputTimeoutSeconds).IsRequired();
        });

        modelBuilder.Entity<RacePoolMemberRow>(entity =>
        {
            entity.ToTable("race_pool_members");
            entity.HasKey(row => row.Id);
            entity.Property(row => row.Id).HasMaxLength(128);
            entity.Property(row => row.PoolId).HasMaxLength(128).IsRequired();
            entity.Property(row => row.ProviderModelId).HasMaxLength(128).IsRequired();
            entity.Property(row => row.Stage).HasConversion<string>().HasMaxLength(32).IsRequired();
            entity.HasIndex(row => row.PoolId);
            entity.HasIndex(row => row.ProviderModelId);
            entity.HasOne<RacePoolRow>().WithMany().HasForeignKey(row => row.PoolId).OnDelete(DeleteBehavior.Cascade);
        });
        modelBuilder.Entity<LocalApiKeyRow>(entity =>
        {
            entity.ToTable("local_api_keys");
            entity.HasKey(row => row.Id);
            entity.Property(row => row.Id).HasMaxLength(128);
            entity.Property(row => row.Name).HasMaxLength(256).IsRequired();
            entity.Property(row => row.KeyHash).HasMaxLength(256).IsRequired();
            entity.Property(row => row.ProtectedRawKey).HasMaxLength(8192);
            entity.HasIndex(row => row.KeyHash).IsUnique();
        });

        modelBuilder.Entity<AppSettingRow>(entity =>
        {
            entity.ToTable("app_settings");
            entity.HasKey(row => row.Key);
            entity.Property(row => row.Key).HasMaxLength(128);
            entity.Property(row => row.Value).HasMaxLength(4096).IsRequired();
            entity.Property(row => row.UpdatedAtUtc).IsRequired();
        });

        modelBuilder.Entity<LogicalRequestRow>(entity =>
        {
            entity.ToTable("logical_requests");
            entity.HasKey(row => row.Id);
            entity.Property(row => row.Id).HasMaxLength(128);
            entity.Property(row => row.PublicModelId).HasMaxLength(256).IsRequired();
            entity.Property(row => row.FinalStatus).HasMaxLength(32).IsRequired();
            entity.HasIndex(row => row.StartedAtUtc);
            entity.HasIndex(row => row.FinishedAtUtc);
            entity.HasIndex(row => row.PublicModelId);
            // 竞争统计/窗口查询：WHERE StartedAtUtc >= ? AND PublicModelId IN (...) 复合走此索引。
            entity.HasIndex(row => new { row.StartedAtUtc, row.PublicModelId });
        });

        modelBuilder.Entity<UpstreamAttemptRow>(entity =>
        {
            entity.ToTable("upstream_attempts");
            entity.HasKey(row => row.Id);
            entity.Property(row => row.Id).HasMaxLength(128);
            entity.Property(row => row.LogicalRequestId).HasMaxLength(128).IsRequired();
            entity.Property(row => row.ProviderId).HasMaxLength(128).IsRequired();
            entity.Property(row => row.ProviderModelId).HasMaxLength(128).IsRequired();
            entity.Property(row => row.UpstreamModelId).HasMaxLength(256).IsRequired();
            entity.Property(row => row.Status).HasMaxLength(32).IsRequired();
            entity.Property(row => row.PoolStage).HasMaxLength(32);
            entity.Property(row => row.FailureReason).HasMaxLength(64);
            entity.Property(row => row.Currency).HasMaxLength(16);
            entity.Property(row => row.CostSource).HasMaxLength(32);
            entity.Property(row => row.OAuthAccountScopeKey).HasMaxLength(64);
            entity.Property(row => row.ProviderCredentialId).HasMaxLength(64);
            entity.Property(row => row.RequestedServiceTier).HasMaxLength(16);
            entity.Property(row => row.ReportedServiceTier).HasMaxLength(16);
            entity.HasIndex(row => row.LogicalRequestId);
            entity.HasIndex(row => row.ProviderId);
            entity.HasIndex(row => row.ProviderModelId);
            entity.HasIndex(row => new { row.ProviderId, row.OAuthAccountScopeKey, row.LogicalRequestId });
            entity.HasOne<LogicalRequestRow>().WithMany().HasForeignKey(row => row.LogicalRequestId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<SearchProviderRow>(entity =>
        {
            entity.ToTable("search_providers");
            entity.HasKey(row => row.Id);
            entity.Property(row => row.Id).HasMaxLength(128);
            entity.Property(row => row.Name).HasMaxLength(256).IsRequired();
            entity.Property(row => row.Kind).HasMaxLength(64).IsRequired();
            entity.Property(row => row.EndpointUrl).HasMaxLength(2048).IsRequired();
            entity.Property(row => row.ProtectedApiKey).HasMaxLength(8192).IsRequired();
            entity.Property(row => row.CustomJsonConfig).HasMaxLength(8192);
            entity.HasIndex(row => row.SortOrder);
            entity.HasIndex(row => row.Priority);
        });

        modelBuilder.Entity<SearchQuotaUsageRow>(entity =>
        {
            entity.ToTable("search_quotas");
            entity.HasKey(row => row.ProviderId);
            entity.Property(row => row.ProviderId).HasMaxLength(128);
            entity.Property(row => row.LastResetDate).HasMaxLength(16).IsRequired();
            entity.HasOne<SearchProviderRow>().WithMany().HasForeignKey(row => row.ProviderId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<SearchRequestRow>(entity =>
        {
            entity.ToTable("search_requests");
            entity.HasKey(row => row.Id);
            entity.Property(row => row.Id).HasMaxLength(128);
            entity.Property(row => row.Channel).HasMaxLength(16).IsRequired();
            entity.Property(row => row.ProviderId).HasMaxLength(128).IsRequired();
            entity.Property(row => row.ProviderName).HasMaxLength(256).IsRequired();
            entity.Property(row => row.Status).HasMaxLength(32).IsRequired();
            entity.HasIndex(row => row.StartedAtUtc);
            entity.HasIndex(row => row.ProviderId);
        });

        modelBuilder.Entity<OAuthAccountRow>(entity =>
        {
            entity.ToTable("oauth_accounts");
            entity.HasKey(row => row.Id);
            entity.Property(row => row.Id).HasMaxLength(128);
            entity.Property(row => row.ProviderId).HasMaxLength(128).IsRequired();
            entity.Property(row => row.Kind).HasMaxLength(64).IsRequired();
            entity.Property(row => row.DisplayName).HasMaxLength(256).IsRequired();
            entity.Property(row => row.Email).HasMaxLength(320);
            entity.Property(row => row.SubjectId).HasMaxLength(512);
            entity.Property(row => row.State).HasMaxLength(64).IsRequired();
            entity.Property(row => row.LastErrorCode).HasMaxLength(128);
            entity.Property(row => row.MetadataJson).HasMaxLength(16384).IsRequired();
            entity.HasIndex(row => new { row.ProviderId, row.Enabled });
            entity.HasIndex(row => new { row.ProviderId, row.SubjectId }).IsUnique().HasFilter("SubjectId IS NOT NULL");
            entity.HasOne<ProviderRow>().WithMany().HasForeignKey(row => row.ProviderId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<OAuthCredentialRow>(entity =>
        {
            entity.ToTable("oauth_credentials");
            entity.HasKey(row => row.AccountId);
            entity.Property(row => row.AccountId).HasMaxLength(128);
            entity.Property(row => row.ProtectedAccessToken).HasMaxLength(16384).IsRequired();
            entity.Property(row => row.ProtectedRefreshToken).HasMaxLength(16384);
            entity.Property(row => row.ProtectedIdToken).HasMaxLength(16384);
            entity.Property(row => row.TokenType).HasMaxLength(64).IsRequired();
            entity.Property(row => row.Scope).HasMaxLength(4096);
            entity.HasOne<OAuthAccountRow>().WithOne().HasForeignKey<OAuthCredentialRow>(row => row.AccountId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<CodexOAuthQuotaSnapshotRow>(entity =>
        {
            entity.ToTable("codex_oauth_quota_snapshots");
            entity.HasKey(row => row.Id);
            entity.Property(row => row.Id).HasMaxLength(128);
            entity.Property(row => row.ProviderId).HasMaxLength(128).IsRequired();
            entity.Property(row => row.AccountId).HasMaxLength(128).IsRequired();
            entity.Property(row => row.AccountScopeKey).HasMaxLength(64);
            entity.Property(row => row.LimitId).HasMaxLength(256);
            entity.Property(row => row.PlanType).HasMaxLength(128);
            entity.Property(row => row.PrimaryUsedPercent).HasColumnType("TEXT");
            entity.Property(row => row.SecondaryUsedPercent).HasColumnType("TEXT");
            entity.Property(row => row.CreditsBalance).HasMaxLength(256);
            entity.HasIndex(row => new { row.ProviderId, row.AccountId, row.AccountScopeKey, row.FetchedAtUtc });
            entity.HasOne<ProviderRow>().WithMany().HasForeignKey(row => row.ProviderId).OnDelete(DeleteBehavior.Cascade);
            entity.HasOne<OAuthAccountRow>().WithMany().HasForeignKey(row => row.AccountId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<AntigravityOAuthQuotaSnapshotRow>(entity =>
        {
            entity.ToTable("antigravity_oauth_quota_snapshots");
            entity.HasKey(row => row.Id);
            entity.Property(row => row.Id).HasMaxLength(128);
            entity.Property(row => row.ProviderId).HasMaxLength(128).IsRequired();
            entity.Property(row => row.AccountId).HasMaxLength(128).IsRequired();
            entity.Property(row => row.AccountScopeKey).HasMaxLength(64).IsRequired();
            entity.Property(row => row.SnapshotJson).HasMaxLength(262144).IsRequired();
            entity.HasIndex(row => new { row.ProviderId, row.AccountId, row.AccountScopeKey, row.FetchedAtUtc });
            entity.HasOne<ProviderRow>().WithMany().HasForeignKey(row => row.ProviderId).OnDelete(DeleteBehavior.Cascade);
            entity.HasOne<OAuthAccountRow>().WithMany().HasForeignKey(row => row.AccountId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<InspirationItemRow>(entity =>
        {
            entity.ToTable("inspiration_items");
            entity.HasKey(row => row.Id);
            entity.Property(row => row.Id).HasMaxLength(128);
            entity.Property(row => row.WorkspaceId).HasMaxLength(128).IsRequired();
            entity.Property(row => row.Title).HasMaxLength(512);
            entity.Property(row => row.Body).IsRequired();
            entity.Property(row => row.Priority).HasConversion<int?>();
            entity.Property(row => row.Source).HasMaxLength(32).IsRequired();
            entity.HasIndex(row => new { row.WorkspaceId, row.ArchivedAtUtc, row.UpdatedAtUtc });
        });

        modelBuilder.Entity<InspirationReviewRow>(entity =>
        {
            entity.ToTable("inspiration_reviews");
            entity.HasKey(row => row.ItemId);
            entity.Property(row => row.ItemId).HasMaxLength(128);
            entity.Property(row => row.State).HasConversion<string>().HasMaxLength(32).IsRequired();
            entity.Property(row => row.Text).IsRequired();
            entity.Property(row => row.SuggestedPriority).HasConversion<int?>();
            entity.Property(row => row.ModelId).HasMaxLength(256);
            entity.Property(row => row.LastError).HasMaxLength(1024);
            entity.Property(row => row.PriorityDecisionMetadataJson).HasMaxLength(4096);
            entity.HasOne<InspirationItemRow>().WithOne().HasForeignKey<InspirationReviewRow>(row => row.ItemId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<InspirationAttachmentRow>(entity =>
        {
            entity.ToTable("inspiration_attachments");
            entity.HasKey(row => row.Id);
            entity.Property(row => row.Id).HasMaxLength(128);
            entity.Property(row => row.ItemId).HasMaxLength(128).IsRequired();
            entity.Property(row => row.RelativePath).HasMaxLength(512).IsRequired();
            entity.Property(row => row.FileName).HasMaxLength(255).IsRequired();
            entity.Property(row => row.MediaType).HasMaxLength(128).IsRequired();
            entity.HasIndex(row => row.ItemId);
            entity.HasOne<InspirationItemRow>().WithMany().HasForeignKey(row => row.ItemId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<InspirationProjectRow>(entity =>
        {
            entity.ToTable("inspiration_projects");
            entity.HasKey(row => row.Id);
            entity.Property(row => row.Id).HasMaxLength(128);
            entity.Property(row => row.Name).HasMaxLength(256).IsRequired();
            entity.Property(row => row.FolderPath).HasMaxLength(4096).IsRequired();
            entity.Property(row => row.NormalizedFolderPath).HasMaxLength(4096).IsRequired();
            entity.Property(row => row.CreatedAtUtc).IsRequired();
            entity.HasIndex(row => row.NormalizedFolderPath).IsUnique();
            entity.HasIndex(row => row.SortOrder);
            entity.Property(row => row.CatalogRevision).HasDefaultValue(1L).IsConcurrencyToken();
        });

        modelBuilder.Entity<ProjectContextProjectRow>(entity =>
        {
            entity.ToTable("project_context_projects");
            entity.HasKey(row => row.Id);
            entity.Property(row => row.Id).HasMaxLength(128);
            entity.Property(row => row.Name).HasMaxLength(256).IsRequired();
            entity.Property(row => row.DefaultWorkstreamId).HasMaxLength(128);
        });

        modelBuilder.Entity<InspirationProjectContextLinkRow>(entity =>
        {
            entity.ToTable("inspiration_project_context_links");
            entity.HasKey(row => row.InspirationProjectId);
            entity.Property(row => row.InspirationProjectId).HasMaxLength(128);
            entity.Property(row => row.ContextProjectId).HasMaxLength(128).IsRequired();
            entity.Property(row => row.ContextWorkspaceId).HasMaxLength(128);
            entity.Property(row => row.CatalogDefaultWorkstreamId).HasMaxLength(128);
            entity.Property(row => row.IsSourceDeleted).IsRequired();
            entity.Property(row => row.CreatedAtUtc).IsRequired();
            entity.Property(row => row.UpdatedAtUtc).IsRequired();
            entity.HasIndex(row => row.ContextProjectId).IsUnique();
            entity.HasIndex(row => row.ContextWorkspaceId);
        });

        modelBuilder.Entity<ProjectContextWorkspaceRow>(entity =>
        {
            entity.ToTable("project_context_workspaces");
            entity.HasKey(row => row.Id);
            entity.Property(row => row.Id).HasMaxLength(128);
            entity.Property(row => row.ProjectId).HasMaxLength(128).IsRequired();
            entity.Property(row => row.MachineId).HasMaxLength(128).IsRequired();
            entity.Property(row => row.RootPath).HasMaxLength(4096).IsRequired();
            entity.Property(row => row.NormalizedRootPath).HasMaxLength(4096).IsRequired();
            entity.Property(row => row.IsCatalogManaged).HasDefaultValue(false);
            entity.HasIndex(row => new { row.ProjectId, row.NormalizedRootPath });
        });

        modelBuilder.Entity<ProjectContextWorkstreamRow>(entity =>
        {
            entity.ToTable("project_context_workstreams");
            entity.HasKey(row => row.Id);
            entity.Property(row => row.Id).HasMaxLength(128);
            entity.Property(row => row.ProjectId).HasMaxLength(128).IsRequired();
            entity.Property(row => row.Title).HasMaxLength(256).IsRequired();
            entity.Property(row => row.Objective).HasMaxLength(4096).IsRequired();
            entity.Property(row => row.Phase).HasMaxLength(64).IsRequired();
            entity.Property(row => row.ScopeJson).IsRequired();
            entity.Property(row => row.AcceptanceCriteriaJson).IsRequired();
            entity.Property(row => row.TargetBranch).HasMaxLength(256);
            entity.Property(row => row.WorkspaceId).HasMaxLength(128);
            entity.Property(row => row.Revision).IsConcurrencyToken();
            entity.HasIndex(row => new { row.ProjectId, row.Status });
        });

        modelBuilder.Entity<ProjectContextSessionRow>(entity =>
        {
            entity.ToTable("project_context_sessions");
            entity.HasKey(row => row.Id);
            entity.Property(row => row.Id).HasMaxLength(128);
            entity.Property(row => row.ProjectId).HasMaxLength(128).IsRequired();
            entity.Property(row => row.WorkspaceId).HasMaxLength(128).IsRequired();
            entity.Property(row => row.WorkstreamId).HasMaxLength(128);
            entity.Property(row => row.CredentialId).HasMaxLength(128).IsRequired();
            entity.Property(row => row.ClientSessionKey).HasMaxLength(256).IsRequired();
            entity.Property(row => row.HarnessName).HasMaxLength(128).IsRequired();
            entity.HasIndex(row => new { row.CredentialId, row.ClientSessionKey });
        });

        modelBuilder.Entity<ProjectContextDocumentRow>(entity =>
        {
            entity.ToTable("project_context_documents");
            entity.HasKey(row => row.Id);
            entity.Property(row => row.Id).HasMaxLength(128);
            entity.Property(row => row.ProjectId).HasMaxLength(128).IsRequired();
            entity.Property(row => row.Title).HasMaxLength(256).IsRequired();
            entity.Property(row => row.RelativePath).HasMaxLength(1024);
            entity.Property(row => row.TextRevisionId).HasMaxLength(128);
            entity.Property(row => row.ApplicablePhasesJson).IsRequired();
            entity.Property(row => row.ApplicableModuleTagsJson).IsRequired();
            entity.Property(row => row.ApplicablePathPrefixesJson).IsRequired();
            entity.HasIndex(row => new { row.ProjectId, row.IsArchived });
        });

        modelBuilder.Entity<ProjectContextTextRevisionRow>(entity =>
        {
            entity.ToTable("project_context_text_revisions");
            entity.HasKey(row => row.Id);
            entity.Property(row => row.Id).HasMaxLength(128);
            entity.Property(row => row.ProjectId).HasMaxLength(128).IsRequired();
            entity.Property(row => row.Content).IsRequired();
            entity.Property(row => row.ContentSha256).HasMaxLength(64).IsRequired();
            entity.HasIndex(row => new { row.ProjectId, row.ContentSha256 });
        });

        modelBuilder.Entity<ProjectContextCheckpointRow>(entity =>
        {
            entity.ToTable("project_context_checkpoints");
            entity.HasKey(row => row.Id);
            entity.Property(row => row.Id).HasMaxLength(128);
            entity.Property(row => row.ProjectId).HasMaxLength(128).IsRequired();
            entity.Property(row => row.WorkstreamId).HasMaxLength(128);
            entity.Property(row => row.SessionId).HasMaxLength(128).IsRequired();
            entity.Property(row => row.IdempotencyKey).HasMaxLength(128).IsRequired();
            entity.Property(row => row.PayloadJson).IsRequired();
            entity.Property(row => row.SupersedesId).HasMaxLength(128);
            entity.HasIndex(row => new { row.ProjectId, row.WorkstreamId, row.CreatedAtUtc });
        });

        modelBuilder.Entity<ProjectContextMemoryItemRow>(entity =>
        {
            entity.ToTable("project_context_memories");
            entity.HasKey(row => row.Id);
            entity.Property(row => row.Id).HasMaxLength(128);
            entity.Property(row => row.ProjectId).HasMaxLength(128).IsRequired();
            entity.Property(row => row.WorkspaceId).HasMaxLength(128);
            entity.Property(row => row.WorkstreamId).HasMaxLength(128);
            entity.Property(row => row.Content).HasMaxLength(65536).IsRequired();
            entity.Property(row => row.EmbeddingJson).HasMaxLength(65536).IsRequired();
            entity.Property(row => row.EmbeddingModelKey).HasMaxLength(512);
            entity.Property(row => row.EmbeddingDimensions).IsRequired();
            entity.Property(row => row.TagsJson).HasMaxLength(8192).IsRequired();
            entity.Property(row => row.IsArchived).IsRequired();
            entity.HasIndex(row => new { row.ProjectId, row.CreatedAtUtc });
            entity.HasIndex(row => new { row.ProjectId, row.WorkspaceId });
            
        });

        modelBuilder.Entity<ProjectContextProposalRow>(entity =>
        {
            entity.ToTable("project_context_proposals");
            entity.HasKey(row => row.Id);
            entity.Property(row => row.Id).HasMaxLength(128);
            entity.Property(row => row.ProjectId).HasMaxLength(128).IsRequired();
            entity.Property(row => row.WorkstreamId).HasMaxLength(128);
            entity.Property(row => row.SessionId).HasMaxLength(128).IsRequired();
            entity.Property(row => row.IdempotencyKey).HasMaxLength(128).IsRequired();
            entity.Property(row => row.TargetId).HasMaxLength(128);
            entity.Property(row => row.ProposedPayloadJson).IsRequired();
            entity.Property(row => row.Justification).HasMaxLength(4096).IsRequired();
            entity.HasIndex(row => new { row.ProjectId, row.Status });
            
        });

        modelBuilder.Entity<ProjectContextCredentialRow>(entity =>
        {
            entity.ToTable("project_context_credentials");
            entity.HasKey(row => row.Id);
            entity.Property(row => row.Id).HasMaxLength(128);
            entity.Property(row => row.ProjectId).HasMaxLength(128).IsRequired();
            entity.Property(row => row.Name).HasMaxLength(256).IsRequired();
            entity.Property(row => row.KeyHash).HasMaxLength(64).IsRequired();
            entity.Property(row => row.ScopesJson).IsRequired();
            entity.HasIndex(row => row.KeyHash).IsUnique();
            entity.HasIndex(row => new { row.ProjectId, row.IsActive });
        });

        modelBuilder.Entity<UnboundMcpCredentialRow>(entity =>
        {
            entity.ToTable("project_context_unbound_credentials");
            entity.HasKey(row => row.Id);
            entity.HasIndex(row => row.KeyHash).IsUnique();
        });

        modelBuilder.Entity<ProjectContextEventRow>(entity =>
        {
            entity.ToTable("project_context_events");
            entity.HasKey(row => row.Cursor);
            entity.Property(row => row.ProjectId).HasMaxLength(128).IsRequired();
            entity.Property(row => row.WorkstreamId).HasMaxLength(128);
            entity.Property(row => row.EventType).HasMaxLength(128).IsRequired();
            entity.Property(row => row.EntityId).HasMaxLength(128).IsRequired();
            entity.Property(row => row.PayloadJson).IsRequired();
            entity.HasIndex(row => new { row.ProjectId, row.Cursor });
        });
    }
}

public sealed class ProviderRow
{
    public string Id { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string BaseUrl { get; set; } = string.Empty;
    public string ProtectedApiKey { get; set; } = string.Empty;
    public string? PrimaryCredentialId { get; set; }
    public ProviderCredentialStrategy CredentialStrategy { get; set; } = ProviderCredentialStrategy.LegacySingle;
    public int CredentialRevision { get; set; }
    public ProviderKind Kind { get; set; } = ProviderKind.OpenAiCompatibleApiKey;
    public UpstreamProtocol? Protocol { get; set; }
    public bool Enabled { get; set; } = true;
    public int TestConcurrency { get; set; } = 20;
    public int? TimeoutSeconds { get; set; } = 30;
    public string? QuotaReferenceJson { get; set; }
    public int SortOrder { get; set; }
    public DateTime CreatedAtUtc { get; set; }
    public DateTime UpdatedAtUtc { get; set; }
}

public sealed class ProviderCredentialRow
{
    public string Id { get; set; } = string.Empty;
    public string ProviderId { get; set; } = string.Empty;
    public string Alias { get; set; } = string.Empty;
    public string ProtectedApiKey { get; set; } = string.Empty;
    public string BaseUrlBinding { get; set; } = string.Empty;
    public UpstreamProtocol ProtocolBinding { get; set; } = UpstreamProtocol.ChatCompletions;
    public bool Enabled { get; set; }
    public int SortOrder { get; set; }
    public DateTime? LastTestedAtUtc { get; set; }
    public bool? LastTestSucceeded { get; set; }
    public string? LastTestCode { get; set; }
}

public sealed class ProviderModelRow
{
    public string Id { get; set; } = string.Empty;
    public string ProviderId { get; set; } = string.Empty;
    public string UpstreamModelId { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
    public string? PublicModelId { get; set; }
    public string CapabilitiesJson { get; set; } = "{}";
    public string? PricingJson { get; set; }
    public string? TestResultsJson { get; set; }
    public string? ReasoningEffortsJson { get; set; }
    public string? ReasoningHandlingJson { get; set; }
    public UpstreamProtocol? Protocol { get; set; }
    public bool UseFastMode { get; set; }
    public int? ContextWindowTokens { get; set; }
    public string? ModelTypesJson { get; set; }
    public ModelType? PrimaryModelType { get; set; }
    public string? CustomConnectionJson { get; set; }
    public string? DefaultParametersJson { get; set; }
    public bool Enabled { get; set; } = true;
    public int SortOrder { get; set; }
    public DateTime CreatedAtUtc { get; set; }
    public DateTime UpdatedAtUtc { get; set; }
}

public sealed class ExposedModelRow
{
    public string Id { get; set; } = string.Empty;
    public string PublicModelId { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
    public string Kind { get; set; } = "Direct";
    public string? DirectProviderModelId { get; set; }
    public string? RaceConfigJson { get; set; }
    public string? RacePoolId { get; set; }
    public bool Enabled { get; set; } = true;
    public int SortOrder { get; set; }
    public DateTime CreatedAtUtc { get; set; }
    public DateTime UpdatedAtUtc { get; set; }
}

/// <summary>A named race pool. Members are stored in race_pool_members; a pool is shared by exposed models.</summary>
public sealed class RacePoolRow
{
    public string Id { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public bool AllowUnknownCapabilities { get; set; }
    public RaceFallbackMode FallbackMode { get; set; } = RaceFallbackMode.Serial;
    public bool EnableInternalReuse { get; set; }
    public int CompetitionFirstOutputTimeoutSeconds { get; set; } = 30;
    public int FallbackFirstOutputTimeoutSeconds { get; set; } = 30;
    public ReasoningEffort? DefaultReasoningEffort { get; set; }
    public DateTime CreatedAtUtc { get; set; }
    public DateTime UpdatedAtUtc { get; set; }
}

public sealed class RacePoolMemberRow
{
    public string Id { get; set; } = string.Empty;
    public string PoolId { get; set; } = string.Empty;
    public string ProviderModelId { get; set; } = string.Empty;
    public int Priority { get; set; }
    public bool IsEnabled { get; set; } = true;
    public RaceMemberStage Stage { get; set; } = RaceMemberStage.Competition;
    public DateTime CreatedAtUtc { get; set; }
    public DateTime UpdatedAtUtc { get; set; }
}

public sealed class LocalApiKeyRow
{
    public string Id { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string KeyHash { get; set; } = string.Empty;
    public string? ProtectedRawKey { get; set; }
    public bool Enabled { get; set; } = true;
    public DateTime CreatedAtUtc { get; set; }
    public DateTime? LastUsedAtUtc { get; set; }
}

/// <summary>A simple key/value application setting (e.g. detailed request body logging).</summary>
public sealed class AppSettingRow
{
    public string Key { get; set; } = string.Empty;
    public string Value { get; set; } = string.Empty;
    public DateTime UpdatedAtUtc { get; set; }
}

/// <summary>One logical gateway request persisted for usage accounting. Never contains prompt or response bodies.</summary>
public sealed class LogicalRequestRow
{
    public string Id { get; set; } = string.Empty;
    public DateTime StartedAtUtc { get; set; }
    public DateTime? FinishedAtUtc { get; set; }
    public string PublicModelId { get; set; } = string.Empty;
    public bool IsStreaming { get; set; }
    public string FinalStatus { get; set; } = "Succeeded";
    public int FinalStatusCode { get; set; }
    public long DurationMilliseconds { get; set; }
    public DateTime CreatedAtUtc { get; set; }
}

/// <summary>One upstream attempt persisted for usage accounting. Metadata only; never contains response bodies.</summary>
public sealed class UpstreamAttemptRow
{
    public string Id { get; set; } = string.Empty;
    public string LogicalRequestId { get; set; } = string.Empty;
    public string ProviderId { get; set; } = string.Empty;
    public string ProviderModelId { get; set; } = string.Empty;
    public string UpstreamModelId { get; set; } = string.Empty;
    public string Status { get; set; } = "Succeeded";
    public string? PoolStage { get; set; }
    public string? FailureReason { get; set; }
    public int AttemptNumber { get; set; }
    public int StatusCode { get; set; }
    public bool IsWinner { get; set; }
    public bool WasCancelled { get; set; }
    public long? InputTokens { get; set; }
    public long? CachedReadTokens { get; set; }
    public long? CacheWriteTokens { get; set; }
    public long? OutputTokens { get; set; }
    public long? ReasoningTokens { get; set; }
    public long? TotalTokens { get; set; }
    public long? TimeToFirstMeaningfulOutputMilliseconds { get; set; }
    public long DurationMilliseconds { get; set; }
    public decimal? InputPricePerMillionTokens { get; set; }
    public decimal? CachedReadPricePerMillionTokens { get; set; }
    public decimal? CacheWritePricePerMillionTokens { get; set; }
    public decimal? OutputPricePerMillionTokens { get; set; }
    public string? Currency { get; set; }
    public decimal? CalculatedCost { get; set; }
    public string? CostSource { get; set; }
    public string? OAuthAccountScopeKey { get; set; }
    public string? ProviderCredentialId { get; set; }
    public string? RequestedServiceTier { get; set; }
    public string? ReportedServiceTier { get; set; }
}

public sealed class SearchRequestRow
{
    public string Id { get; set; } = string.Empty;
    public DateTime StartedAtUtc { get; set; }
    public string Channel { get; set; } = string.Empty;
    public string ProviderId { get; set; } = string.Empty;
    public string ProviderName { get; set; } = string.Empty;
    public string Status { get; set; } = string.Empty;
    public long ElapsedMilliseconds { get; set; }
    public int ResultCount { get; set; }
}

public sealed class SearchProviderRow
{
    public string Id { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string Kind { get; set; } = "Tavily";
    public string EndpointUrl { get; set; } = string.Empty;
    public string ProtectedApiKey { get; set; } = string.Empty;
    public int Priority { get; set; } = 1;
    public int Weight { get; set; } = 1;
    public decimal? CostPerSearch { get; set; }
    public int? DailyLimit { get; set; }
    public int? MonthlyLimit { get; set; }
    public long? TotalLimit { get; set; }
    public int? RequestsPerMinute { get; set; }
    public string? CustomJsonConfig { get; set; }
    public bool Enabled { get; set; } = true;
    public int SortOrder { get; set; }
    public DateTime CreatedAtUtc { get; set; }
    public DateTime UpdatedAtUtc { get; set; }
}

public sealed class SearchQuotaUsageRow
{
    public string ProviderId { get; set; } = string.Empty;
    public int UsedToday { get; set; }
    public int UsedThisMonth { get; set; }
    public long TotalUsed { get; set; }
    public string LastResetDate { get; set; } = string.Empty;
    public int ConsecutiveFailures { get; set; }
    public DateTime? CircuitBreakerUntilUtc { get; set; }
    public DateTime UpdatedAtUtc { get; set; }
}

public sealed class InspirationItemRow
{
    public string Id { get; set; } = string.Empty;
    public string WorkspaceId { get; set; } = "local";
    public string? Title { get; set; }
    public string Body { get; set; } = string.Empty;
    public LLMGateway.Core.Inspirations.InspirationPriority? Priority { get; set; }
    public bool IsReviewing { get; set; }
    public string Source { get; set; } = "user";
    public DateTime CreatedAtUtc { get; set; }
    public DateTime UpdatedAtUtc { get; set; }
    public DateTime? ArchivedAtUtc { get; set; }
}

public sealed class InspirationReviewRow
{
    public string ItemId { get; set; } = string.Empty;
    public LLMGateway.Core.Inspirations.InspirationReviewState State { get; set; }
    public string Text { get; set; } = string.Empty;
    public LLMGateway.Core.Inspirations.InspirationPriority? SuggestedPriority { get; set; }
    public string? ModelId { get; set; }
    public DateTime? ReviewedAtUtc { get; set; }
    public string? LastError { get; set; }
    public string? PriorityDecisionMetadataJson { get; set; }
}

public sealed class InspirationAttachmentRow
{
    public string Id { get; set; } = string.Empty;
    public string ItemId { get; set; } = string.Empty;
    public string RelativePath { get; set; } = string.Empty;
    public string FileName { get; set; } = string.Empty;
    public string MediaType { get; set; } = string.Empty;
    public long Length { get; set; }
    public DateTime CreatedAtUtc { get; set; }
}

public sealed class InspirationProjectRow
{
    public string Id { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string FolderPath { get; set; } = string.Empty;
    public string NormalizedFolderPath { get; set; } = string.Empty;
    public DateTime CreatedAtUtc { get; set; }
    public int SortOrder { get; set; }
    public long CatalogRevision { get; set; } = 1;
}

/// <summary>Sanitized Antigravity OAuth quota observation for one account identity scope.</summary>
public sealed class AntigravityOAuthQuotaSnapshotRow
{
    public string Id { get; set; } = string.Empty;
    public string ProviderId { get; set; } = string.Empty;
    public string AccountId { get; set; } = string.Empty;
    public string AccountScopeKey { get; set; } = string.Empty;
    public DateTime FetchedAtUtc { get; set; }
    public string SnapshotJson { get; set; } = string.Empty;
}

public sealed class InspirationProjectBindingRow
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string ProjectId { get; set; } = string.Empty;
    public string FolderPath { get; set; } = string.Empty;
    public string NormalizedFolderPath { get; set; } = string.Empty;
    public int SortOrder { get; set; }
    public DateTime BoundAtUtc { get; set; }

    // Only a workspace created or inherited by this binding is managed by the catalog.
    public string? ContextWorkspaceId { get; set; }
}

public sealed class SyncDatabaseStateRow
{
    public int Id { get; set; } = 1;
    public long DataRevision { get; set; } = 1;
    public DateTime UpdatedAtUtc { get; set; } = DateTime.UtcNow;
}

public sealed class SyncChangeRow
{
    public long Sequence { get; set; }
    public string UnitKind { get; set; } = string.Empty;
    public string UnitKey { get; set; } = string.Empty;
    public string Operation { get; set; } = string.Empty;
    public string Origin { get; set; } = string.Empty;
    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
}

public sealed class SyncUnitRow
{
    public string UnitKey { get; set; } = string.Empty;
    public string UnitKind { get; set; } = string.Empty;
    public long Revision { get; set; }
    public bool IsDeleted { get; set; }
    public DateTime UpdatedAtUtc { get; set; } = DateTime.UtcNow;
}

public sealed class SyncSpaceRow
{
    public string SpaceId { get; set; } = string.Empty;
    public string DeviceId { get; set; } = string.Empty;
    public string? LastAppliedCommitId { get; set; }
    public string ScopeOptionsJson { get; set; } = "{}";
    public bool IsInitialized { get; set; }
    public DateTime UpdatedAtUtc { get; set; } = DateTime.UtcNow;
}

public sealed class SyncBaselineRow
{
    public string Id { get; set; } = string.Empty;
    public string SpaceId { get; set; } = string.Empty;
    public string UnitKey { get; set; } = string.Empty;
    public string BaselineHash { get; set; } = string.Empty;
    public DateTime UpdatedAtUtc { get; set; } = DateTime.UtcNow;
}

public sealed class SyncConflictRow
{
    public string ConflictId { get; set; } = string.Empty;
    public string UnitKind { get; set; } = string.Empty;
    public string UnitKey { get; set; } = string.Empty;
    public string Reason { get; set; } = string.Empty;
    public string? LocalSummary { get; set; }
    public string? RemoteSummary { get; set; }
    public string? BaseRevision { get; set; }
    public string? LocalRevision { get; set; }
    public string? RemoteRevision { get; set; }
    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
    public string? Resolution { get; set; }
    public bool ResolutionApplied { get; set; }
}

public sealed class SyncPendingPublicationRow
{
    public string CommitId { get; set; } = string.Empty;
    public string SpaceId { get; set; } = string.Empty;
    public string? ExpectedRemoteETag { get; set; }
    public string Phase { get; set; } = string.Empty;
    public long SnapshotRevision { get; set; }
    public string PayloadRef { get; set; } = string.Empty;
    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
}
