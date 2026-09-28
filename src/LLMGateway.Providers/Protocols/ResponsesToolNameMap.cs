using System.Text.Json;

namespace LLMGateway.Providers.Protocols;

/// <summary>Request-scoped names for Responses tools represented as Chat functions.</summary>
public sealed class ResponsesToolNameMap
{
    public sealed record Tool(string? Namespace, string Name, bool IsCustom, string ChatName);

    private readonly Dictionary<string, Tool> _byChatName = new(StringComparer.Ordinal);
    private readonly Dictionary<(string? Namespace, string Name, bool IsCustom), Tool> _byIdentity = new();

    public IEnumerable<Tool> Tools => _byChatName.Values;

    public Tool Add(string? toolNamespace, string name, bool isCustom)
    {
        var key = (toolNamespace, name, isCustom);
        if (_byIdentity.TryGetValue(key, out var existing)) return existing;

        // Keep plain Responses function names when possible. Namespaced and
        // freeform tools need an alias accepted by Chat's function-name grammar.
        var preferred = toolNamespace is null && !isCustom && IsChatName(name) ? name : null;
        var chatName = preferred is not null && !_byChatName.ContainsKey(preferred)
            ? preferred
            : NextAlias();
        var tool = new Tool(toolNamespace, name, isCustom, chatName);
        _byIdentity.Add(key, tool);
        _byChatName.Add(chatName, tool);
        return tool;
    }

    public Tool? Find(string? toolNamespace, string name, bool isCustom)
        => _byIdentity.GetValueOrDefault((toolNamespace, name, isCustom));

    public Tool? Resolve(string chatName) => _byChatName.GetValueOrDefault(chatName);

    private string NextAlias()
    {
        var index = _byChatName.Count;
        while (_byChatName.ContainsKey($"gateway_tool_{index}")) index++;
        return $"gateway_tool_{index}";
    }

    private static bool IsChatName(string name) =>
        name.Length is > 0 and <= 64 && name.All(static character =>
            character is >= 'a' and <= 'z' or >= 'A' and <= 'Z' or >= '0' and <= '9' or '_' or '-');

    public static string ReadName(JsonElement item)
    {
        if (item.TryGetProperty("name", out var name) && name.ValueKind == JsonValueKind.String &&
            !string.IsNullOrWhiteSpace(name.GetString())) return name.GetString()!;
        // Accept a Chat-shaped function declaration too. Some downstream
        // clients reuse it when calling /responses.
        if (item.TryGetProperty("function", out var function) && function.ValueKind == JsonValueKind.Object &&
            function.TryGetProperty("name", out name) && name.ValueKind == JsonValueKind.String &&
            !string.IsNullOrWhiteSpace(name.GetString())) return name.GetString()!;
        throw new ProtocolAdapterException("invalid_protocol_parameter", "The name field must be a non-empty string.", "name");
    }
}
