namespace LLMGateway.Core;

public enum RaceCandidateRejectionReason
{
    MemberDisabled = 0,
    ProviderModelNotFound = 1,
    ProviderModelDisabled = 2,
    UnsupportedCapability = 3,
    UnknownCapability = 4
}

public sealed record RaceCandidate
{
    public RaceModelMember Member { get; }

    public ProviderModel ProviderModel { get; }

    public string ProviderModelId => ProviderModel.Id;

    public int Priority => Member.Priority;

    public string UpstreamModelId => Member.ResolveModelId(ProviderModel);

    public RaceCandidate(RaceModelMember member, ProviderModel providerModel)
    {
        Member = member ?? throw new ArgumentNullException(nameof(member));
        ProviderModel = providerModel ?? throw new ArgumentNullException(nameof(providerModel));
    }
}

public sealed record RaceCandidateRejection
{
    public RaceModelMember Member { get; }

    public RaceCandidateRejectionReason Reason { get; }

    public IReadOnlyList<Capability> UnsupportedCapabilities { get; }

    public IReadOnlyList<Capability> UnknownCapabilities { get; }

    public string Message { get; }

    public RaceCandidateRejection(
        RaceModelMember member,
        RaceCandidateRejectionReason reason,
        string message,
        IEnumerable<Capability>? unsupportedCapabilities = null,
        IEnumerable<Capability>? unknownCapabilities = null)
    {
        Member = member ?? throw new ArgumentNullException(nameof(member));
        Reason = reason;
        Message = DomainGuard.Required(message, nameof(message));
        UnsupportedCapabilities = Array.AsReadOnly((unsupportedCapabilities ?? Array.Empty<Capability>()).Distinct().ToArray());
        UnknownCapabilities = Array.AsReadOnly((unknownCapabilities ?? Array.Empty<Capability>()).Distinct().ToArray());
    }
}

public sealed record RaceCandidateSelectionResult
{
    public IReadOnlyList<RaceCandidate> Candidates { get; }

    public IReadOnlyList<RaceCandidateRejection> Rejected { get; }

    public bool HasCandidates => Candidates.Count > 0;

    public bool IsSuccessful => HasCandidates;

    public RaceCandidateSelectionResult(
        IEnumerable<RaceCandidate> candidates,
        IEnumerable<RaceCandidateRejection>? rejected = null)
    {
        ArgumentNullException.ThrowIfNull(candidates);
        Candidates = Array.AsReadOnly(candidates.ToArray());
        Rejected = Array.AsReadOnly((rejected ?? Array.Empty<RaceCandidateRejection>()).ToArray());
    }
}

public sealed record RaceCandidateSelectionRequest
{
    public RaceModelConfig Configuration { get; }

    public CapabilityRequirements Requirements { get; }

    public IReadOnlyList<ProviderModel> ProviderModels { get; }

    public bool? AllowUnknownCapabilities { get; }

    public RaceCandidateSelectionRequest(
        RaceModelConfig configuration,
        CapabilityRequirements? requirements,
        IEnumerable<ProviderModel> providerModels,
        bool? allowUnknownCapabilities = null)
    {
        Configuration = configuration ?? throw new ArgumentNullException(nameof(configuration));
        Requirements = requirements ?? new CapabilityRequirements();
        ArgumentNullException.ThrowIfNull(providerModels);
        var models = providerModels.ToArray();
        if (models.Any(static model => model is null))
        {
            throw new ArgumentException("Provider models cannot contain null values.", nameof(providerModels));
        }

        ProviderModels = Array.AsReadOnly(models);
        AllowUnknownCapabilities = allowUnknownCapabilities;
    }
}

/// <summary>
/// Filters the explicitly configured race members. It never invents a member
/// and preserves RaceModelConfig's priority order.
/// </summary>
public sealed class RaceCandidateSelector
{
    public RaceCandidateSelectionResult Select(RaceCandidateSelectionRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        return Select(
            request.Configuration,
            request.Requirements,
            request.ProviderModels,
            request.AllowUnknownCapabilities);
    }

    public RaceCandidateSelectionResult Select(
        RaceModelConfig configuration,
        CapabilityRequirements? requirements,
        IEnumerable<ProviderModel> providerModels,
        bool? allowUnknownCapabilities = null)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentNullException.ThrowIfNull(providerModels);
        requirements ??= new CapabilityRequirements();

        var models = providerModels
            .Where(static model => model is not null)
            .GroupBy(static model => model.Id, StringComparer.Ordinal)
            .ToDictionary(static group => group.Key, static group => group.First(), StringComparer.Ordinal);
        var allowUnknown = allowUnknownCapabilities ?? configuration.AllowUnknownCapabilities;
        var accepted = new List<RaceCandidate>();
        var rejected = new List<RaceCandidateRejection>();

        foreach (var member in configuration.Members)
        {
            if (!member.IsEnabled)
            {
                rejected.Add(new RaceCandidateRejection(
                    member,
                    RaceCandidateRejectionReason.MemberDisabled,
                    $"Race member '{member.ProviderModelId}' is disabled."));
                continue;
            }

            if (!models.TryGetValue(member.ProviderModelId, out var model))
            {
                rejected.Add(new RaceCandidateRejection(
                    member,
                    RaceCandidateRejectionReason.ProviderModelNotFound,
                    $"Provider model '{member.ProviderModelId}' was not found."));
                continue;
            }

            if (!model.IsEnabled)
            {
                rejected.Add(new RaceCandidateRejection(
                    member,
                    RaceCandidateRejectionReason.ProviderModelDisabled,
                    $"Provider model '{member.ProviderModelId}' is disabled."));
                continue;
            }

            if (CompatibleModelProtocolPolicy.IsDedicated(model.ProtocolOverride))
            {
                rejected.Add(new RaceCandidateRejection(member, RaceCandidateRejectionReason.UnsupportedCapability,
                    $"Provider model '{member.ProviderModelId}' requires a dedicated endpoint."));
                continue;
            }

            var match = CapabilityMatchResult.Evaluate(model.Capabilities, requirements, allowUnknown);
            if (!match.IsMatch)
            {
                var reason = match.Unsupported.Count > 0
                    ? RaceCandidateRejectionReason.UnsupportedCapability
                    : RaceCandidateRejectionReason.UnknownCapability;
                var detail = match.Unsupported.Count > 0
                    ? $"unsupported: {string.Join(", ", match.Unsupported)}"
                    : $"unknown: {string.Join(", ", match.Unknown)}";
                rejected.Add(new RaceCandidateRejection(
                    member,
                    reason,
                    $"Provider model '{member.ProviderModelId}' does not satisfy required capabilities ({detail}).",
                    match.Unsupported,
                    match.Unknown));
                continue;
            }

            accepted.Add(new RaceCandidate(member, model));
        }

        return new RaceCandidateSelectionResult(accepted, rejected);
    }

    public RaceCandidateSelectionResult Select(
        RaceModelConfig configuration,
        CapabilityRequirements? requirements,
        IProviderModelRegistry providerModels,
        bool? allowUnknownCapabilities = null)
    {
        ArgumentNullException.ThrowIfNull(providerModels);
        return Select(configuration, requirements, providerModels.GetAll(), allowUnknownCapabilities);
    }

    public RaceCandidateSelectionResult Select(
        RaceModelConfig configuration,
        CapabilityRequirements? requirements,
        IReadOnlyDictionary<string, ProviderModel> providerModels,
        bool? allowUnknownCapabilities = null)
    {
        ArgumentNullException.ThrowIfNull(providerModels);
        return Select(configuration, requirements, providerModels.Values, allowUnknownCapabilities);
    }
}
