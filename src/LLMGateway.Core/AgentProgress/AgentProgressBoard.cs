using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization;

namespace LLMGateway.Core.AgentProgress;

public enum AgentProgressCategory { Other, Gateway, Drive, Enhance }
public enum AgentProgressRole { Coordinator, Frontend, BackendAnalysis, BackendImplementation, Reviewer, Test }
public enum AgentProgressStage { Working, Checking, Blocked }
public enum AgentProgressModel { Unknown, Inherited, Gpt63Astra, Gpt62Sol }
public enum AgentProgressEffort { Unknown, Inherited, Low, Medium, High, XHigh }
public enum AgentProgressAction { Start, Update, Finish }
public enum AgentProgressResult { Applied, Duplicate, Disabled, Invalid, Conflict, Capacity, Unavailable }

public sealed record AgentProgressCommand(AgentProgressAction Action, Guid Id, int Sequence,
    Guid? ParentId = null, AgentProgressCategory? Category = null, AgentProgressRole? Role = null,
    AgentProgressStage? Stage = null, string? Label = null,
    AgentProgressModel? RequestedModel = null, AgentProgressEffort? RequestedEffort = null,
    Guid? ChildCloseCapability = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? RequestedModelId = null);

public sealed record AgentProgressItem(Guid Id, Guid? ParentId, AgentProgressCategory Category,
    AgentProgressRole Role, AgentProgressStage Stage, DateTimeOffset StartedAtUtc,
    DateTimeOffset UpdatedAtUtc, bool IsStale, string? Label, AgentProgressModel RequestedModel,
    AgentProgressEffort RequestedEffort, string? RequestedModelId = null);

public sealed record AgentProgressSnapshot(bool Enabled, long Revision, DateTimeOffset CapturedAtUtc,
    IReadOnlyList<AgentProgressItem> Items);

/// <summary>One process-local, private board. The transport authorizes the local OS account;
/// the store additionally partitions reporter ownership and never retains arbitrary text.</summary>
public sealed class AgentProgressBoard(TimeProvider? timeProvider = null)
{
    private const int MaxActive = 32;
    private const int MaxTracked = 128;
    private static readonly TimeSpan StaleAfter = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan ExpireAfter = TimeSpan.FromMinutes(15);
    private static readonly TimeSpan ChildCapabilityLifetime = TimeSpan.FromMinutes(30);
    private static readonly TimeSpan RememberClosedFor = TimeSpan.FromMinutes(15);
    private readonly TimeProvider _time = timeProvider ?? TimeProvider.System;
    private readonly object _gate = new();
    private readonly Dictionary<Guid, Entry> _entries = [];
    private bool _enabled;
    private long _revision;

    public void SetEnabled(bool enabled)
    {
        lock (_gate)
        {
            if (_enabled == enabled) return;
            _enabled = enabled;
            _entries.Clear();
            _revision++;
        }
    }

    public AgentProgressSnapshot Snapshot()
    {
        lock (_gate)
        {
            var timestamp = _time.GetTimestamp();
            Reap(timestamp);
            return new(_enabled, _revision, _time.GetUtcNow(), _entries.Values
                .Where(entry => entry.Item is not null)
                .Select(entry => entry.Item! with { IsStale = _time.GetElapsedTime(entry.Stamp, timestamp) >= StaleAfter })
                .OrderBy(item => item.StartedAtUtc).ThenBy(item => item.Id).ToArray());
        }
    }

    public AgentProgressResult Apply(Guid reporterOwner, AgentProgressCommand command)
    {
        if (reporterOwner == Guid.Empty || !IsValid(command)) return AgentProgressResult.Invalid;
        lock (_gate)
        {
            if (!_enabled) return AgentProgressResult.Disabled;
            var stamp = _time.GetTimestamp();
            Reap(stamp);
            _entries.TryGetValue(command.Id, out var entry);
            if (entry is not null)
            {
                if (entry.Owner != reporterOwner) return AgentProgressResult.Conflict;
                if (entry.Last == command && (entry.Item is not null || command.Action == AgentProgressAction.Finish))
                    return AgentProgressResult.Duplicate;
                if (entry.Item is null || command.Action == AgentProgressAction.Start ||
                    command.Sequence <= entry.Last.Sequence)
                    return AgentProgressResult.Conflict;
                if (command.Action == AgentProgressAction.Finish)
                {
                    _entries[command.Id] = new(reporterOwner, command, null, stamp, entry.ChildCloseCapability, CapabilityIssuedAt: entry.CapabilityIssuedAt);
                    foreach (var (id, child) in _entries.ToArray())
                    {
                        if (child.Item?.ParentId == command.Id)
                            _entries[id] = child with { Item = null, Stamp = stamp };
                    }
                }
                else
                {
                    _entries[command.Id] = new(reporterOwner, command,
                        entry.Item with { Stage = command.Stage!.Value, UpdatedAtUtc = _time.GetUtcNow() }, stamp, entry.ChildCloseCapability, CapabilityIssuedAt: entry.CapabilityIssuedAt);
                }
            }
            else
            {
                if (command.Action != AgentProgressAction.Start) return AgentProgressResult.Conflict;
                if (command.ParentId is { } parent &&
                    (!_entries.TryGetValue(parent, out var parentEntry) || parentEntry.Owner != reporterOwner ||
                     parentEntry.Item is null || parentEntry.Item.ParentId is not null))
                    return AgentProgressResult.Conflict;
                if (command.ChildCloseCapability is { } capability &&
                    _entries.Values.Any(entry => entry.ChildCloseCapability == capability))
                    return AgentProgressResult.Conflict;
                if (_entries.Count >= MaxTracked || _entries.Values.Count(value => value.Item is not null) >= MaxActive)
                    return AgentProgressResult.Capacity;
                var now = _time.GetUtcNow();
                _entries.Add(command.Id, new(reporterOwner, command,
                    new(command.Id, command.ParentId, command.Category!.Value, command.Role!.Value,
                        command.Stage!.Value, now, now, false, command.Label,
                        command.RequestedModel ?? AgentProgressModel.Unknown,
                        command.RequestedEffort ?? AgentProgressEffort.Unknown,
                        AgentProgressModelId.Normalize(command.RequestedModelId)), stamp, command.ChildCloseCapability, CapabilityIssuedAt: stamp));
            }
            _revision++;
            return AgentProgressResult.Applied;
        }
    }

