namespace LLMGateway.Core;

/// <summary>A fixed mapping from one public model id to one provider model.</summary>
public sealed record DirectModelMapping
{
    public string ProviderModelId { get; }

    public string? UpstreamModelId { get; }

    public bool IsEnabled { get; }

    public DirectModelMapping(string providerModelId, bool isEnabled = true, string? upstreamModelId = null)
    {
        ProviderModelId = DomainGuard.Required(providerModelId, nameof(providerModelId));
        UpstreamModelId = string.IsNullOrWhiteSpace(upstreamModelId) ? null : upstreamModelId.Trim();
        IsEnabled = isEnabled;
    }

    public string ResolveModelId(ProviderModel providerModel)
    {
        ArgumentNullException.ThrowIfNull(providerModel);
        return string.IsNullOrWhiteSpace(UpstreamModelId) ? providerModel.ModelId : UpstreamModelId;
    }
}

/// <summary>An ordered candidate in a race model configuration.</summary>
public sealed record RaceModelMember
{
    public string ProviderModelId { get; }

    public int Priority { get; }

    public int Order => Priority;

    public string? Name { get; }

    public bool IsEnabled { get; }

    public RaceModelMember(
        string providerModelId,
        int priority = 0,
        bool isEnabled = true,
        string? name = null)
    {
        ProviderModelId = DomainGuard.Required(providerModelId, nameof(providerModelId));
        Priority = priority;
        Name = string.IsNullOrWhiteSpace(name) ? null : name.Trim();
        IsEnabled = isEnabled;
    }

    public string ResolveModelId(ProviderModel providerModel)
    {
        ArgumentNullException.ThrowIfNull(providerModel);
        return providerModel.ModelId;
    }
}

/// <summary>Ordered race configuration. Members are kept in explicit priority order.</summary>
public sealed record RaceModelConfig
{
    public IReadOnlyList<RaceModelMember> Members { get; }

    public IReadOnlyList<RaceModelMember> Candidates => Members;

    public IReadOnlyList<RaceModelMember> RaceMembers => Members;

    public bool AllowUnknownCapabilities { get; }

    public RaceModelConfig(
        IEnumerable<RaceModelMember> members,
        bool allowUnknownCapabilities = false)
    {
        ArgumentNullException.ThrowIfNull(members);
        var copied = members.ToArray();
        if (copied.Any(static member => member is null))
        {
            throw new ArgumentException("Race members cannot contain null values.", nameof(members));
        }

        Members = Array.AsReadOnly(copied
            .OrderBy(static member => member.Priority)
            .ToArray());
        AllowUnknownCapabilities = allowUnknownCapabilities;
    }

    public RaceModelConfig(params RaceModelMember[] members)
        : this((IEnumerable<RaceModelMember>)members)
    {
    }
}

/// <summary>
/// A public model. Exactly one of DirectMapping and RaceConfig is set according
/// to Kind; routing never silently changes that choice.
/// </summary>
/// to Kind; routing never silently changes that choice.
/// </summary>
public record ExposedModel
{
    public string PublicModelId { get; }

    public string Id => PublicModelId;

    public string ModelId => PublicModelId;

    public string Name { get; }

    public string DisplayName => Name;

    public ExposedModelKind Kind { get; }

    public ExposedModelKind Type => Kind;

    public bool IsEnabled { get; }

    public string? Description { get; }

    public DirectModelMapping? DirectMapping { get; }

    public RaceModelConfig? RaceConfig { get; }

    public bool IsDirect => Kind == ExposedModelKind.Direct;

    public bool IsRace => Kind == ExposedModelKind.Race;

    public ExposedModel(
        string publicModelId,
        string name,
        ExposedModelKind kind,
        DirectModelMapping? directMapping = null,
        RaceModelConfig? raceConfig = null,
        bool isEnabled = true,
        string? description = null)
    {
        PublicModelId = DomainGuard.Required(publicModelId, nameof(publicModelId));
        Name = DomainGuard.Required(name, nameof(name));
        if (kind == ExposedModelKind.Direct && (directMapping is null || raceConfig is not null))
        {
            throw new ArgumentException("A direct exposed model requires only a direct mapping.", nameof(directMapping));
        }

        if (kind == ExposedModelKind.Race && (raceConfig is null || directMapping is not null))
        {
            throw new ArgumentException("A race exposed model requires only a race configuration.", nameof(raceConfig));
        }

        Kind = kind;
        DirectMapping = directMapping;
        RaceConfig = raceConfig;
        IsEnabled = isEnabled;
        Description = string.IsNullOrWhiteSpace(description) ? null : description.Trim();
    }

    public ExposedModel(string publicModelId, string name, DirectModelMapping mapping, bool isEnabled = true, string? description = null)
        : this(publicModelId, name, ExposedModelKind.Direct, mapping, null, isEnabled, description)
    {
    }

    public ExposedModel(string publicModelId, string name, RaceModelConfig config, bool isEnabled = true, string? description = null)
        : this(publicModelId, name, ExposedModelKind.Race, null, config, isEnabled, description)
    {
    }

    public static ExposedModel Direct(
        string publicModelId,
        string name,
        DirectModelMapping mapping,
        bool isEnabled = true,
        string? description = null)
        => new(publicModelId, name, mapping, isEnabled, description);

    public static ExposedModel Race(
        string publicModelId,
        string name,
        RaceModelConfig config,
        bool isEnabled = true,
        string? description = null)
        => new(publicModelId, name, config, isEnabled, description);
}

public sealed record DirectExposedModel : ExposedModel
{
    public DirectModelMapping Mapping => DirectMapping!;

    public DirectExposedModel(
        string publicModelId,
        string name,
        DirectModelMapping mapping,
        bool isEnabled = true,
        string? description = null)
        : base(publicModelId, name, mapping, isEnabled, description)
    {
    }
}

public sealed record RaceExposedModel : ExposedModel
{
    public RaceModelConfig Configuration => RaceConfig!;

    public RaceExposedModel(
        string publicModelId,
        string name,
        RaceModelConfig config,
        bool isEnabled = true,
        string? description = null)
        : base(publicModelId, name, config, isEnabled, description)
    {
    }
}

public interface IExposedModelRegistry
{
    ExposedModel? FindEnabledByPublicModelId(string publicModelId);

    IEnumerable<ExposedModel> GetEnabledModels();

    IEnumerable<ExposedModel> EnabledModels { get; }
}
