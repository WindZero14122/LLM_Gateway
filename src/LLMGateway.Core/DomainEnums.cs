namespace LLMGateway.Core;

/// <summary>How an exposed model resolves work to upstream models.</summary>
public enum ExposedModelKind
{
    Direct = 0,
    Race = 1
}

/// <summary>Capabilities that can be required by a logical request.</summary>
/// <summary>Capabilities that can be required by a logical request.</summary>

/// <summary>Primary task and modality classification for upstream models.</summary>
public enum ModelType
{
    TextGeneration = 0,
    ImageGeneration = 1,
    VideoGeneration = 2,
    SpeechSynthesis = 3,
    SpeechRecognition = 4,
    Embedding = 5,
    Rerank = 6,
    Decision = 7
}

public enum Capability
{
    TextGeneration = 0,
    Streaming = 1,
    Vision = 2,
    ToolCalling = 3,
    StructuredOutput = 4,
    Embeddings = 5,
    Reasoning = 6,
    Video = 7,
    Audio = 8,

    // Friendly aliases used by OpenAI-compatible clients.
    Chat = TextGeneration,
    Tools = ToolCalling,
    FunctionCalling = ToolCalling,
    JsonSchema = StructuredOutput
}

/// <summary>The confidence state for a provider model capability declaration.</summary>
public enum CapabilityState
{
    Unknown = 0,
    Supported = 1,
    Unsupported = 2
}

/// <summary>Whether reasoning is disabled, optional, or required for a request.</summary>
public enum ReasoningPolicy
{
    Optional = 0,
    Disabled = 1,
    Required = 2
}

/// <summary>Lifecycle state of a logical gateway request.</summary>
public enum LogicalRequestStatus
{
    Received = 0,
    Routed = 1,
    InProgress = 2,
    Succeeded = 3,
    Failed = 4,
    Cancelled = 5,
    Rejected = 6
}

/// <summary>Lifecycle state of a single upstream attempt.</summary>
public enum UpstreamAttemptStatus
{
    Pending = 0,
    Started = 1,
    Succeeded = 2,
    Failed = 3,
    TimedOut = 4,
    Cancelled = 5,
    Rejected = 6
}

/// <summary>Result of checking whether an upstream output contains useful content.</summary>
public enum OutputValidity
{
    Empty = 0,
    Meaningful = 1,
    Invalid = 2
}

/// <summary>Wire format accepted by the meaningful-output detector.</summary>
public enum OutputFormat
{
    Auto = 0,
    PlainText = 1,
    Json = 2,
    ServerSentEvents = 3
}

/// <summary>Outcome of resolving a fixed route.</summary>
public enum RoutingDecisionStatus
{
    Resolved = 0,
    Rejected = 1
}

/// <summary>Why a route could not be resolved.</summary>
public enum RoutingFailureReason
{
    None = 0,
    InvalidRequest = 1,
    ModelNotFound = 2,
    ModelDisabled = 3,
    ModelIsNotDirect = 4,
    MappingMissing = 5,
    MappingDisabled = 6,
    NoCapableCandidate = 7
}

/// <summary>Roles supported by a chat-style logical request.</summary>
public enum RequestMessageRole
{
    System = 0,
    Developer = 1,
    User = 2,
    Assistant = 3,
    Tool = 4
}

// Short aliases retain readable call sites for consumers that use the generic
// RequestStatus/AttemptStatus naming while the domain types remain explicit.
public enum RequestStatus
{
    Received = LogicalRequestStatus.Received,
    Routed = LogicalRequestStatus.Routed,
    InProgress = LogicalRequestStatus.InProgress,
    Succeeded = LogicalRequestStatus.Succeeded,
    Failed = LogicalRequestStatus.Failed,
    Cancelled = LogicalRequestStatus.Cancelled,
    Rejected = LogicalRequestStatus.Rejected
}

public enum AttemptStatus
{
    Pending = UpstreamAttemptStatus.Pending,
    Started = UpstreamAttemptStatus.Started,
    Succeeded = UpstreamAttemptStatus.Succeeded,
    Failed = UpstreamAttemptStatus.Failed,
    TimedOut = UpstreamAttemptStatus.TimedOut,
    Cancelled = UpstreamAttemptStatus.Cancelled,
    Rejected = UpstreamAttemptStatus.Rejected
}

/// <summary>Reasoning effort tiers a provider model may declare or accept.</summary>
public enum ReasoningEffort
{
    None = 0,
    Minimal = 1,
    Low = 2,
    Medium = 3,
    High = 4,
    XHigh = 5,
    Max = 6
}

/// <summary>How the gateway treats client reasoning parameters for a provider model.</summary>
public enum ReasoningHandlingPolicy
{
    /// <summary>Forward whatever the client sends (default).</summary>
    Passthrough = 0,

    /// <summary>Add the configured default reasoning parameter only when the client omits it.</summary>
    DefaultIfMissing = 1,

    /// <summary>Always use the gateway-configured reasoning value, ignoring the client.</summary>
    ForceOverride = 2
}

/// <summary>Result status of a single model capability or performance test.</summary>
public enum TestStatus
{
    Untested = 0,
    Passed = 1,
    Failed = 2,
    Inconclusive = 3
}