    public AgentProgressResult FinishChild(Guid id, Guid capability)
    {
        if (id == Guid.Empty || capability == Guid.Empty) return AgentProgressResult.Invalid;
        lock (_gate)
        {
            if (!_enabled) return AgentProgressResult.Disabled;
            var stamp = _time.GetTimestamp();
            Reap(stamp);
            if (!_entries.TryGetValue(id, out var entry) || entry.ChildCloseCapability is not { } expected ||
                _time.GetElapsedTime(entry.CapabilityIssuedAt, stamp) >= ChildCapabilityLifetime ||
                !SameCapability(capability, expected))
                return AgentProgressResult.Conflict;
            if (entry.FinishedByChild) return AgentProgressResult.Duplicate;
            if (entry.Item?.ParentId is null) return AgentProgressResult.Conflict;
            _entries[id] = entry with { Item = null, Stamp = stamp, FinishedByChild = true };
            _revision++;
            return AgentProgressResult.Applied;
        }
    }

    private static bool SameCapability(Guid supplied, Guid expected)
    {
        Span<byte> left = stackalloc byte[16], right = stackalloc byte[16];
        supplied.TryWriteBytes(left);
        expected.TryWriteBytes(right);
        return CryptographicOperations.FixedTimeEquals(left, right);
    }

    private void Reap(long now)
    {
        foreach (var (id, entry) in _entries.ToArray())
        {
            var age = _time.GetElapsedTime(entry.Stamp, now);
            if (entry.Item is not null && age >= ExpireAfter)
            {
                _entries[id] = entry with { Item = null, Stamp = now };
                foreach (var (childId, child) in _entries.ToArray())
                    if (child.Item?.ParentId == id)
                        _entries[childId] = child with { Item = null, Stamp = now };
                _revision++;
            }
            else if (entry.Item is null && age >= RememberClosedFor)
            {
                _entries.Remove(id);
            }
        }
    }

    private static bool IsValid(AgentProgressCommand c) =>
        c.Id != Guid.Empty && c.ParentId != Guid.Empty && c.ParentId != c.Id && c.Sequence > 0 &&
        (c.Stage is not { } stage || Enum.IsDefined(stage)) &&
        (c.Action switch
        {
            AgentProgressAction.Start => c.Sequence == 1 && c.Category is { } category && Enum.IsDefined(category)
                && c.Role is { } role && Enum.IsDefined(role) && c.Stage is not null
                && IsSafeLabel(c.Label) && (c.RequestedModel is not { } model || Enum.IsDefined(model))
                && (c.RequestedModelId is null || (c.RequestedModel is null or AgentProgressModel.Unknown)
                    && AgentProgressModelId.Normalize(c.RequestedModelId) is not null)
                && (c.RequestedEffort is not { } effort || Enum.IsDefined(effort))
                && (c.ChildCloseCapability is null || c.ParentId is not null && c.ChildCloseCapability != Guid.Empty),
            AgentProgressAction.Update => c.ParentId is null && c.Category is null && c.Role is null && c.Stage is not null && NoDispatchDetails(c),
            AgentProgressAction.Finish => c.ParentId is null && c.Category is null && c.Role is null && c.Stage is null && NoDispatchDetails(c),
            _ => false
        });

    private static bool NoDispatchDetails(AgentProgressCommand command) =>
        command.Label is null && command.RequestedModel is null && command.RequestedEffort is null
        && command.ChildCloseCapability is null && command.RequestedModelId is null;

    // Allow displayable words/short tags rather than path, command, URL, control or bidi syntax.
    private static bool IsSafeLabel(string? label)
    {
        if (label is null) return true;
        if (label.Length is < 1 or > 64 || label != label.Trim()) return false;

        // Allow a decimal version separator, but not a series of dotted components.
        int dot = label.IndexOf('.');
        if (dot >= 0 &&
            (dot == 0 || dot == label.Length - 1 || dot != label.LastIndexOf('.') ||
             !char.IsAsciiDigit(label[dot - 1]) || !char.IsAsciiDigit(label[dot + 1])))
            return false;

        int count = 0;
        bool word = false;
        foreach (var rune in label.EnumerateRunes())
        {
            if (++count > 48) return false;
            if (Rune.IsLetterOrDigit(rune)) { word = true; continue; }
            if (Rune.GetUnicodeCategory(rune) is UnicodeCategory.NonSpacingMark or UnicodeCategory.SpacingCombiningMark)
                continue;
            if (rune.Value is not (' ' or '-' or '_' or '(' or ')' or '（' or '）' or '·' or '#' or '.'))
                return false;
        }
        return word;
    }

    private sealed record Entry(Guid Owner, AgentProgressCommand Last, AgentProgressItem? Item, long Stamp,
        Guid? ChildCloseCapability = null, bool FinishedByChild = false, long CapabilityIssuedAt = 0);
}
