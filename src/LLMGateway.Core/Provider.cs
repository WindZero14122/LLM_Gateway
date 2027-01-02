namespace LLMGateway.Core;

/// <summary>A configured upstream provider. Credentials are intentionally not kept here.</summary>
public sealed record Provider
{
    public string Id { get; }

    public string ProviderId => Id;

    public string Name { get; }

    public string DisplayName => Name;

    /// <summary>Implementation family used to execute requests for this provider.</summary>
    public ProviderKind Kind { get; }

    /// <summary>Absolute endpoint used by API-key providers; OAuth-backed providers may leave it empty.</summary>
    public string BaseUrl { get; }

    public string Endpoint => BaseUrl;

    public bool IsEnabled { get; }

    /// <summary>Maximum concurrent requests allowed against this provider (default 20).</summary>
    public int TestConcurrency { get; }

    /// <summary>Per-request timeout in seconds (default 30). Null means no explicit timeout.</summary>
    public int? TimeoutSeconds { get; }

    /// <summary>Protocol used by the configured upstream endpoint.</summary>
    public UpstreamProtocol Protocol { get; }

    /// <summary>Provider-scoped outbound network configuration.</summary>
    public ProviderNetworkOptions NetworkOptions { get; init; } = ProviderNetworkOptions.Direct;

    public Provider(string id, string name, string baseUrl, bool isEnabled = true, int testConcurrency = 20, int? timeoutSeconds = 30, UpstreamProtocol? protocol = null)
        : this(id, name, baseUrl, ProviderKind.OpenAiCompatibleApiKey, isEnabled, testConcurrency, timeoutSeconds, protocol)
    {
    }

    public Provider(string id, string name, string baseUrl, ProviderKind kind, bool isEnabled = true, int testConcurrency = 20, int? timeoutSeconds = 30, UpstreamProtocol? protocol = null)
    {
        Id = DomainGuard.Required(id, nameof(id));
        Name = DomainGuard.Required(name, nameof(name));
        Kind = Enum.IsDefined(kind) ? kind : throw new ArgumentOutOfRangeException(nameof(kind));
        if (string.IsNullOrWhiteSpace(baseUrl) && kind is ProviderKind.CodexOAuth or ProviderKind.AntigravityOAuth or ProviderKind.WorkBuddyOAuth or ProviderKind.AcpAgent)
        {
            BaseUrl = string.Empty;
        }
        else
        {
            BaseUrl = DomainGuard.OptionalUri(baseUrl, nameof(baseUrl))?.ToString()
                ?? throw new ArgumentException("A provider endpoint is required.", nameof(baseUrl));
        }
        IsEnabled = isEnabled;
        TestConcurrency = testConcurrency is >= 1 and <= 128 ? testConcurrency : throw new ArgumentOutOfRangeException(nameof(testConcurrency));
        TimeoutSeconds = timeoutSeconds is > 0 ? timeoutSeconds : null;
        Protocol = protocol ?? (kind is ProviderKind.CodexOAuth or ProviderKind.SenseNovaResponsesApiKey
            ? UpstreamProtocol.Responses
            : UpstreamProtocol.ChatCompletions);
    }

    public Provider(string id, string name, Uri baseUrl, bool isEnabled = true, int testConcurrency = 20, int? timeoutSeconds = 30, UpstreamProtocol? protocol = null)
        : this(id, name, (baseUrl ?? throw new ArgumentNullException(nameof(baseUrl))).ToString(), ProviderKind.OpenAiCompatibleApiKey, isEnabled, testConcurrency, timeoutSeconds, protocol)
    {
    }

    public Provider(string id, string name, Uri baseUrl, ProviderKind kind, bool isEnabled = true, int testConcurrency = 20, int? timeoutSeconds = 30, UpstreamProtocol? protocol = null)
        : this(id, name, (baseUrl ?? throw new ArgumentNullException(nameof(baseUrl))).ToString(), kind, isEnabled, testConcurrency, timeoutSeconds, protocol)
    {
    }

    public Uri EndpointUri
        => string.IsNullOrWhiteSpace(BaseUrl)
            ? throw new InvalidOperationException("This OAuth-backed provider does not expose an API-key endpoint.")
            : new Uri(BaseUrl, UriKind.Absolute);
}

/// <summary>Optional per-million-token pricing for a provider model. Null price means unknown.</summary>
public sealed record ProviderModelPricing(
    decimal? InputPerMillionTokens,
    decimal? CachedReadPerMillionTokens,
    decimal? CacheWritePerMillionTokens,
    decimal? OutputPerMillionTokens,
    string? Currency)
{
    public static ProviderModelPricing None { get; } = new(null, null, null, null, null);
}

/// <summary>A concrete model exposed by a provider.</summary>
public sealed record ProviderModel
{
    public string Id { get; }

    public string ProviderModelId => Id;

    public string ProviderId { get; }

    /// <summary>Original owner used for public ID allocation when transport is isolated.</summary>
    public string? CatalogOwnerId { get; init; }

    /// <summary>The model identifier understood by the upstream provider.</summary>
    public string ModelId { get; }

    public string UpstreamModelId => ModelId;

    public string DisplayName { get; }

    public CapabilityProfile Capabilities { get; }

    public CapabilityProfile CapabilityProfile => Capabilities;

