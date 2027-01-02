using LLMGateway.Core.Inspirations;

namespace LLMGateway.Core.Sync;

public sealed record PortableProvider(
    string Id,
    string Name,
    string BaseUrl,
    ProviderKind Kind,
    bool Enabled,
    int SortOrder,
    int TestConcurrency,
    int? TimeoutSeconds,
    string? QuotaReferenceJson,
    UpstreamProtocol? Protocol);

public sealed record PortableProviderModel(
    string Id,
    string ProviderId,
    string UpstreamModelId,
    string DisplayName,
    string CapabilitiesJson,
    bool Enabled,
    int SortOrder,
    string? PricingJson,
    string? PublicModelId,
    string? ReasoningEffortsJson,
    string? ReasoningHandlingJson,
    UpstreamProtocol? Protocol,
    bool UseFastMode,
    int? ContextWindowTokens,
    string? ModelTypesJson = null,
    ModelType? PrimaryModelType = null,
    string? DefaultParametersJson = null);

public sealed record PortableExposedModel(
    string Id,
    string PublicModelId,
    string DisplayName,
    string Kind,
    string? DirectProviderModelId,
    string? RaceConfigJson,
    bool Enabled,
    int SortOrder,
    string? RacePoolId);

public sealed record PortableRacePoolMember(
    string Id,
    string PoolId,
    string ProviderModelId,
    int Priority,
    bool IsEnabled,
    RaceMemberStage Stage);

public sealed record PortableRacePool(
    string Id,
    string Name,
    bool AllowUnknownCapabilities,
    IReadOnlyList<PortableRacePoolMember> Members,
    RaceFallbackMode FallbackMode,
    bool EnableInternalReuse,
    int CompetitionFirstOutputTimeoutSeconds,
    int FallbackFirstOutputTimeoutSeconds,
    ReasoningEffort? DefaultReasoningEffort = null);

public sealed record PortableSearchProvider(
    string Id,
    string Name,
    string Kind,
    string EndpointUrl,
    int Priority,
    int Weight,
    decimal? CostPerSearch,
    int? DailyLimit,
    int? MonthlyLimit,
    long? TotalLimit,
    int? RequestsPerMinute,
    string? CustomJsonConfig,
    bool Enabled,
    int SortOrder);

public sealed record PortableConfigurationGraph(
    IReadOnlyList<PortableProvider> Providers,
    IReadOnlyList<PortableProviderModel> ProviderModels,
    IReadOnlyList<PortableExposedModel> ExposedModels,
    IReadOnlyList<PortableRacePool> RacePools,
    IReadOnlyList<PortableSearchProvider> SearchProviders,
    IReadOnlyList<string>? ProviderCardOrder);

public sealed record PortableSetting(
    string Key,
    string Value,
    bool IsDeleted = false);

public sealed record PortableProject(
    string Id,
    string Name,
    int SortOrder,
    DateTime CreatedAtUtc,
    bool IsDeleted = false);

public sealed record PortableInspirationAttachment(
    string Id,
    string FileName,
    string MediaType,
    long Length,
    string ObjectRefSha256,
    DateTime CreatedAtUtc);

public sealed record PortableInspirationReview(
    InspirationReviewState State,
    string? Text,
    InspirationPriority? SuggestedPriority,
    string? ModelId,
    DateTime? ReviewedAtUtc,
    string? PriorityDecisionMetadataJson,
    string? TargetContentHash);

public sealed record PortableInspiration(
    string Id,
    string WorkspaceId,
    string? Title,
    string Body,
    InspirationPriority? Priority,
    bool IsReviewing,
    string Source,
    DateTime CreatedAtUtc,
    DateTime UpdatedAtUtc,
    DateTime? ArchivedAtUtc,
    bool IsDeleted,
    PortableInspirationReview? Review,
    IReadOnlyList<PortableInspirationAttachment> Attachments);

public sealed record PortableSecret(
    string Key,
    SyncSecretDisposition Disposition,
    string? PlaintextSecret);
