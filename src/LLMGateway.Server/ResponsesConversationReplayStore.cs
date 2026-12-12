using System.Buffers;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using LLMGateway.Core;
using LLMGateway.Providers.Protocols;

namespace LLMGateway.Server;

/// <summary>
/// Process-local, bounded Responses conversation history used when an upstream
/// is stateless or a conversation changes upstream. It intentionally stores no
/// provider-encrypted reasoning in portable history; bounded native attachments stay source-route-only.
/// </summary>
public sealed class ResponsesConversationReplayStore
{
    private const int DefaultMaxEntries = 512;
    private const long DefaultMaxBytes = 32L * 1024 * 1024;
    private const int DefaultMaxEntryBytes = 8 * 1024 * 1024;
    private const int DefaultMaxChainLength = 64;
    private static readonly TimeSpan DefaultTtl = TimeSpan.FromHours(2);
    private readonly object _gate = new();
    private readonly Dictionary<string, Entry> _entries = new(StringComparer.Ordinal);
    private readonly Queue<string> _insertionOrder = new();
    private readonly int _maxEntries;
    private readonly long _maxBytes;
    private readonly int _maxEntryBytes;
    private readonly int _maxChainLength;
    private readonly TimeSpan _ttl;
    private long _currentBytes;

    public ResponsesConversationReplayStore()
        : this(DefaultMaxEntries, DefaultMaxBytes, DefaultMaxEntryBytes, DefaultMaxChainLength, DefaultTtl, () => DateTimeOffset.UtcNow)
    {
    }

    internal ResponsesConversationReplayStore(
        int maxEntries,
        long maxBytes,
        int maxEntryBytes,
        int maxChainLength,
        TimeSpan ttl,
        Func<DateTimeOffset> utcNow)
    {
        if (maxEntries <= 0 || maxBytes <= 0 || maxEntryBytes <= 0 || maxChainLength <= 0 || ttl <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(maxEntries), "Replay store bounds must be positive.");
        }