    public IReadOnlyDictionary<Capability, CapabilityState> CapabilityStates => Capabilities.States;

    public bool IsEnabled { get; }

    /// <summary>Optional configured price snapshot; null when no price is configured.</summary>
    public ProviderModelPricing? Pricing { get; }

    /// <summary>Optional public identifier exposed to clients when this model is shared directly.</summary>
    public string? PublicModelId { get; }

    /// <summary>Reasoning effort tiers this model declares; null means unspecified.</summary>
    public IReadOnlyList<ReasoningEffort>? ReasoningEfforts { get; }

    /// <summary>How client reasoning parameters are handled for this model.</summary>
    public ReasoningHandlingPolicy ReasoningHandling { get; }

    /// <summary>Default reasoning effort used by <see cref="ReasoningHandlingPolicy.DefaultIfMissing"/> or <see cref="ReasoningHandlingPolicy.ForceOverride"/>.</summary>
    public ReasoningEffort? DefaultReasoningEffort { get; }

    /// <summary>Optional protocol override for this model; null inherits the provider protocol.</summary>
    public UpstreamProtocol? ProtocolOverride { get; }

    /// <summary>Requests the OpenAI fast service tier when this model is sent through Codex OAuth.</summary>
    public bool UseFastMode { get; }

    /// <summary>Context-window size advertised to Codex in tokens; this does not constrain upstream requests.</summary>
    public int ContextWindowTokens { get; }

    /// <summary>Types and modalities this model supports (at least one type).</summary>
    public IReadOnlyList<ModelType> ModelTypes { get; }

    /// <summary>Primary model type used for display, UI grouping, and default routing classification.</summary>
    public ModelType PrimaryModelType { get; }

    /// <summary>Optional model-level default upstream parameters applied only when omitted downstream.</summary>
    public VendorProtocolDefaultParameters? DefaultParameters { get; }

    public ProviderModel(
        string id,
        string providerId,
        string modelId,
        CapabilityProfile? capabilities = null,
        bool isEnabled = true,
        string? displayName = null,
        ProviderModelPricing? pricing = null,
        string? publicModelId = null,
        IReadOnlyList<ReasoningEffort>? reasoningEfforts = null,
        ReasoningHandlingPolicy reasoningHandling = ReasoningHandlingPolicy.Passthrough,
        ReasoningEffort? defaultReasoningEffort = null,
        UpstreamProtocol? protocolOverride = null,
        bool useFastMode = false,
        int? contextWindowTokens = null,
        IEnumerable<ModelType>? modelTypes = null,
        ModelType? primaryModelType = null,
        bool preserveContextWindow = false,
        VendorProtocolDefaultParameters? defaultParameters = null)
    {
        Id = DomainGuard.Required(id, nameof(id));
        ProviderId = DomainGuard.Required(providerId, nameof(providerId));
        ModelId = DomainGuard.Required(modelId, nameof(modelId));
        DisplayName = string.IsNullOrWhiteSpace(displayName) ? ModelId : displayName.Trim();
        Capabilities = capabilities ?? CapabilityProfile.Empty;
        IsEnabled = isEnabled;
        Pricing = pricing;
        PublicModelId = string.IsNullOrWhiteSpace(publicModelId) ? null : publicModelId.Trim();
        ReasoningEfforts = reasoningEfforts is { Count: > 0 } ? Array.AsReadOnly(reasoningEfforts.Distinct().ToArray()) : null;
        ReasoningHandling = reasoningHandling;
        DefaultReasoningEffort = defaultReasoningEffort;
        ProtocolOverride = protocolOverride;
        UseFastMode = useFastMode;
        ContextWindowTokens = preserveContextWindow && contextWindowTokens is > 0 and <= 1_048_576
            ? contextWindowTokens.Value : ModelContextWindowTiers.Normalize(contextWindowTokens);
        var typesList = modelTypes is not null ? modelTypes.Distinct().ToList() : new List<ModelType>();
        if (typesList.Count == 0)
        {
            typesList.Add(ModelType.TextGeneration);
        }
        ModelTypes = typesList.AsReadOnly();
        PrimaryModelType = primaryModelType ?? ModelTypes[0];
        DefaultParameters = defaultParameters;
    }

    public ProviderModel(
        string id,
        string providerId,
        string modelId,
        IEnumerable<Capability> supportedCapabilities,
        bool isEnabled = true,
        string? displayName = null,
        ProviderModelPricing? pricing = null)
        : this(id, providerId, modelId, new CapabilityProfile(supportedCapabilities), isEnabled, displayName, pricing)
    {
    }
}

/// <summary>Lookup surface needed by routing and race candidate selection.</summary>
public interface IProviderModelRegistry
{
    ProviderModel? FindById(string providerModelId);

    IEnumerable<ProviderModel> GetAll();
}

/// <summary>Compatibility name for adapters that expose a provider model catalog.</summary>
public interface IProviderModelCatalog : IProviderModelRegistry
{
}

/// <summary>
/// Resolves an already protected provider credential only when an outbound
/// request needs it. Routing metadata never exposes this concern.
/// </summary>
public interface IProviderCredentialResolver
{
    string GetProviderApiKey(string providerId);

    Task<string> GetProviderApiKeyAsync(string providerId, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(GetProviderApiKey(providerId));
    }
}

