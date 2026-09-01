using System.Collections.ObjectModel;

namespace LLMGateway.Core;

/// <summary>A single capability requested by a logical request.</summary>
public sealed record CapabilityRequirement
{
    public Capability Capability { get; }

    public CapabilityRequirement(Capability capability)
    {
        Capability = capability;
    }
}

/// <summary>
/// The capabilities a request needs. An empty set means that no additional
/// capability filtering is requested.
/// </summary>
public sealed record CapabilityRequirements
{
    public IReadOnlyList<CapabilityRequirement> Items { get; }

    public IReadOnlyList<CapabilityRequirement> Required { get; }

    public IReadOnlyList<Capability> Capabilities { get; }

    public IReadOnlyList<Capability> RequiredCapabilities => Capabilities;

    public bool IsEmpty => Items.Count == 0;

    public CapabilityRequirements()
        : this(Array.Empty<CapabilityRequirement>())
    {
    }

    public CapabilityRequirements(params Capability[] capabilities)
        : this(capabilities.Select(static capability => new CapabilityRequirement(capability)))
    {
    }

    public CapabilityRequirements(IEnumerable<Capability> capabilities)
        : this(capabilities.Select(static capability => new CapabilityRequirement(capability)))
    {
    }

    public CapabilityRequirements(IEnumerable<CapabilityRequirement> requirements)
    {
        ArgumentNullException.ThrowIfNull(requirements);
        var items = requirements.ToArray();
        if (items.Any(static item => item is null))
        {
            throw new ArgumentException("Capability requirements cannot contain null values.", nameof(requirements));
        }

        Items = Array.AsReadOnly(items);
        Required = Items;
        Capabilities = Array.AsReadOnly(items.Select(static item => item.Capability).Distinct().ToArray());
    }

    public bool IsSatisfiedBy(CapabilityProfile profile, bool allowUnknownCapabilities = false)
    {
        ArgumentNullException.ThrowIfNull(profile);
        return Items.All(item => profile.IsCompatibleWith(item.Capability, allowUnknownCapabilities));
    }
}

/// <summary>
/// A provider model's declared capability state. Unknown is deliberately kept
/// distinct from supported so that callers can choose whether to allow it.
/// </summary>
public sealed class CapabilityProfile : IEquatable<CapabilityProfile>
{
    private readonly IReadOnlyDictionary<Capability, CapabilityState> _states;

    public static CapabilityProfile Empty { get; } = new CapabilityProfile();

    public IReadOnlyDictionary<Capability, CapabilityState> States => _states;

    public IReadOnlyDictionary<Capability, CapabilityState> CapabilityStates => _states;

    public CapabilityState this[Capability capability] => GetState(capability);

    public CapabilityProfile()
        : this((IReadOnlyDictionary<Capability, CapabilityState>?)null)
    {
    }

    public CapabilityProfile(IEnumerable<Capability> supportedCapabilities)
        : this(supportedCapabilities?.ToDictionary(static capability => capability, static _ => CapabilityState.Supported))
    {
    }

    public CapabilityProfile(IReadOnlyDictionary<Capability, CapabilityState>? states)
    {
        var copy = states is null
            ? new Dictionary<Capability, CapabilityState>()
            : new Dictionary<Capability, CapabilityState>(states);
        _states = new ReadOnlyDictionary<Capability, CapabilityState>(copy);
    }

    public static CapabilityProfile FromSupported(params Capability[] capabilities)
        => new(capabilities);

    public static CapabilityProfile FromStates(IReadOnlyDictionary<Capability, CapabilityState> states)
        => new(states);

    public CapabilityState GetState(Capability capability)
        => _states.TryGetValue(capability, out var state) ? state : CapabilityState.Unknown;

    public CapabilityState GetCapabilityState(Capability capability) => GetState(capability);

    public bool Supports(Capability capability)
        => GetState(capability) == CapabilityState.Supported;

    public bool IsCompatibleWith(Capability capability, bool allowUnknownCapabilities)
    {
        var state = GetState(capability);
        return state == CapabilityState.Supported
            || (state == CapabilityState.Unknown && allowUnknownCapabilities);
    }

    public bool SupportsAll(CapabilityRequirements requirements, bool allowUnknownCapabilities = false)
        => requirements.IsSatisfiedBy(this, allowUnknownCapabilities);

    public bool Equals(CapabilityProfile? other)
        => other is not null && _states.Count == other._states.Count
            && _states.All(pair => other.GetState(pair.Key) == pair.Value);

    public override bool Equals(object? obj) => Equals(obj as CapabilityProfile);

    public override int GetHashCode()
    {
        var hash = new HashCode();
        foreach (var pair in _states.OrderBy(static pair => pair.Key))
        {
            hash.Add(pair.Key);
            hash.Add(pair.Value);
        }
        return hash.ToHashCode();
    }

    /// <summary>Returns a copy with a single capability state replaced.</summary>
    public CapabilityProfile With(Capability capability, CapabilityState state)
    {
        var copy = new Dictionary<Capability, CapabilityState>(_states) { [capability] = state };
        return new CapabilityProfile(copy);
    }
}

/// <summary>The result of evaluating required capabilities against a model.</summary>
public sealed record CapabilityMatchResult
{
    public bool IsMatch { get; }

    public IReadOnlyList<Capability> Unsupported { get; }

    public IReadOnlyList<Capability> Unknown { get; }

    public CapabilityMatchResult(bool isMatch, IEnumerable<Capability>? unsupported = null, IEnumerable<Capability>? unknown = null)
    {
        IsMatch = isMatch;
        Unsupported = Array.AsReadOnly((unsupported ?? Array.Empty<Capability>()).Distinct().ToArray());
        Unknown = Array.AsReadOnly((unknown ?? Array.Empty<Capability>()).Distinct().ToArray());
    }

    public static CapabilityMatchResult Evaluate(
        CapabilityProfile profile,
        CapabilityRequirements requirements,
        bool allowUnknownCapabilities = false)
    {
        ArgumentNullException.ThrowIfNull(profile);
        ArgumentNullException.ThrowIfNull(requirements);

        var unsupported = new List<Capability>();
        var unknown = new List<Capability>();
        foreach (var requirement in requirements.Items)
        {
            switch (profile.GetState(requirement.Capability))
            {
                case CapabilityState.Unsupported:
                    unsupported.Add(requirement.Capability);
                    break;
                case CapabilityState.Unknown:
                    unknown.Add(requirement.Capability);
                    break;
            }
        }

        var isMatch = unsupported.Count == 0 && (allowUnknownCapabilities || unknown.Count == 0);
        return new CapabilityMatchResult(isMatch, unsupported, unknown);
    }
}