        _maxEntries = maxEntries;
        _maxBytes = maxBytes;
        _maxEntryBytes = maxEntryBytes;
        _maxChainLength = maxChainLength;
        _ttl = ttl;
        UtcNow = utcNow ?? throw new ArgumentNullException(nameof(utcNow));
    }

    private Func<DateTimeOffset> UtcNow { get; }

    internal (int EntryCount, long SerializedBytes) GetUsageSnapshot()
    {
        lock (_gate)
        {
            return (_entries.Count, _currentBytes);
        }
    }

    internal bool HasNativeAgentHistory(string rawJson, string partition)
    {
        using var document = ParseRequest(rawJson);
        var previousId = ReadString(document.RootElement, "previous_response_id");
        if (string.IsNullOrEmpty(previousId)) return false;
        try
        {
            return ReadHistory(previousId, CreatePartitionKey(partition))
                .Any(entry => entry.PortabilityBlocker?.ItemType == "agent_message");
        }
        catch (ProtocolAdapterException) { return false; }
    }


    private string? PrepareNativeFullInput(string rawJson, JsonElement root, string routeKey, string partitionKey, bool allowNativeOnlyItems)
    {
        if (!root.TryGetProperty("input", out var input) || input.ValueKind == JsonValueKind.String) return rawJson;
        if (input.ValueKind != JsonValueKind.Array) return null;
        var partitionPrefix = partitionKey + ":";
        JsonObject? filtered = null;
        var inputItems = input.EnumerateArray().ToArray();
        lock (_gate)
        {
            PruneExpired(UtcNow());
            for (var index = inputItems.Length - 1; index >= 0; index--)
            {
                var item = inputItems[index];
                var type = ReadString(item, "type");
                if (ResponsesNativeItemPolicy.IsReplayOnlyDroppable(item)) return null;
                if (allowNativeOnlyItems && ResponsesNativeItemPolicy.IsNativeTool(type))
                {
                    ResponsesNativeItemPolicy.Validate(item, $"input[{index}]");
                    var identities = ResponsesNativeItemPolicy.IdentityHashes(item).ToArray();
                    if (_entries.Values.Any(entry => entry.CacheKey.StartsWith(partitionPrefix, StringComparison.Ordinal) &&
                            entry.NativeItemIdentities.Any(identity => !string.Equals(identity.RouteKey, routeKey, StringComparison.Ordinal) &&
                                identities.Contains(identity.Hash, StringComparer.Ordinal))))
                    {
                        if (!ResponsesNativeItemPolicy.RequiresNativeReplay(item)) return null;
                        throw new ProtocolAdapterException("native_item_source_mismatch",
                            $"The native Responses item '{ResponsesNativeItemPolicy.DescribeType(type)}' at input[{index}] belongs to a different route.", $"input[{index}]");
                    }
                    continue;
                }
                if (IsToolSearchReplayItem(type))
                {
                    filtered ??= JsonNode.Parse(rawJson)!.AsObject();
                    filtered["input"]!.AsArray().RemoveAt(index);
                    continue;
                }
                if (IsDroppableReplayItem(type)) return null;
                if (type != "reasoning") continue;
                if (!HasOpaqueReasoningState(item))
                {
                    // Chat adapters emit summary-only reasoning too. It carries no
                    // native resumption state and must not require source provenance.
                    filtered ??= JsonNode.Parse(rawJson)!.AsObject();
                    filtered["input"]!.AsArray().RemoveAt(index);
                    continue;
                }
                var candidate = JsonNode.Parse(item.GetRawText())!.AsObject();
                var matches = _entries.Values
                    .Where(entry => entry.CacheKey.StartsWith(partitionPrefix, StringComparison.Ordinal))
                    .SelectMany(static entry => entry.NativeReasoning)
                    .Where(attachment => SameNativeReasoning(candidate, attachment.Item))
                    .ToArray();
                if (matches.Length == 0 || matches.Any(attachment => !string.Equals(attachment.RouteKey, routeKey, StringComparison.Ordinal)))
                {
                    if (allowNativeOnlyItems && index + 1 < inputItems.Length &&
                        ReadString(inputItems[index + 1], "type") != "agent_message" &&
                        ResponsesNativeItemPolicy.RequiresNativeReplay(inputItems[index + 1]))
                        throw NativeToolContextUnavailable("native_reasoning_unverified");
                    // Let the established tool-round recovery path validate tool reasoning.
                    if (index + 1 < inputItems.Length && IsToolCallType(ReadString(inputItems[index + 1], "type"))) return null;
                    filtered ??= JsonNode.Parse(rawJson)!.AsObject();
                    filtered["input"]!.AsArray().RemoveAt(index);
                }
            }
        }
        return ResponsesAgentMessagePortability.NormalizeRequest(
            ResponsesInputPortability.NormalizeRequest(filtered?.ToJsonString() ?? rawJson, preserveNativeCompaction: true),
            preserveNativeAgentMessages: allowNativeOnlyItems);
    }

    private static bool SameNativeReasoning(JsonObject candidate, JsonObject stored)
    {
        // Response-only fields (for example status) may be absent in a CLI replay.
        // The opaque payload and item identity, when supplied, must still match.
        if (candidate["encrypted_content"] is JsonValue value && value.TryGetValue<string>(out var encrypted) && !string.IsNullOrEmpty(encrypted))
            return stored["encrypted_content"]?.ToString() == encrypted &&
                (candidate["id"] is null || JsonNode.DeepEquals(candidate["id"], stored["id"]));
        return JsonNode.DeepEquals(candidate, stored);
    }

    private NativeReasoningAttachment? FindNativeReasoning(
        string callId,
        string routeKey,
        string partitionKey)
    {
        var partitionPrefix = partitionKey + ":";
        lock (_gate)
        {
            PruneExpired(UtcNow());
            var seen = new HashSet<NativeReasoningAttachment>(ReferenceEqualityComparer.Instance);
            var matches = new List<NativeReasoningAttachment>();
            foreach (var attachment in _entries.Values
                         .Where(entry => entry.CacheKey.StartsWith(partitionPrefix, StringComparison.Ordinal))
                         .SelectMany(static entry => entry.NativeReasoning))
            {
                if (string.Equals(attachment.RouteKey, routeKey, StringComparison.Ordinal) &&
                    attachment.CallIds.Contains(callId, StringComparer.Ordinal) && seen.Add(attachment))
                {
                    // A folded checkpoint and its still-addressable old response may
                    // both reference the same immutable sidecar instance.
                    matches.Add(attachment);
                }
            }

            return matches.Count == 1 ? matches[0] : null;
        }
    }

    private enum ToolCallSource { Unknown, SelectedRoute, ForeignRoute, Conflict }

    private Dictionary<string, ToolCallSource> ReadToolCallSources(IEnumerable<string> callIds, string routeKey, string partitionKey)
    {
        var result = callIds.Distinct(StringComparer.Ordinal).ToDictionary(id => id, _ => ToolCallSource.Unknown, StringComparer.Ordinal);
        lock (_gate)
        {
            PruneExpired(UtcNow());
            foreach (var call in _entries.Values.Where(entry => entry.CacheKey.StartsWith(partitionKey + ":", StringComparison.Ordinal))
                         .SelectMany(entry => entry.OutputToolCalls))
            {
                if (!result.TryGetValue(call.CallId, out var prior)) continue;
                var source = call.RouteKey == routeKey ? ToolCallSource.SelectedRoute : ToolCallSource.ForeignRoute;
                result[call.CallId] = prior == ToolCallSource.Unknown || prior == source ? source : ToolCallSource.Conflict;
            }
        }
        if (result.Values.Contains(ToolCallSource.Conflict))
            throw NativeToolContextUnavailable("tool_source_conflict", "Conflict");
        return result;
    }

    /// <summary>
    /// Return a request safe for the selected upstream. Chat Completions is
    /// always replayed from the bounded transcript. Responses upstreams may
    /// keep their native state only when the preceding response came from the
    /// same provider-model route; otherwise the prior_response_id is removed
    /// and semantic history is expanded into input.
    /// </summary>
    public string PrepareRequest(
        string rawJson,
        string routeKey,
        bool statelessUpstream,
        string? conversationPartition = null,
        bool preserveNativeCompaction = false,
        bool preserveNativeAgentMessages = false,
        Action<string>? observeCheckpoint = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(rawJson);
        ArgumentException.ThrowIfNullOrWhiteSpace(routeKey);

        var partitionKey = CreatePartitionKey(conversationPartition);
        if (preserveNativeCompaction)
            rawJson = FilterKnownForeignOpaqueState(rawJson, routeKey, partitionKey);
        string? currentCheckpoint = null;
        Action<string>? captureCurrent = observeCheckpoint is null ? null : value => currentCheckpoint = value;
        var portableJson = ResponsesInputPortability.NormalizeRequest(
            ResponsesAgentMessagePortability.NormalizeRequest(rawJson, preserveNativeAgentMessages), preserveNativeCompaction,
            stripOpaqueReasoning: !preserveNativeCompaction, observeCheckpoint: captureCurrent);
        using var document = ParseRequest(portableJson);
        var root = document.RootElement;
        ResponsesConfigurationUpdatePolicy.ValidateInput(root);
        var previousId = ReadString(root, "previous_response_id");
        if (string.IsNullOrWhiteSpace(previousId))
        {
            if (currentCheckpoint is not null) observeCheckpoint?.Invoke(currentCheckpoint);
            var standalone = preserveNativeAgentMessages
                ? portableJson
                : ResponsesConfigurationUpdatePolicy.ProjectToRequestReasoning(portableJson);
            return ResponsesToolRoundDisambiguator.DisambiguateRequestJson(standalone);
        }

        var history = ReadHistory(previousId, partitionKey);
        var sameRoute = string.Equals(history[^1].RouteKey, routeKey, StringComparison.Ordinal);
        if (!statelessUpstream && !history[^1].DisablesNativeContinuation &&
            sameRoute)
        {
            if (preserveNativeAgentMessages)
            {
                return portableJson;
            }

            var configurationHistory = new JsonArray();
            foreach (var item in history.SelectMany(static entry => entry.SemanticItems.GetItems()))
            {
                if (item is JsonObject && item["type"]?.GetValue<string>() == "configuration_update")
                {
                    configurationHistory.Add(item.DeepClone());
                }
            }
            if (root.TryGetProperty("input", out var currentInput) && currentInput.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in currentInput.EnumerateArray())
                {
                    if (ReadString(item, "type") == "configuration_update")
                    {
                        configurationHistory.Add(JsonNode.Parse(item.GetRawText()));
                    }
                }
            }
            return ResponsesConfigurationUpdatePolicy.ProjectToRequestReasoning(portableJson, configurationHistory);
        }

        var expandedInput = new JsonArray();
        AppendCurrentInstructions(root, expandedInput);
        foreach (var entry in history)
        {
            if (entry.PortabilityBlocker is { } blocker) throw blocker.ToException();
            foreach (var item in entry.SemanticItems.GetItems())
            {
                expandedInput.Add(item?.DeepClone() ?? throw PreviousResponseUnavailable());
            }
        }

        AppendConversationInput(root, expandedInput);
        _ = ResponsesInputPortability.NormalizeInput(expandedInput, preserveNativeCompaction && sameRoute, observeCheckpoint: observeCheckpoint);
        if (currentCheckpoint is not null) observeCheckpoint?.Invoke(currentCheckpoint);
        var request = JsonNode.Parse(portableJson)!.AsObject();
        request.Remove("previous_response_id");
        // Current instructions remain a stable prefix, but are never inherited into snapshots.
        request.Remove("instructions");
        request["input"] = expandedInput;
        InsertCurrentAdditionalTools(root, request, 0);
        var prepared = request.ToJsonString();
        var projected = preserveNativeAgentMessages
            ? prepared
            : ResponsesConfigurationUpdatePolicy.ProjectToRequestReasoning(prepared);
        return ResponsesToolRoundDisambiguator.DisambiguateRequestJson(projected);
    }

    internal static bool IsStandaloneTextInput(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object ||
            !root.TryGetProperty("input", out var input) || input.ValueKind != JsonValueKind.String ||
            root.TryGetProperty("previous_response_id", out _))
        {
            return false;
        }

        // These fields contain no history for the replay pipeline to validate or rewrite.
        var propertyNames = new HashSet<string>(StringComparer.Ordinal);
        foreach (var property in root.EnumerateObject())
        {
            if (property.Name is not ("model" or "input" or "stream" or "instructions" or "max_output_tokens" or
                "prompt_cache_key" or "temperature" or "top_p" or "store") || !propertyNames.Add(property.Name))
            {
                return false;
            }
        }
        return true;
    }

    /// <summary>Builds provider-neutral history and adds verified native reasoning only for its source route.</summary>
    public PreparedResponsesContext PreparePortableRequest(
        string rawJson,
        string routeKey,
        string? conversationPartition,
        bool includeNativeToolReasoning)
        => PreparePortableRequest(rawJson, routeKey, conversationPartition, includeNativeToolReasoning, preserveNativeIfSameRoute: false);

    /// <summary>Builds provider-neutral history and adds verified native reasoning only for its source route.</summary>
    public PreparedResponsesContext PreparePortableRequest(
        string rawJson,
        string routeKey,
        string? conversationPartition,
        bool includeNativeToolReasoning,
        bool preserveNativeIfSameRoute,
        bool allowNativeOnlyItems = false,
        Action<string>? observeCheckpoint = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(rawJson);
        ArgumentException.ThrowIfNullOrWhiteSpace(routeKey);

        string? currentCheckpoint = null;
        Action<string>? captureCurrent = observeCheckpoint is null ? null : value => currentCheckpoint = value;
        var normalizedJson = ResponsesInputPortability.NormalizeRequest(
            rawJson,
            preserveNativeCompaction: false,
            stripNativeReasoning: true, observeCheckpoint: captureCurrent);
        using var rawDocument = ParseRequest(rawJson);
        var rawRoot = rawDocument.RootElement;
        ResponsesConfigurationUpdatePolicy.ValidateInput(rawRoot);
        using var document = ParseRequest(normalizedJson);
        var root = document.RootElement;
        var partitionKey = CreatePartitionKey(conversationPartition);
        var previousId = ReadString(root, "previous_response_id");
        var history = previousId is { Length: > 0 }
            ? ReadHistory(previousId, partitionKey)
            : [];
        var hasForeignInputCalls = false;
        // Check output provenance before either native fast path can return.
        if (includeNativeToolReasoning && rawRoot.TryGetProperty("input", out var sourceItems) && sourceItems.ValueKind == JsonValueKind.Array)
            hasForeignInputCalls = ReadToolCallSources(sourceItems.EnumerateArray()
                .Where(item => IsToolCallType(ReadString(item, "type")) || IsToolCallOutputType(ReadString(item, "type")))
                .Select(item => ReadString(item, "call_id")).OfType<string>(), routeKey, partitionKey).Values.Contains(ToolCallSource.ForeignRoute);
        var nativeRouteEligible = preserveNativeIfSameRoute &&
            (history.Count == 0 || string.Equals(history[^1].RouteKey, routeKey, StringComparison.Ordinal));
        var blockers = allowNativeOnlyItems && nativeRouteEligible ? new List<ResponsesReplayBlocker>() : null;
        var nativeAgentMessages = blockers is null ? null : new List<NativeOnlyInputItem>();
        var nativeAgentMessageBlockers = blockers is null
            ? null
            : new HashSet<ResponsesReplayBlocker>(ReferenceEqualityComparer.Instance);
        if (allowNativeOnlyItems && nativeRouteEligible)
        {
            // Check every opaque identity before any branch can fall back to a
            // semantic rebuild. PrepareNativeFullInput may stop early when it
            // encounters reasoning that needs the established recovery path.
            ValidateNativeInput(rawRoot, routeKey, partitionKey);
        }
        var expandedInput = new JsonArray();
        foreach (var entry in history)
        {
            if (entry.PortabilityBlocker is { } blocker)
            {
                if (blockers is null) throw blocker.ToException();
                blockers.Add(blocker);
            }
            foreach (var item in entry.SemanticItems.GetItems())
            {
                expandedInput.Add(item?.DeepClone() ?? throw PreviousResponseUnavailable());
            }
        }

        var sourceInputIndices = rawRoot.TryGetProperty("input", out var rawInput) && rawInput.ValueKind == JsonValueKind.Array
            ? rawInput.EnumerateArray().Select((item, index) => (item, index))
                .Where(value => !string.Equals(ReadString(value.item, "type"), "reasoning", StringComparison.OrdinalIgnoreCase))
                .Select(value => value.index).ToArray()
            : null;
        AppendConversationInput(root, expandedInput, blockers, sourceInputIndices,
            nativeAgentMessages, nativeAgentMessageBlockers);
        _ = ResponsesInputPortability.NormalizeInput(
            expandedInput,
            preserveNativeCompaction: false,
            stripNativeReasoning: true, observeCheckpoint: observeCheckpoint);
        if (currentCheckpoint is not null) observeCheckpoint?.Invoke(currentCheckpoint);
        var portableRequest = JsonNode.Parse(normalizedJson)!.AsObject();
        portableRequest.Remove("previous_response_id");
        portableRequest.Remove("instructions");
        portableRequest["input"] = expandedInput;
        var portableJson = portableRequest.ToJsonString();

        PreparedResponsesContext NativeContext(string upstreamJson, bool preserveNativeContinuation = false)
        {
            var filteredUpstream = allowNativeOnlyItems
                ? FilterKnownForeignOpaqueState(upstreamJson, routeKey, partitionKey)
                : ResponsesConfigurationUpdatePolicy.ProjectToRequestReasoning(upstreamJson, expandedInput);
            if (!preserveNativeContinuation)
            {
                filteredUpstream = ResponsesToolRoundDisambiguator.DisambiguateRequestJson(filteredUpstream);
            }

            return new(portableJson, filteredUpstream)
            {
                PortabilityBlocker = blockers?.FirstOrDefault(),
                AllowNativeOnlyItems = allowNativeOnlyItems,
                NativeAgentMessageCount = nativeAgentMessages?.Count ?? 0,
                PreviousResponseId = previousId,
                NativeItemIdentities = history.SelectMany(entry => entry.NativeItemIdentities)
                    .Concat(ExtractNativeItemIdentities(rawRoot, "input").Select(identity => new NativeItemIdentity(routeKey, identity)))
                    .Distinct().ToArray()
            };
        }

        if (preserveNativeIfSameRoute && !hasForeignInputCalls && history.Count > 0 && !history[^1].DisablesNativeContinuation &&
            string.Equals(history[^1].RouteKey, routeKey, StringComparison.Ordinal))
        {
            var nativeUpstreamJson = ResponsesAgentMessagePortability.NormalizeRequest(
                ResponsesInputPortability.NormalizeRequest(rawJson, preserveNativeCompaction: allowNativeOnlyItems,
                    stripOpaqueReasoning: !includeNativeToolReasoning),
                preserveNativeAgentMessages: allowNativeOnlyItems);
            return NativeContext(nativeUpstreamJson, preserveNativeContinuation: true);
        }
        if (preserveNativeIfSameRoute && !hasForeignInputCalls && history.Count == 0 &&
            PrepareNativeFullInput(rawJson, rawRoot, routeKey, partitionKey, allowNativeOnlyItems) is { } nativeFullInput)
            return NativeContext(includeNativeToolReasoning ? nativeFullInput :
                ResponsesInputPortability.NormalizeRequest(nativeFullInput, preserveNativeCompaction: false, stripOpaqueReasoning: true));

        // A partial semantic transcript must never masquerade as a complete portable request.
        var unhandledNativeBlocker = blockers?.FirstOrDefault(blocker =>
            nativeAgentMessageBlockers?.Contains(blocker) != true);
        if (unhandledNativeBlocker is not null) throw unhandledNativeBlocker.ToException();

        // Instructions are request-scoped. Keep them out of the portable snapshot
        // and add them back only to this request's upstream copy.
        var upstreamRequest = JsonNode.Parse(portableJson)!.AsObject();
        var upstreamInput = upstreamRequest["input"]!.AsArray();
        var currentInstructionItems = ReadCurrentInstructionItems(root);
        InsertInstructionItems(upstreamInput, currentInstructionItems, 0);
        InsertCurrentAdditionalTools(root, upstreamRequest, 0);
        InsertNativeAgentMessages(upstreamInput, nativeAgentMessages,
            upstreamInput.Count - expandedInput.Count);
        var pendingToolCalls = ReadToolCallOutputIds(upstreamInput);
        if (!includeNativeToolReasoning)
        {
            return NativeContext(upstreamRequest.ToJsonString());
        }

        var rawReasoningGroups = ReadReasoningGroups(rawRoot);
        var rawReasoningAnchors = ToFirstReasoningAnchors(rawReasoningGroups);
        // A completed tool round is portable even when its native reasoning is
        // owned by another route. Apply this to both full and delta histories.
        var portableForeignCalls = new HashSet<string>(StringComparer.Ordinal);
        using var expandedDocument = JsonDocument.Parse(upstreamRequest.ToJsonString());
        var expandedCallIds = upstreamInput.OfType<JsonObject>()
            .Where(item => IsToolCallType(item["type"]?.GetValue<string>()))
            .Select(item => item["call_id"]?.GetValue<string>()).OfType<string>();
        var sources = ReadToolCallSources(pendingToolCalls.Concat(rawReasoningAnchors.Keys).Concat(expandedCallIds), routeKey, partitionKey);
        foreach (var callId in sources.Keys)
        {
            if (sources[callId] != ToolCallSource.ForeignRoute) continue;
            if (blockers?.Count > 0)
                throw NativeToolContextUnavailable("foreign_round_native_barrier");
            var expandedRound = InspectSelfContainedToolRound(
                expandedDocument.RootElement, callId, allowSequentialClosedRounds: true);
            if (!expandedRound.IsComplete)
            {
                RecordToolRoundRejection(expandedRound, "ForeignRoute", "foreign_route");
                throw NativeToolContextUnavailable("foreign_round_incomplete", "ForeignRoute");
            }
            foreach (var group in rawReasoningGroups.Where(group => group.CallIds.Contains(callId, StringComparer.Ordinal)))
            {
                foreach (var memberCallId in group.CallIds)
                {
                    var groupedRound = InspectSelfContainedToolRound(
                        expandedDocument.RootElement, memberCallId, allowSequentialClosedRounds: true);
                    if (!groupedRound.IsComplete)
                    {
                        RecordToolRoundRejection(groupedRound, "ForeignRoute", "foreign_route");
                        throw NativeToolContextUnavailable("foreign_group_incomplete", "ForeignRoute");
                    }
                    if (sources.GetValueOrDefault(memberCallId) == ToolCallSource.SelectedRoute)
                        throw NativeToolContextUnavailable("reasoning_group_source_conflict");
                    portableForeignCalls.Add(memberCallId);
                }
            }
            portableForeignCalls.Add(callId);
        }
        if (portableForeignCalls.Count > 0)
            Diagnostics.DiagnosticSession.Current?.Set("replay.portable_foreign_tool_count", portableForeignCalls.Count);
        var restoredAttachments = new HashSet<NativeReasoningAttachment>(ReferenceEqualityComparer.Instance);
        var restoredRawReasoning = new HashSet<JsonObject>(ReferenceEqualityComparer.Instance);
        foreach (var callId in pendingToolCalls)
        {
            if (portableForeignCalls.Contains(callId)) continue;
            var attachment = FindNativeReasoning(callId, routeKey, partitionKey);
            if (attachment is null)
            {
                if (!rawReasoningAnchors.TryGetValue(callId, out var rawReasoning))
                {
                    continue;
                }

                // The client may replay the exact native reasoning item after the
                // bounded sidecar expired or was not captured. Prefer stored
                // provenance; after a process restart only an internally
                // complete first-party tool round may stand in for it, and a
                // different stored route still wins the conflict.
                if (sources[callId] != ToolCallSource.SelectedRoute)
                {
                    var rawRound = InspectSelfContainedToolRound(rawRoot, callId);
                    if (!rawRound.IsComplete)
                    {
                        RecordToolRoundRejection(rawRound, sources[callId].ToString(), "missing");
                        throw NativeToolContextUnavailable("native_reasoning_unverified");
                    }
                }

                if (!restoredRawReasoning.Add(rawReasoning))
                {
                    continue;
                }

                var rawCallIndex = FindToolCallIndex(upstreamInput, callId);
                if (rawCallIndex < 0)
                {
                    throw NativeToolContextUnavailable("tool_call_missing_from_replay");
                }

                upstreamInput.Insert(rawCallIndex, rawReasoning.DeepClone());
                continue;
            }

            if (!restoredAttachments.Add(attachment))
            {
                continue;
            }

            var callIndex = attachment.CallIds
                .Select(id => FindToolCallIndex(upstreamInput, id))
                .Where(index => index >= 0)
                .DefaultIfEmpty(-1)
                .Min();
            if (callIndex < 0)
            {
                throw NativeToolContextUnavailable("tool_call_missing_from_replay");
            }

            upstreamInput.Insert(callIndex, attachment.Item.DeepClone());
        }

        return NativeContext(upstreamRequest.ToJsonString());
    }

    /// <summary>
    /// Capture only complete successful Responses payloads. Oversized,
    /// incomplete, malformed, or non-portable turns are deliberately omitted;
    /// a later continuation then receives an explicit unavailable-history error.
    /// </summary>
    public bool TryStoreCompleted(
        string requestJson,
        string responsePayload,
        bool streaming,
        string routeKey,
        string? conversationPartition = null,
        bool allowNativeOnlyItems = false,
        bool disablesNativeContinuation = false,
        string? providerId = null,
        string? providerCredentialId = null)
    {
        return TryStoreCompletedCore(requestJson, responsePayload, streaming, routeKey, conversationPartition,
            captureNativeReasoning: false, allowNativeOnlyItems: allowNativeOnlyItems,
            disablesNativeContinuation: disablesNativeContinuation, providerId: providerId,
            providerCredentialId: providerCredentialId);
    }

    internal bool TryStoreCompleted(
        string requestJson,
        ResponsesReplaySnapshot snapshot,
        string routeKey,
        string? conversationPartition = null,
        bool allowNativeOnlyItems = false,
        bool disablesNativeContinuation = false,
        string? providerId = null,
        string? providerCredentialId = null)
        => TryStoreCompletedCore(requestJson, responsePayload: null, snapshot.Streaming, routeKey,
            conversationPartition, captureNativeReasoning: false, allowNativeOnlyItems: allowNativeOnlyItems,
            disablesNativeContinuation: disablesNativeContinuation, providerId: providerId,
            providerCredentialId: providerCredentialId, snapshot: snapshot);

    /// <summary>Stores a portable snapshot and a bounded source-route-only tool reasoning sidecar.</summary>
    public bool TryStorePortableCompleted(
        string preparedPortableRequestJson,
        string responsePayload,
        bool streaming,
        string routeKey,
        string? conversationPartition = null,
        bool captureNativeToolReasoning = false,
        bool disablesNativeContinuation = false,
        string? providerId = null,
        string? providerCredentialId = null)
    {
        return TryStoreCompletedCore(
            preparedPortableRequestJson,
            responsePayload,
            streaming,
            routeKey,
            conversationPartition,
            captureNativeToolReasoning,
            disablesNativeContinuation: disablesNativeContinuation,
            providerId: providerId,
            providerCredentialId: providerCredentialId);
    }

    internal bool TryStorePortableCompleted(
        string preparedPortableRequestJson,
        ResponsesReplaySnapshot snapshot,
        string routeKey,
        string? conversationPartition = null,
        bool captureNativeToolReasoning = false,
        bool disablesNativeContinuation = false,
        string? providerId = null,
        string? providerCredentialId = null)
        => TryStoreCompletedCore(preparedPortableRequestJson, responsePayload: null, snapshot.Streaming, routeKey,
            conversationPartition, captureNativeToolReasoning,
            disablesNativeContinuation: disablesNativeContinuation, providerId: providerId,
            providerCredentialId: providerCredentialId, snapshot: snapshot);

    /// <summary>Preserves an explicit portability barrier alongside a native response's bounded snapshot.</summary>
    public bool TryStorePortableCompleted(
        PreparedResponsesContext preparedContext,
        string responsePayload,
        bool streaming,
        string routeKey,
        string? conversationPartition = null,
        bool captureNativeToolReasoning = false,
        Action<string, string?>? onRejected = null,
        bool isSyntheticCheckpoint = false,
        bool disablesNativeContinuation = false,
        string? providerId = null,
        string? providerCredentialId = null)
        => TryStoreCompletedCore(preparedContext.PortableRequestJson, responsePayload, streaming, routeKey,
            conversationPartition, captureNativeToolReasoning, preparedContext.AllowNativeOnlyItems,
            preparedContext.PortabilityBlocker, preparedContext.NativeItemIdentities,
            preparedContext.PreviousResponseId, onRejected, isSyntheticCheckpoint, disablesNativeContinuation,
            providerId, providerCredentialId);

    internal bool TryStorePortableCompleted(
        PreparedResponsesContext preparedContext,
        ResponsesReplaySnapshot snapshot,
        string routeKey,
        string? conversationPartition = null,
        bool captureNativeToolReasoning = false,
        Action<string, string?>? onRejected = null,
        bool isSyntheticCheckpoint = false,
        bool disablesNativeContinuation = false,
        string? providerId = null,
        string? providerCredentialId = null)
        => TryStoreCompletedCore(
            preparedContext.PortableRequestJson,
            responsePayload: null,
            snapshot.Streaming,
            routeKey,
            conversationPartition,
            captureNativeToolReasoning,
            preparedContext.AllowNativeOnlyItems,
            preparedContext.PortabilityBlocker,
            preparedContext.NativeItemIdentities,
            preparedContext.PreviousResponseId,
            onRejected,
            isSyntheticCheckpoint,
            disablesNativeContinuation,
            providerId,
            providerCredentialId,
            snapshot);

    private bool TryStoreCompletedCore(
        string requestJson,
        string? responsePayload,
        bool streaming,
        string routeKey,
        string? conversationPartition,
        bool captureNativeReasoning,
        bool allowNativeOnlyItems = false,
        ResponsesReplayBlocker? inheritedBlocker = null,
        IReadOnlyList<NativeItemIdentity>? nativeInputIdentities = null,
        string? parentResponseId = null,
        Action<string, string?>? onRejected = null,
        bool isSyntheticCheckpoint = false,
        bool disablesNativeContinuation = false,
        string? providerId = null,
        string? providerCredentialId = null,
        ResponsesReplaySnapshot? snapshot = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(requestJson);
        if (snapshot is null)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(responsePayload);
        }
        ArgumentException.ThrowIfNullOrWhiteSpace(routeKey);

        try
        {
            using var requestDocument = ParseRequest(requestJson);
            var requestRoot = requestDocument.RootElement;
            var response = snapshot is null
                ? ParseCompletedResponse(responsePayload!, streaming)
                : ParseCompletedResponse(snapshot);
            if (response is null || ReadString(response.Value, "id") is not { Length: > 0 } responseId)
            {
                onRejected?.Invoke("response_not_completed", "output");
                return false;
            }

            var semanticItems = new JsonArray();
            var isCompactionReset = IsCompactionResetResponse(response.Value);
            var nativeReasoning = captureNativeReasoning
                ? ExtractNativeReasoningAttachments(response.Value, routeKey)
                : Array.Empty<NativeReasoningAttachment>();
            var outputToolCalls = isCompactionReset
                ? Array.Empty<OutputToolCallProvenance>()
                : ExtractOutputToolCallProvenance(response.Value, routeKey);
            if (isSyntheticCheckpoint && !IsGatewayCheckpointResponse(response.Value))
            {
                onRejected?.Invoke("invalid_response_snapshot", "output");
                return false;
            }
            var blockers = allowNativeOnlyItems ? new List<ResponsesReplayBlocker>() : null;
            if (!isCompactionReset && inheritedBlocker is not null) blockers?.Add(inheritedBlocker);
            var parentId = isCompactionReset
                ? null
                : parentResponseId ?? ReadString(requestRoot, "previous_response_id");
            var partitionKey = CreatePartitionKey(conversationPartition);
            var parentKey = parentId is null ? null : CreateEntryKey(partitionKey, parentId);
            List<Entry>? history = null;
            if (parentKey is not null)
            {
                history = ReadHistory(parentResponseId ?? ReadString(requestRoot, "previous_response_id")!, partitionKey);
            }
            if (isCompactionReset)
            {
                AppendResponseSemanticOutput(response.Value, semanticItems, blockers);
            }
            else
            {
                AppendConversationInput(requestRoot, semanticItems, blockers);
                AppendResponseSemanticOutput(response.Value, semanticItems, blockers);
                // Portable requests contain the complete inherited transcript.
                // Keep only this turn's suffix in the new entry so storage remains
                // linear and chain length bounds still apply.
                if (history is not null)
                {
                    RemoveInheritedSemanticPrefix(semanticItems, history);
                }
            }
            var foldHistory = !isCompactionReset && history is { Count: >= 1 } &&
                              history.Count >= _maxChainLength && blockers?.Count is not > 0 &&
                              history.All(static entry => entry.PortabilityBlocker is null);
            if (foldHistory)
            {
                var folded = new JsonArray();
                foreach (var item in history!.SelectMany(static entry => entry.SemanticItems.GetItems()))
                {
                    folded.Add(item?.DeepClone() ?? throw PreviousResponseUnavailable());
                }
                foreach (var item in semanticItems)
                {
                    folded.Add(item?.DeepClone());
                }
                semanticItems = folded;
                parentId = null;
                if (blockers is not null)
                {
                    foreach (var blocker in history!.Select(static entry => entry.PortabilityBlocker).OfType<ResponsesReplayBlocker>())
                    {
                        blockers.Add(blocker);
                    }
                }
                nativeReasoning = history!.SelectMany(static entry => entry.NativeReasoning)
                    .Concat(nativeReasoning).ToArray();
                outputToolCalls = history!.SelectMany(static entry => entry.OutputToolCalls)
                    .Concat(outputToolCalls).Distinct().ToArray();
            }
            else if (!isCompactionReset && history is { Count: >= 1 } && history.Count >= _maxChainLength)
            {
                onRejected?.Invoke("previous_response_unavailable", "previous_response_id");
                return false;
            }

            var portabilityBlocker = blockers?.FirstOrDefault();
            var nativeItemIdentities = allowNativeOnlyItems
                ? (isCompactionReset ? [] : nativeInputIdentities ?? ExtractNativeItemIdentities(requestRoot, "input")
                        .Select(identity => new NativeItemIdentity(routeKey, identity)).ToArray())
                    .Concat(ExtractNativeItemIdentities(response.Value, "output")
                        .Select(identity => new NativeItemIdentity(routeKey, identity)))
                    .Concat(ExtractOpaqueOutputIdentities(response.Value).Select(identity => new NativeItemIdentity(routeKey, identity)))
                    .Concat(foldHistory ? history!.SelectMany(static entry => entry.NativeItemIdentities) : [])
                    .Distinct().ToArray()
                : [];
            // Measure the envelope separately so a large transcript is encoded just once.
            var serializedEntry = new
            {
                SemanticItems = Array.Empty<object>(),
                NativeReasoning = nativeReasoning,
                OutputToolCalls = outputToolCalls,
                PortabilityBlocker = portabilityBlocker,
                NativeItemIdentities = nativeItemIdentities
            };
            var envelopeBytes = CountSerializedEntryBytes(serializedEntry) - 2; // empty array
            var encoded = new ArrayBufferWriter<byte>();
            using (var writer = new Utf8JsonWriter(encoded))
                semanticItems.WriteTo(writer);
            var entryBytes = checked((int)(envelopeBytes + encoded.WrittenCount));
            if (entryBytes <= 0 || entryBytes > _maxEntryBytes)
            {
                onRejected?.Invoke("replay_limits_exceeded", "output");
                return false;
            }

            var storedSemanticItems = ReplayItems.Create(semanticItems, encoded.WrittenSpan);
            var responseKey = CreateEntryKey(partitionKey, responseId);
            lock (_gate)
            {
                PruneExpired(UtcNow());
                if (parentKey is not null && !_entries.ContainsKey(parentKey))
                {
                    onRejected?.Invoke("previous_response_unavailable", "previous_response_id");
                    return false;
                }

                if (_entries.ContainsKey(responseKey))
                {
                    onRejected?.Invoke("invalid_response_snapshot", "output");
                    return false;
                }

                var effectiveParentKey = parentId is null ? null : CreateEntryKey(partitionKey, parentId);
                var entry = new Entry(responseKey, effectiveParentKey, routeKey, providerId, providerCredentialId, storedSemanticItems, nativeReasoning, outputToolCalls,
                    portabilityBlocker, nativeItemIdentities, entryBytes, UtcNow(), isSyntheticCheckpoint,
                    disablesNativeContinuation || isSyntheticCheckpoint);
                if (!EvictToBounds(entry))
                {
                    onRejected?.Invoke("replay_limits_exceeded", "output");
                    return false;
                }

                _entries[responseKey] = entry;
                _insertionOrder.Enqueue(responseKey);
                _currentBytes += entryBytes;
                return true;
            }
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException or ProtocolAdapterException or FormatException)
        {
            onRejected?.Invoke(exception is ProtocolAdapterException protocol ? protocol.Code : "invalid_response_snapshot",
                exception is ProtocolAdapterException detailed ? detailed.Parameter : "output");
            return false;
        }
    }

    internal static long CountSerializedEntryBytes<T>(T value)
    {
        var sizeCounter = new CountingBufferWriter();
        using var writer = new Utf8JsonWriter(sizeCounter);
        JsonSerializer.Serialize(writer, value);
        writer.Flush();
        return sizeCounter.BytesWritten;
    }

    private List<Entry> ReadHistory(string responseId, string partitionKey)
    {
        lock (_gate)
        {
            PruneExpired(UtcNow());
            var reversed = new List<Entry>();
            var currentKey = CreateEntryKey(partitionKey, responseId);
            while (true)
            {
                if (reversed.Count >= _maxChainLength || !_entries.TryGetValue(currentKey, out var entry))
                {
                    throw PreviousResponseUnavailable();
                }

                reversed.Add(entry);
                if (entry.ParentCacheKey is null)
                {
                    break;
                }

                currentKey = entry.ParentCacheKey;
            }

            reversed.Reverse();
            var accessedAt = UtcNow();
            for (var index = 0; index < reversed.Count; index++)
            {
                var accessed = reversed[index] with { LastAccessedAt = accessedAt };
                _entries[accessed.CacheKey] = accessed;
                reversed[index] = accessed;
            }
            return reversed;
        }
    }

    public string? GetRequiredProviderCredentialId(
        string requestJson, string? conversationPartition, string providerId, bool requiresCredentialProvenance = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(requestJson);
        ArgumentException.ThrowIfNullOrWhiteSpace(providerId);
        using var document = ParseRequest(requestJson);
        var previousId = ReadString(document.RootElement, "previous_response_id");
        if (string.IsNullOrWhiteSpace(previousId)) return null;
        var history = ReadHistory(previousId, CreatePartitionKey(conversationPartition));
        var source = history[^1];
        if (!string.Equals(source.ProviderId, providerId, StringComparison.OrdinalIgnoreCase)) return null;
        if (requiresCredentialProvenance && source.ProviderCredentialId is null)
            throw new ProtocolAdapterException(
                "native_credential_unavailable",
                "The original API Key for this Responses conversation is unavailable. Restore the original key or start a new conversation.",
                "previous_response_id");
        return source.ProviderCredentialId;
    }

    private static void RemoveInheritedSemanticPrefix(JsonArray current, IReadOnlyList<Entry> history)
    {
        var inheritedCount = 0;
        foreach (var item in history.SelectMany(static entry => entry.SemanticItems.GetItems()))
        {
            if (inheritedCount >= current.Count || !JsonNode.DeepEquals(current[inheritedCount], item))
            {
                return;
            }

            inheritedCount++;
        }

        for (var index = 0; index < inheritedCount; index++)
        {
            current.RemoveAt(0);
        }
    }

    private static void AppendRequestSemanticInput(JsonElement root, JsonArray target)
    {
        // Legacy cross-route replay still sends the current request's
        // instructions, but storage must use AppendConversationInput so they do
        // not become inherited history on the next turn.
        AppendCurrentInstructions(root, target);
        AppendConversationInput(root, target);
    }

    private static void AppendCurrentInstructions(JsonElement root, JsonArray target)
    {
        if (root.TryGetProperty("instructions", out var instructions) && instructions.ValueKind == JsonValueKind.String &&
            !string.IsNullOrWhiteSpace(instructions.GetString()))
        {
            target.Add(new JsonObject
            {
                ["type"] = "message",
                ["role"] = "system",
                ["content"] = new JsonArray { new JsonObject { ["type"] = "input_text", ["text"] = instructions.GetString() } }
            });
        }
        else if (instructions.ValueKind == JsonValueKind.Array)
        {
            foreach (var instruction in instructions.EnumerateArray())
            {
                var type = ReadString(instruction, "type") ?? (instruction.TryGetProperty("role", out _) ? "message" : null);
                if (type is not ("message" or "function_call" or "function_call_output" or "custom_tool_call" or "custom_tool_call_output"))
                {
                    throw new ProtocolAdapterException("unsupported_conversation_replay", "A Responses instruction item cannot be safely replayed across upstreams.", "instructions");
                }

                target.Add(JsonNode.Parse(instruction.GetRawText()));
            }
        }
    }

    private static void AppendConversationInput(JsonElement root, JsonArray target,
        List<ResponsesReplayBlocker>? nativeBlockers = null,
        IReadOnlyList<int>? sourceInputIndices = null,
        List<NativeOnlyInputItem>? nativeAgentMessages = null,
        HashSet<ResponsesReplayBlocker>? nativeAgentMessageBlockers = null)
    {
        if (!root.TryGetProperty("input", out var input))
        {
            return;
        }

        if (input.ValueKind == JsonValueKind.String)
        {
            target.Add(new JsonObject
            {
                ["type"] = "message",
                ["role"] = "user",
                ["content"] = new JsonArray { new JsonObject { ["type"] = "input_text", ["text"] = input.GetString() ?? string.Empty } }
            });
            return;
        }

        if (input.ValueKind != JsonValueKind.Array)
        {
            throw new ProtocolAdapterException("unsupported_conversation_replay", "Responses input cannot be safely replayed.", "input");
        }

        var inputIndex = -1;
        foreach (var item in input.EnumerateArray())
        {
            inputIndex++;
            var sourceIndex = sourceInputIndices?[inputIndex] ?? inputIndex;
            if (item.ValueKind != JsonValueKind.Object)
                throw UnsupportedInputItem(null, sourceIndex);
            var type = ReadString(item, "type") ?? (item.TryGetProperty("role", out _) ? "message" : null);
            if (type == "configuration_update")
            {
                _ = ResponsesConfigurationUpdatePolicy.ValidateItem(item, $"input[{sourceIndex}]");
                target.Add(JsonNode.Parse(item.GetRawText()));
                continue;
            }
            if (ResponsesNativeItemPolicy.IsReplayOnlyDroppable(item))
                continue;
            if (ResponsesNativeItemPolicy.IsNativeTool(type))
                ResponsesNativeItemPolicy.Validate(item, $"input[{sourceIndex}]");
            if (ResponsesNativeItemPolicy.RequiresNativeReplay(item))
            {
                var blocker = new ResponsesReplayBlocker(ResponsesNativeItemPolicy.DescribeType(type), $"input[{sourceIndex}].type");
                if (nativeBlockers is null) throw blocker.ToException();
                nativeBlockers.Add(blocker);
                if (type == "agent_message" && nativeAgentMessages is not null)
                {
                    nativeAgentMessages.Add(new NativeOnlyInputItem(
                        target.Count,
                        JsonNode.Parse(item.GetRawText())!.AsObject()));
                    nativeAgentMessageBlockers?.Add(blocker);
                }
                continue;
            }
            if (type == "agent_message")
            {
                target.Add(ResponsesAgentMessagePortability.TryCreatePortable(item, $"input[{sourceIndex}]")!);
                continue;
            }
            // Trailing control items are request-scoped markers, not conversation
            // content: a compaction trigger asks the backend to summarize, and
            // additional_tools only widens this request's tool set. Neither
            // belongs in replayed history, and failing on them ended every
            // compaction turn before routing.
            if (type is "compaction_trigger" or "additional_tools")
            {
                continue;
            }

            if (CodexCompactionText.IsCompactionItemType(type))
            {
                // Preserve the source item in semantic history. The selected
                // route decides whether it is portable before any early return.
                target.Add(JsonNode.Parse(item.GetRawText()));
                continue;
            }

            // Hosted search calls, local shell calls, and item references carry
            // no content another upstream can reproduce. Codex still sends the
            // visible messages that follow, so dropping these keeps a resumed
            // session usable instead of failing the whole turn with a 409.
            if (IsDroppableReplayItem(type))
            {
                continue;
            }

            if (type is not ("message" or "function_call" or "function_call_output" or "custom_tool_call" or "custom_tool_call_output"))
            {
                throw UnsupportedInputItem(type, sourceIndex);
            }

            target.Add(JsonNode.Parse(item.GetRawText()));
        }
    }

    private static JsonArray ReadCurrentInstructionItems(JsonElement root)
    {
        var items = new JsonArray();
        AppendCurrentInstructions(root, items);
        return items;
    }

    private static void InsertNativeAgentMessages(
        JsonArray target,
        IReadOnlyList<NativeOnlyInputItem>? nativeAgentMessages,
        int prefixCount)
    {
        if (nativeAgentMessages is null || nativeAgentMessages.Count == 0) return;

        var insertedCount = 0;
        foreach (var nativeItem in nativeAgentMessages)
        {
            var index = Math.Clamp(prefixCount + nativeItem.InsertionIndex + insertedCount, 0, target.Count);
            target.Insert(index, nativeItem.Item.DeepClone());
            insertedCount++;
        }
    }

    private static void InsertCurrentAdditionalTools(JsonElement root, JsonObject request, int index)
    {
        if (!root.TryGetProperty("input", out var input) || input.ValueKind != JsonValueKind.Array)
        {
            return;
        }

        if (request["input"] is not JsonArray target)
        {
            throw new ProtocolAdapterException("invalid_protocol_payload", "The prepared Responses request must contain an input array.", "input");
        }

        foreach (var item in input.EnumerateArray())
        {
            if (ReadString(item, "type") != "additional_tools")
            {
                continue;
            }

            if (!item.TryGetProperty("tools", out var tools) || tools.ValueKind != JsonValueKind.Array)
            {
                throw new ProtocolAdapterException("invalid_protocol_parameter", "additional_tools must contain a tools array.", "input.tools");
            }

            foreach (var tool in tools.EnumerateArray())
            {
                if (tool.ValueKind != JsonValueKind.Object)
                {
                    throw new ProtocolAdapterException("invalid_protocol_parameter", "Each additional tool must be an object.", "input.tools");
                }
            }

            target.Insert(index++, JsonNode.Parse(item.GetRawText())!);
        }
    }

    private static void InsertInstructionItems(JsonArray input, JsonArray instructionItems, int index)
    {
        foreach (var instruction in instructionItems)
        {
            input.Insert(index++, instruction?.DeepClone() ?? throw new ProtocolAdapterException(
                "unsupported_conversation_replay",
                "A Responses instruction item cannot be safely replayed across upstreams.",
                "instructions"));
        }
    }

    private static void AppendResponseSemanticOutput(JsonElement response, JsonArray target, List<ResponsesReplayBlocker>? nativeBlockers = null)
    {
        if (!response.TryGetProperty("output", out var output) || output.ValueKind != JsonValueKind.Array)
        {
            throw new ProtocolAdapterException("unsupported_conversation_replay", "The completed Responses payload has no replayable output array.", "output");
        }

        var outputIndex = -1;
        foreach (var item in output.EnumerateArray())
        {
            outputIndex++;
            var type = ReadString(item, "type");
            if (ResponsesNativeItemPolicy.IsReplayOnlyDroppable(item))
                continue;
            if (ResponsesNativeItemPolicy.IsNativeTool(type))
                ResponsesNativeItemPolicy.Validate(item, $"output[{outputIndex}]");
            if (ResponsesNativeItemPolicy.RequiresNativeReplay(item))
            {
                var blocker = new ResponsesReplayBlocker(ResponsesNativeItemPolicy.DescribeType(type), $"output[{outputIndex}].type");
                if (nativeBlockers is null) throw blocker.ToException();
                nativeBlockers.Add(blocker);
                continue;
            }
            if (type == "agent_message")
            {
                target.Add(ResponsesAgentMessagePortability.TryCreatePortable(item, $"output[{outputIndex}]")!);
                continue;
            }
            if (CodexCompactionText.IsCompactionItemType(type))
            {
                // Gateway envelopes become text on the next route preparation;
                // native opaque items remain available to their source route.
                target.Add(JsonNode.Parse(item.GetRawText()));
                continue;
            }

            if (type == "reasoning")
            {
                // Reasoning summaries and encrypted_content are upstream-specific
                // opaque state. Never claim they can be replayed cross-provider.
                continue;
            }

            if (IsDroppableReplayItem(type))
            {
                continue;
            }

            if (type == "message")
            {
                if (!TryCreatePortableMessage(item, out var message))
                {
                    throw new ProtocolAdapterException("unsupported_conversation_replay", "A Responses output message contains content that cannot be safely replayed.", "output");
                }

                target.Add(message);
                continue;
            }

            if (type is "function_call" or "custom_tool_call")
            {
                if (ReadString(item, "call_id") is not { Length: > 0 } callId ||
                    ReadString(item, "name") is not { Length: > 0 } name)
                {
                    throw new ProtocolAdapterException("unsupported_conversation_replay", "A Responses tool call is missing its call id or name.", "output");
                }

                var toolItem = new JsonObject
                {
                    ["type"] = type,
                    ["call_id"] = callId,
                    ["name"] = name,
                };
                if (ReadString(item, "id") is { Length: > 0 } itemId)
                {
                    toolItem["id"] = itemId;
                }
                if (ReadString(item, "namespace") is { Length: > 0 } ns)
                {
                    toolItem["namespace"] = ns;
                }
                if (type == "custom_tool_call")
                {
                    toolItem["input"] = ReadString(item, "input") ?? "{}";
                }
                else
                {
                    toolItem["arguments"] = ReadString(item, "arguments") ?? "{}";
                }
                target.Add(toolItem);
                continue;
            }

            throw new ProtocolAdapterException("unsupported_conversation_replay",
                $"Responses output item '{ResponsesNativeItemPolicy.DescribeType(type)}' at output[{outputIndex}] cannot be safely replayed on the selected route.",
                $"output[{outputIndex}].type");
        }
    }

    private static bool IsCompactionResetResponse(JsonElement response)
    {
        if (!response.TryGetProperty("output", out var output) || output.ValueKind != JsonValueKind.Array || output.GetArrayLength() != 1)
        {
            return false;
        }

        var item = output[0];
        return CodexCompactionText.IsCompactionItemType(ReadString(item, "type"));
    }

    private static bool IsGatewayCheckpointResponse(JsonElement response)
    {
        if (!IsCompactionResetResponse(response)) return false;
        var encryptedContent = ReadString(response.GetProperty("output")[0], "encrypted_content");
        return CodexResumeCheckpoint.TryDecode(encryptedContent, out _) ||
               CodexCompactionText.Decode(encryptedContent) is not null ||
               CodexCompactionText.TryDecodeCheckpoint(encryptedContent, out _) ||
               CodexCompactionText.TryDecodeMergedCheckpoint(encryptedContent, out _);
    }

    private static HashSet<string> ReadToolCallOutputIds(JsonArray input)
    {
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in input)
        {
            if (item is JsonObject &&
                IsToolCallOutputType(item["type"]?.GetValue<string>()) &&
                item["call_id"] is JsonValue callIdValue &&
                callIdValue.TryGetValue<string>(out var callId) &&
                !string.IsNullOrWhiteSpace(callId))
            {
                ids.Add(callId);
            }
        }

        return ids;
    }

    private sealed record ReasoningAnchorGroup(JsonObject Item, IReadOnlyList<string> CallIds);

    private static List<ReasoningAnchorGroup> ReadReasoningGroups(JsonElement root)
    {
        var groups = new List<ReasoningAnchorGroup>();
        if (!root.TryGetProperty("input", out var input) || input.ValueKind != JsonValueKind.Array)
        {
            return groups;
        }

        var items = input.EnumerateArray().ToArray();
        for (var index = 0; index < items.Length; index++)
        {
            if (items[index].ValueKind != JsonValueKind.Object ||
                ReadString(items[index], "type") != "reasoning" ||
                !HasOpaqueReasoningState(items[index]))
            {
                continue;
            }

            var callIds = new List<string>();
            for (var next = index + 1; next < items.Length; next++)
            {
                var type = ReadString(items[next], "type");
                if (IsToolCallType(type) &&
                    ReadString(items[next], "call_id") is { Length: > 0 } callId)
                {
                    callIds.Add(callId);
                    continue;
                }

                break;
            }

            if (callIds.Count > 0)
            {
                groups.Add(new ReasoningAnchorGroup(
                    JsonNode.Parse(items[index].GetRawText())!.AsObject(),
                    callIds));
            }
        }

        return groups;
    }

    private static Dictionary<string, JsonObject> ToFirstReasoningAnchors(IReadOnlyList<ReasoningAnchorGroup> groups)
    {
        var anchors = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
        foreach (var group in groups)
        {
            foreach (var callId in group.CallIds)
            {
                anchors.TryAdd(callId, group.Item);
            }
        }

        return anchors;
    }

    private static bool HasOpaqueReasoningState(JsonElement item)
        => item.TryGetProperty("encrypted_content", out var content) &&
           content.ValueKind != JsonValueKind.Null &&
           // Invalid non-string payloads must still take the guarded native path.
           (content.ValueKind != JsonValueKind.String || !string.IsNullOrEmpty(content.GetString()));

    private static int FindToolCallIndex(JsonArray input, string callId)
    {
        for (var index = 0; index < input.Count; index++)
        {
            if (input[index] is JsonObject item &&
                IsToolCallType(item["type"]?.GetValue<string>()) &&
                item["call_id"]?.GetValue<string>() == callId)
            {
                return index;
            }
        }

        return -1;
    }

    private static ToolRoundInspection InspectSelfContainedToolRound(
        JsonElement root,
        string callId,
        bool allowSequentialClosedRounds = false)
    {
        if (!root.TryGetProperty("input", out var input) || input.ValueKind != JsonValueKind.Array)
        {
            return ToolRoundInspection.Incomplete("tool_round_missing_input");
        }

        var firstCallIndex = -1;
        var firstCallType = string.Empty;
        var currentCallType = string.Empty;
        var roundCount = 0;
        var hasOpenRound = false;
        var openRoundHasOutput = false;
        var hasUnclosedOverlap = false;
        var hasOutputBeforeCall = false;
        var hasMismatchedOutput = false;
        var functionOutputCount = 0;
        var customOutputCount = 0;
        var index = 0;

        foreach (var item in input.EnumerateArray())
        {
            var type = ReadString(item, "type");
            var itemCallId = ReadString(item, "call_id");
            if (!string.Equals(itemCallId, callId, StringComparison.Ordinal))
            {
                index++;
                continue;
            }

            if (IsToolCallType(type))
            {
                if (!hasOpenRound)
                {
                    hasOpenRound = true;
                    openRoundHasOutput = false;
                    roundCount = 1;
                    firstCallIndex = index;
                    firstCallType = type!;
                    currentCallType = type!;
                }
                else
                {
                    if (!openRoundHasOutput)
                    {
                        hasUnclosedOverlap = true;
                    }
                    roundCount++;
                    openRoundHasOutput = false;
                    currentCallType = type!;
                }
            }
            else if (string.Equals(type, "function_call_output", StringComparison.Ordinal))
            {
                functionOutputCount++;
                if (!hasOpenRound)
                {
                    hasOutputBeforeCall = true;
                }
                else if (!string.Equals(currentCallType, "function_call", StringComparison.Ordinal))
                {
                    hasMismatchedOutput = true;
                }
                else
                {
                    openRoundHasOutput = true;
                }
            }
            else if (string.Equals(type, "custom_tool_call_output", StringComparison.Ordinal))
            {
                customOutputCount++;
                if (!hasOpenRound)
                {
                    hasOutputBeforeCall = true;
                }
                else if (!string.Equals(currentCallType, "custom_tool_call", StringComparison.Ordinal))
                {
                    hasMismatchedOutput = true;
                }
                else
                {
                    openRoundHasOutput = true;
                }
            }
            index++;
        }

        var outputCount = functionOutputCount + customOutputCount;
        if (roundCount == 0)
            return ToolRoundInspection.Incomplete("tool_round_missing_call",
                outputCount: outputCount,
                functionOutputs: functionOutputCount, customOutputs: customOutputCount);
        if (hasUnclosedOverlap || (!allowSequentialClosedRounds && roundCount > 1))
            return ToolRoundInspection.Incomplete("tool_round_duplicate_call",
                callIndex: firstCallIndex, callType: firstCallType,
                outputCount: outputCount,
                functionOutputs: functionOutputCount, customOutputs: customOutputCount);

        var expectedOutputType = currentCallType == "function_call" ? "function_call_output" : "custom_tool_call_output";
        var rejection = ToolRoundInspection.Incomplete(
            reason: "tool_round_missing_output",
            callIndex: firstCallIndex,
            callType: firstCallType,
            outputCount: outputCount,
            functionOutputs: functionOutputCount,
            customOutputs: customOutputCount,
            expectedOutputType: expectedOutputType);
        if (hasMismatchedOutput)
            return rejection with { Reason = "tool_round_mismatched_output" };
        if (!openRoundHasOutput)
            return rejection;
        if (hasOutputBeforeCall)
            return rejection with { Reason = "tool_round_output_before_call" };

        return new(true, "complete", firstCallIndex, firstCallType, outputCount,
            functionOutputCount, customOutputCount, expectedOutputType);
    }

    private static void RecordToolRoundRejection(
        ToolRoundInspection inspection,
        string source,
        string attachment)
    {
        var diagnostics = Diagnostics.DiagnosticSession.Current;
        if (diagnostics is null) return;
        diagnostics.Set("replay.tool_round.reason", inspection.Reason);
        diagnostics.Set("replay.tool_round.tool_source", source);
        diagnostics.Set("replay.tool_round.call_index", inspection.CallIndex);
        diagnostics.Set("replay.tool_round.call_type", inspection.CallType);
        diagnostics.Set("replay.tool_round.output_type", inspection.ExpectedOutputType);
        diagnostics.Set("replay.tool_round.output_count", inspection.OutputCount);
        diagnostics.Set("replay.tool_round.function_output_count", inspection.FunctionOutputCount);
        diagnostics.Set("replay.tool_round.custom_output_count", inspection.CustomOutputCount);
        diagnostics.Set("replay.native_reasoning_attachment", attachment);
    }

    private static IReadOnlyList<NativeReasoningAttachment> ExtractNativeReasoningAttachments(JsonElement response, string routeKey)
    {
        if (!response.TryGetProperty("output", out var output) || output.ValueKind != JsonValueKind.Array)
        {
            return Array.Empty<NativeReasoningAttachment>();
        }

        var items = output.EnumerateArray().ToArray();
        var attachments = new List<NativeReasoningAttachment>();
        for (var index = 0; index < items.Length; index++)
        {
            if (ReadString(items[index], "type") != "reasoning")
            {
                continue;
            }

            var callIds = new List<string>();
            for (var next = index + 1; next < items.Length; next++)
            {
                var type = ReadString(items[next], "type");
                if (IsToolCallType(type) &&
                    ReadString(items[next], "call_id") is { Length: > 0 } callId)
                {
                    callIds.Add(callId);
                    continue;
                }

                break;
            }

            // Ordinary answers also have cacheable native reasoning. Retain provenance
            // under the same entry size/TTL/partition bounds as tool attachments.
            attachments.Add(new NativeReasoningAttachment(
                callIds,
                JsonNode.Parse(items[index].GetRawText())!.AsObject(),
                routeKey));
        }

        return attachments;
    }

    private static bool TryCreatePortableMessage(JsonElement item, out JsonObject message)
    {
        message = new JsonObject();
        var role = ReadString(item, "role");
        if (role is not ("assistant" or "user" or "system" or "developer") ||
            !item.TryGetProperty("content", out var content) || content.ValueKind != JsonValueKind.Array)
        {
            return false;
        }

        var parts = new JsonArray();
        foreach (var part in content.EnumerateArray())
        {
            var type = ReadString(part, "type");
            if (type == "output_text" && ReadString(part, "text") is { } text)
            {
                parts.Add(new JsonObject { ["type"] = "input_text", ["text"] = text });
            }
            else if (type is "refusal" && ReadString(part, "refusal") is { } refusal)
            {
                parts.Add(new JsonObject { ["type"] = "input_text", ["text"] = refusal });
            }
            else
            {
                return false;
            }
        }

        message = new JsonObject { ["type"] = "message", ["role"] = role, ["content"] = parts };
        return true;
    }

    private static bool IsDroppableReplayItem(string? type) =>
        IsToolSearchReplayItem(type) ||
        type is not null &&
        (type.Equals("item_reference", StringComparison.OrdinalIgnoreCase) ||
         type.Equals("web_search_call", StringComparison.OrdinalIgnoreCase) ||
         type.Equals("local_shell_call", StringComparison.OrdinalIgnoreCase) ||
         type.Equals("local_shell_call_output", StringComparison.OrdinalIgnoreCase));

    private static bool IsToolSearchReplayItem(string? type) =>
        ResponsesReplayItemPolicy.IsToolSearchItem(type);

    private static IReadOnlyList<OutputToolCallProvenance> ExtractOutputToolCallProvenance(JsonElement response, string routeKey)
    {
        if (!response.TryGetProperty("output", out var output) || output.ValueKind != JsonValueKind.Array)
        {
            return Array.Empty<OutputToolCallProvenance>();
        }

        return output.EnumerateArray()
            .Where(item => IsToolCallType(ReadString(item, "type")))
            .Select(item => ReadString(item, "call_id"))
            .Where(static callId => !string.IsNullOrWhiteSpace(callId))
            .Select(callId => new OutputToolCallProvenance(callId!, routeKey))
            .Distinct()
            .ToArray();
    }

    private static bool IsToolCallType(string? type)
        => string.Equals(type, "function_call", StringComparison.Ordinal) ||
           string.Equals(type, "custom_tool_call", StringComparison.Ordinal);

    private static bool IsToolCallOutputType(string? type)
        => string.Equals(type, "function_call_output", StringComparison.Ordinal) ||
           string.Equals(type, "custom_tool_call_output", StringComparison.Ordinal);

    private static JsonElement? ParseCompletedResponse(string payload, bool streaming)
    {
        if (!streaming)
        {
            using var document = JsonDocument.Parse(payload);
            var root = document.RootElement;
            return ReadString(root, "object") == "response" && ReadString(root, "status") == "completed"
                ? root.Clone()
                : null;
        }

        JsonElement? completed = null;
        var streamedOutputItems = new List<JsonNode>();
        foreach (var line in payload.Split('\n'))
        {
            var trimmed = line.Trim();
            if (!trimmed.StartsWith("data:", StringComparison.Ordinal)) continue;
            var data = trimmed[5..].Trim();
            if (data.Length == 0 || data == "[DONE]") continue;
            using var document = JsonDocument.Parse(data);
            var root = document.RootElement;
            if (ReadString(root, "type") == "response.completed" &&
                root.TryGetProperty("response", out var response) && ReadString(response, "status") == "completed")
            {
                completed = response.Clone();
            }
            else if (ReadString(root, "type") == "response.output_item.done" &&
                     root.TryGetProperty("item", out var item) && item.ValueKind == JsonValueKind.Object)
            {
                streamedOutputItems.Add(JsonNode.Parse(item.GetRawText())!);
            }
        }

        return completed is { } responsePayload && streamedOutputItems.Count > 0
            ? MergeStreamedOutputItems(responsePayload, streamedOutputItems)
            : completed;
    }

    private static JsonElement? ParseCompletedResponse(ResponsesReplaySnapshot snapshot)
    {
        var response = snapshot.CompletedResponse;
        if (response.ValueKind != JsonValueKind.Object ||
            ReadString(response, "status") != "completed" ||
            (!snapshot.Streaming && ReadString(response, "object") != "response"))
        {
            return null;
        }

        return snapshot.Streaming && snapshot.StreamedOutputItems.Count > 0
            ? MergeStreamedOutputItems(response, snapshot.StreamedOutputItems)
            : response.Clone();
    }

    private static JsonElement MergeStreamedOutputItems(
        JsonElement response,
        IReadOnlyList<JsonNode> streamedOutputItems)
    {
        // Codex streams may omit opaque reasoning and tool-call items from the
        // terminal response output while still emitting their final
        // output_item.done events. The done events are the authoritative order;
        // append only terminal entries that did not already appear.
        var responseNode = JsonNode.Parse(response.GetRawText())!.AsObject();
        var terminalOutput = responseNode["output"] as JsonArray;
        var mergedOutput = new JsonArray();
        foreach (var item in streamedOutputItems)
        {
            mergedOutput.Add(item.DeepClone());
        }

        if (terminalOutput is not null)
        {
            AddMissingOutputItems(mergedOutput, terminalOutput);
        }

        responseNode["output"] = mergedOutput;
        using var document = JsonDocument.Parse(responseNode.ToJsonString());
        return document.RootElement.Clone();
    }

    private static JsonElement MergeStreamedOutputItems(
        JsonElement response,
        IReadOnlyList<JsonElement> streamedOutputItems)
    {
        var nodes = streamedOutputItems
            .Select(static item => JsonNode.Parse(item.GetRawText()) ??
                throw new ProtocolAdapterException("invalid_response_snapshot", "A streamed output item is invalid."))
            .ToArray();
        return MergeStreamedOutputItems(response, nodes);
    }

    private static void AddMissingOutputItems(JsonArray target, IEnumerable<JsonNode?> candidates)
    {
        var identities = target
            .Select(GetOutputItemReplayIdentity)
            .Where(static identity => identity is not null)
            .ToHashSet(StringComparer.Ordinal);
        foreach (var item in candidates)
        {
            if (item is null)
            {
                continue;
            }

            var identity = GetOutputItemReplayIdentity(item) ?? item.ToJsonString();
            if (identities.Add(identity))
            {
                target.Add(item.DeepClone());
            }
        }
    }

    private static string? GetOutputItemIdentity(JsonNode? item)
    {
        if (item is not JsonObject value)
        {
            return null;
        }

        var type = value["type"] is JsonValue typeValue && typeValue.TryGetValue<string>(out var typeText)
            ? typeText
            : null;
        var id = value["id"] is JsonValue idValue && idValue.TryGetValue<string>(out var idText)
            ? idText
            : null;
        if (!string.IsNullOrWhiteSpace(id))
        {
            return type is null ? id : type + ":" + id;
        }

        var callId = value["call_id"] is JsonValue callIdValue && callIdValue.TryGetValue<string>(out var callIdText)
            ? callIdText
            : null;
        return type is not null && !string.IsNullOrWhiteSpace(callId)
            ? type + ":call:" + callId
            : null;
    }

    private static string? GetOutputItemReplayIdentity(JsonNode? item)
    {
        var identity = GetOutputItemIdentity(item);
        if (identity is not null || item is not JsonObject value)
        {
            return identity;
        }

        if (value["type"] is JsonValue typeValue && typeValue.TryGetValue<string>(out var type) &&
            type == "message" &&
            value["role"] is JsonValue roleValue && roleValue.TryGetValue<string>(out var role) &&
            value["content"] is JsonArray content)
        {
            var text = string.Join('\n', content
                .Select(static part => part is JsonObject partObject &&
                    partObject["text"] is JsonValue textValue && textValue.TryGetValue<string>(out var value)
                        ? value
                        : null)
                .Where(static part => part is not null));
            return $"message:{role}:{text}";
        }

        return null;
    }

    private static JsonDocument ParseRequest(string json)
    {
        var document = JsonDocument.Parse(json);
        if (document.RootElement.ValueKind != JsonValueKind.Object)
        {
            document.Dispose();
            throw new ProtocolAdapterException("invalid_protocol_payload", "The Responses request must be a JSON object.");
        }

        return document;
    }

    internal int CleanupExpiredEntries()
    {
        lock (_gate)
        {
            return PruneExpired(UtcNow());
        }
    }

    private int PruneExpired(DateTimeOffset now)
    {
        var removed = 0;
        foreach (var group in GetEntryGroups()
                     .Where(group => now - group.Max(static entry => entry.LastAccessedAt) >= _ttl))
        {
            foreach (var item in group)
            {
                if (_entries.Remove(item.CacheKey))
                {
                    _currentBytes -= item.Bytes;
                    removed++;
                }
            }
        }

        // Expiry can remove entries without naturally consuming the FIFO queue.
        // Compact it periodically so stale IDs cannot grow without bound.
        if (_insertionOrder.Count > _maxEntries * 2)
        {
            CompactInsertionOrder();
        }

        return removed;
    }

    private void CompactInsertionOrder()
    {
        var retained = _insertionOrder.Where(id => _entries.ContainsKey(id)).Distinct(StringComparer.Ordinal).ToArray();
        _insertionOrder.Clear();
        foreach (var id in retained) _insertionOrder.Enqueue(id);
    }

    private bool EvictToBounds(Entry incoming)
    {
        var protectedKeys = new HashSet<string>(StringComparer.Ordinal) { incoming.CacheKey };
        var parentKey = incoming.ParentCacheKey;
        while (parentKey is not null && _entries.TryGetValue(parentKey, out var parent) && protectedKeys.Add(parentKey))
        {
            parentKey = parent.ParentCacheKey;
        }

        var protectedEntries = protectedKeys.Count(key => _entries.ContainsKey(key)) + 1;
        var protectedBytes = incoming.Bytes + protectedKeys.Where(_entries.ContainsKey)
            .Sum(key => _entries[key].Bytes);
        if (protectedEntries > _maxEntries || protectedBytes > _maxBytes)
        {
            return false;
        }

        var projectedCount = _entries.Count + 1;
        var projectedBytes = _currentBytes + incoming.Bytes;
        var evictions = new List<Entry>();
        foreach (var group in GetEntryGroups()
                     .Where(group => !group.Any(entry => protectedKeys.Contains(entry.CacheKey)))
                     .OrderBy(static group => group.Max(static entry => entry.LastAccessedAt)))
        {
            if (projectedCount <= _maxEntries && projectedBytes <= _maxBytes)
            {
                break;
            }

            evictions.AddRange(group);
            projectedCount -= group.Count;
            projectedBytes -= group.Sum(static entry => entry.Bytes);
        }

        if (projectedCount > _maxEntries || projectedBytes > _maxBytes)
        {
            return false;
        }

        foreach (var entry in evictions)
        {
            if (_entries.Remove(entry.CacheKey))
            {
                _currentBytes -= entry.Bytes;
            }
        }

        if (evictions.Count > 0) CompactInsertionOrder();
        return true;
    }

    private List<List<Entry>> GetEntryGroups()
    {
        var childrenByParent = _entries.Values
            .Where(static entry => entry.ParentCacheKey is not null)
            .GroupBy(static entry => entry.ParentCacheKey!, StringComparer.Ordinal)
            .ToDictionary(static group => group.Key, static group => group.ToArray(), StringComparer.Ordinal);
        var visited = new HashSet<string>(StringComparer.Ordinal);
        var groups = new List<List<Entry>>();

        void AddGroup(Entry root)
        {
            var group = new List<Entry>();
            var pending = new Queue<Entry>();
            pending.Enqueue(root);
            while (pending.Count > 0)
            {
                var entry = pending.Dequeue();
                if (!visited.Add(entry.CacheKey)) continue;
                group.Add(entry);
                if (childrenByParent.TryGetValue(entry.CacheKey, out var children))
                {
                    foreach (var child in children) pending.Enqueue(child);
                }
            }

            if (group.Count > 0) groups.Add(group);
        }

        foreach (var entry in _entries.Values.Where(entry =>
                     entry.ParentCacheKey is null || !_entries.ContainsKey(entry.ParentCacheKey)))
        {
            AddGroup(entry);
        }

        foreach (var entry in _entries.Values)
        {
            if (!visited.Contains(entry.CacheKey)) AddGroup(entry);
        }

        return groups;
    }

    private static ProtocolAdapterException PreviousResponseUnavailable()
        => new("previous_response_unavailable", "The previous Responses context is missing, expired, or exceeds replay limits. Start a new conversation or retry before its history is evicted.", "previous_response_id");

    private static ProtocolAdapterException NativeToolContextUnavailable(string reason, string source = "Unknown")
    {
        Diagnostics.DiagnosticSession.Current?.Set("replay.reject.reason", reason);
        Diagnostics.DiagnosticSession.Current?.Set("replay.reject.tool_source", source);
        return new("native_tool_context_unavailable", "The original first-party reasoning state for this tool call is unavailable on the selected route. Retry from its source model or start a new conversation.", "input");
    }

    private static ProtocolAdapterException UnsupportedInputItem(string? type, int index)
        => new("unsupported_conversation_replay",
            $"Responses input item '{ResponsesNativeItemPolicy.DescribeType(type)}' at input[{index}] cannot be safely replayed on the selected route.",
            $"input[{index}].type",
            ResponsesNativeItemPolicy.DescribeType(type));

    private void ValidateNativeInput(JsonElement root, string routeKey, string partitionKey)
    {
        if (!root.TryGetProperty("input", out var input) || input.ValueKind != JsonValueKind.Array) return;
        var index = 0;
        foreach (var item in input.EnumerateArray())
        {
            if (ResponsesNativeItemPolicy.IsReplayOnlyDroppable(item))
            {
                index++;
                continue;
            }
            if (ResponsesNativeItemPolicy.IsNativeTool(ReadString(item, "type")))
            {
                ResponsesNativeItemPolicy.Validate(item, $"input[{index}]");
                var identities = ResponsesNativeItemPolicy.IdentityHashes(item).ToArray();
                lock (_gate)
                {
                    PruneExpired(UtcNow());
                    if (_entries.Values.Any(entry => entry.CacheKey.StartsWith(partitionKey + ":", StringComparison.Ordinal) &&
                            entry.NativeItemIdentities.Any(identity => !string.Equals(identity.RouteKey, routeKey, StringComparison.Ordinal) &&
                                identities.Contains(identity.Hash, StringComparer.Ordinal))))
                    {
                        var itemType = ResponsesNativeItemPolicy.DescribeType(ReadString(item, "type"));
                        throw new ProtocolAdapterException("native_item_source_mismatch",
                            $"The native Responses item '{itemType}' at input[{index}] belongs to a different route.", $"input[{index}]", itemType);
                    }
                }
            }
            index++;
        }
    }

    private static IReadOnlyList<string> ExtractNativeItemIdentities(JsonElement root, string property)
        => root.TryGetProperty(property, out var items) && items.ValueKind == JsonValueKind.Array
            ? items.EnumerateArray().SelectMany(ResponsesNativeItemPolicy.IdentityHashes).Distinct(StringComparer.Ordinal).ToArray()
            : [];

    private static IEnumerable<string> ExtractOpaqueOutputIdentities(JsonElement root)
        => root.TryGetProperty("output", out var items) && items.ValueKind == JsonValueKind.Array
            ? items.EnumerateArray().Select(OpaqueOutputIdentity).OfType<string>()
            : [];

    private static string? OpaqueOutputIdentity(JsonElement item)
    {
        var type = ReadString(item, "type");
        var reasoning = string.Equals(type, "reasoning", StringComparison.OrdinalIgnoreCase);
        if (!reasoning && !CodexCompactionText.IsCompactionItemType(type)) return null;
        if (ReadString(item, "encrypted_content") is not { Length: > 0 } opaque ||
            (!reasoning && CodexCompactionText.IsGatewayEnvelope(opaque))) return null;
        return "opaque:" + (reasoning ? "reasoning:" : "compaction:") +
            Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(opaque)));
    }

    private string FilterKnownForeignOpaqueState(string rawJson, string routeKey, string partitionKey)
    {
        using var document = ParseRequest(rawJson);
        if (!document.RootElement.TryGetProperty("input", out var input) || input.ValueKind != JsonValueKind.Array)
            return rawJson;

        var candidates = input.EnumerateArray().Select((item, index) => (Item: item, Index: index, Hash: OpaqueOutputIdentity(item)))
            .Where(item => item.Hash is not null).ToArray();
        if (candidates.Length == 0) return rawJson;

        var partitionPrefix = partitionKey + ":";
        HashSet<string> foreignHashes;
        lock (_gate)
        {
            PruneExpired(UtcNow());
            foreignHashes = _entries.Values.Where(entry => entry.CacheKey.StartsWith(partitionPrefix, StringComparison.Ordinal))
                .SelectMany(entry => entry.NativeItemIdentities)
                .Where(identity => identity.RouteKey != routeKey && identity.Hash.StartsWith("opaque:", StringComparison.Ordinal))
                .Select(identity => identity.Hash).ToHashSet(StringComparer.Ordinal);
        }
        var foreignItems = candidates.Where(item => foreignHashes.Contains(item.Hash!)).ToArray();
        if (foreignItems.Length == 0) return rawJson;
        if (foreignItems.Any(item => CodexCompactionText.IsCompactionItemType(ReadString(item.Item, "type"))))
            throw new ProtocolAdapterException("opaque_compaction_not_portable",
                "This compacted history belongs to a different source route. Continue with the original model and account.", "input");

        var request = JsonNode.Parse(rawJson)!.AsObject();
        var currentInput = request["input"]!.AsArray();
        for (var i = foreignItems.Length - 1; i >= 0; i--) currentInput.RemoveAt(foreignItems[i].Index);
        return request.ToJsonString();
    }

    private static string CreatePartitionKey(string? partition)
    {
        var bytes = Encoding.UTF8.GetBytes(partition ?? "default");
        try
        {
            return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes));
        }
        finally
        {
            System.Security.Cryptography.CryptographicOperations.ZeroMemory(bytes);
        }
    }

    private static string CreateEntryKey(string partitionKey, string responseId)
        => partitionKey + ":" + responseId;

    private static string? ReadString(JsonElement root, string name)
        => root.ValueKind == JsonValueKind.Object && root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private readonly record struct ToolRoundInspection(
        bool IsComplete,
        string Reason,
        int CallIndex,
        string CallType,
        int OutputCount,
        int FunctionOutputCount,
        int CustomOutputCount,
        string ExpectedOutputType)
    {
        internal static ToolRoundInspection Incomplete(
            string reason,
            int callIndex = -1,
            string callType = "unknown",
            int outputCount = 0,
            int functionOutputs = 0,
            int customOutputs = 0,
            string expectedOutputType = "unknown") =>
            new(false, reason, callIndex, callType, outputCount,
                functionOutputs, customOutputs, expectedOutputType);
    }

    private sealed record Entry(
        string CacheKey,
        string? ParentCacheKey,
        string RouteKey,
        string? ProviderId,
        string? ProviderCredentialId,
        ReplayItems SemanticItems,
        IReadOnlyList<NativeReasoningAttachment> NativeReasoning,
        IReadOnlyList<OutputToolCallProvenance> OutputToolCalls,
        ResponsesReplayBlocker? PortabilityBlocker,
        IReadOnlyList<NativeItemIdentity> NativeItemIdentities,
        int Bytes,
        DateTimeOffset LastAccessedAt,
        bool IsSyntheticCheckpoint,
        bool DisablesNativeContinuation);

    private sealed class ReplayItems
    {
        private const int CompressionThresholdBytes = 4096;
        private readonly JsonArray? _items;
        private readonly byte[]? _compressedJson;

        private ReplayItems(JsonArray? items, byte[]? compressedJson)
        {
            _items = items;
            _compressedJson = compressedJson;
        }

        internal static ReplayItems Create(JsonArray items, ReadOnlySpan<byte> json)
        {
            if (json.Length <= CompressionThresholdBytes)
                return new ReplayItems(items, null);

            using var buffer = new MemoryStream();
            using (var compressor = new BrotliStream(buffer, CompressionLevel.Fastest, leaveOpen: true))
                compressor.Write(json);
            return new ReplayItems(null, buffer.ToArray());
        }

        internal JsonArray GetItems()
        {
            if (_items is not null) return _items;
            using var compressed = new MemoryStream(_compressedJson!, writable: false);
            using var decompressor = new BrotliStream(compressed, CompressionMode.Decompress);
            return JsonNode.Parse(decompressor)?.AsArray()
                ?? throw new JsonException("The cached Responses replay items are invalid.");
        }
    }

    private sealed class CountingBufferWriter : IBufferWriter<byte>
    {
        private byte[] _buffer = new byte[4096];
        internal long BytesWritten { get; private set; }

        public void Advance(int count)
        {
            if (count < 0 || count > _buffer.Length) throw new ArgumentOutOfRangeException(nameof(count));
            BytesWritten = checked(BytesWritten + count);
        }

        public Memory<byte> GetMemory(int sizeHint = 0)
        {
            EnsureCapacity(sizeHint);
            return _buffer;
        }

        public Span<byte> GetSpan(int sizeHint = 0)
        {
            EnsureCapacity(sizeHint);
            return _buffer;
        }

        private void EnsureCapacity(int sizeHint)
        {
            if (sizeHint < 0) throw new ArgumentOutOfRangeException(nameof(sizeHint));
            var required = Math.Max(sizeHint, 1);
            if (required <= _buffer.Length) return;
            _buffer = new byte[Math.Max(required, checked(_buffer.Length * 2))];
        }
    }

    private sealed record NativeReasoningAttachment(IReadOnlyList<string> CallIds, JsonObject Item, string RouteKey);
    private sealed record OutputToolCallProvenance(string CallId, string RouteKey);
    private sealed record NativeOnlyInputItem(int InsertionIndex, JsonObject Item);
    internal sealed record NativeItemIdentity(string RouteKey, string Hash);
}

public sealed record PreparedResponsesContext(string PortableRequestJson, string UpstreamRequestJson)
{
    public ResponsesReplayBlocker? PortabilityBlocker { get; internal init; }
    public bool IsPortable => PortabilityBlocker is null;
    internal string? PreviousResponseId { get; init; }
    internal bool AllowNativeOnlyItems { get; init; }
    internal int NativeAgentMessageCount { get; init; }
    internal IReadOnlyList<ResponsesConversationReplayStore.NativeItemIdentity> NativeItemIdentities { get; init; } = [];
}




