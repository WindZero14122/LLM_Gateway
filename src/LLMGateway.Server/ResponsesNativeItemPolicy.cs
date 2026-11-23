using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using LLMGateway.Core;
using LLMGateway.Providers.Protocols;

namespace LLMGateway.Server;

internal static class ResponsesNativeItemPolicy
{
    internal static bool IsNativeTool(string? type)
        => ResponsesReplayItemPolicy.IsToolSearchItem(type) || type is
            "agent_message" or "shell_call" or "shell_call_output" or "apply_patch_call" or "apply_patch_call_output" or
            "computer_call" or "computer_call_output" or "mcp_call" or "mcp_list_tools" or
            "mcp_approval_request" or "mcp_approval_response" or "file_search_call" or
            "code_interpreter_call" or "image_generation_call" or "web_search_call" or
            "local_shell_call" or "local_shell_call_output";

    internal static bool RequiresNativeReplay(JsonElement item)
    {
        var type = ReadString(item, "type");
        if (type == "agent_message") return ResponsesAgentMessagePortability.HasEncryptedContent(item);
        if (ResponsesReplayItemPolicy.IsToolSearchItem(type))
            return type!.Equals("tool_search_output", StringComparison.OrdinalIgnoreCase) &&
                   item.TryGetProperty("tools", out var tools) && tools.ValueKind == JsonValueKind.Array && tools.GetArrayLength() > 0;
        return IsNativeTool(type) && type is not ("web_search_call" or "local_shell_call" or "local_shell_call_output");
    }

    internal static bool IsReplayOnlyDroppable(JsonElement item)
    {
        var type = ReadString(item, "type");
        return type is not null &&
            (type.Equals("item_reference", StringComparison.OrdinalIgnoreCase) ||
             type.Equals("web_search_call", StringComparison.OrdinalIgnoreCase) ||
             type.Equals("local_shell_call", StringComparison.OrdinalIgnoreCase) ||
             type.Equals("local_shell_call_output", StringComparison.OrdinalIgnoreCase));
    }

    // This validates the representation we forward, not whether the model supports a tool.
    // Native tool execution remains entirely with the client/upstream.
    internal static void Validate(JsonElement item, string parameter)
    {
        var type = ReadString(item, "type");
        if (type == "agent_message")
        {
            _ = ResponsesAgentMessagePortability.TryCreatePortable(item, parameter);
            return;
        }
        bool Has(string name, JsonValueKind kind) => item.TryGetProperty(name, out var value) && value.ValueKind == kind;
        bool Text(string name) => !string.IsNullOrWhiteSpace(ReadString(item, name));
        var valid = type switch
        {
            "shell_call" => Text("call_id") && Has("action", JsonValueKind.Object) &&
                item.GetProperty("action").TryGetProperty("commands", out var commands) && commands.ValueKind == JsonValueKind.Array &&
                commands.GetArrayLength() > 0 && commands.EnumerateArray().All(command => command.ValueKind == JsonValueKind.String),
            "shell_call_output" => Text("call_id") && Has("output", JsonValueKind.Array) &&
                item.GetProperty("output").EnumerateArray().All(output => output.ValueKind == JsonValueKind.Object &&
                    output.TryGetProperty("stdout", out var stdout) && stdout.ValueKind == JsonValueKind.String &&
                    output.TryGetProperty("stderr", out var stderr) && stderr.ValueKind == JsonValueKind.String &&
                    output.TryGetProperty("outcome", out var outcome) && outcome.ValueKind == JsonValueKind.Object),
            "apply_patch_call" => Text("call_id") && Has("operation", JsonValueKind.Object) && ValidPatch(item.GetProperty("operation")),
            "apply_patch_call_output" => Text("call_id") && ReadString(item, "status") is "completed" or "failed",
            "computer_call" => Text("call_id") && (Has("action", JsonValueKind.Object) || Has("actions", JsonValueKind.Array)),
            "computer_call_output" => Text("call_id") && Has("output", JsonValueKind.Object),
            "mcp_call" => Text("id") && Text("name") && Text("server_label") && Has("arguments", JsonValueKind.String),
            "mcp_list_tools" => Text("id") && Text("server_label") && Has("tools", JsonValueKind.Array),
            "mcp_approval_request" => Text("id") && Text("name") && Text("server_label") && Has("arguments", JsonValueKind.String),
            "mcp_approval_response" => Text("approval_request_id") &&
                item.TryGetProperty("approve", out var approve) && approve.ValueKind is JsonValueKind.True or JsonValueKind.False,
            "file_search_call" => Text("id") && Has("queries", JsonValueKind.Array),
            "code_interpreter_call" => Text("id") && Text("container_id"),
            "image_generation_call" => Text("id"),
            _ when ResponsesReplayItemPolicy.IsToolSearchItem(type) =>
                !type!.Equals("tool_search_output", StringComparison.OrdinalIgnoreCase) || Has("tools", JsonValueKind.Array),
            "web_search_call" or "local_shell_call" or "local_shell_call_output" => true,
            _ => false
        };
        if (!valid || item.TryGetProperty("encrypted_content", out var encrypted) && encrypted.ValueKind != JsonValueKind.Null)
            throw new ProtocolAdapterException("invalid_native_input_item",
                $"The native Responses item '{DescribeType(type)}' at {parameter} is malformed or contains unsupported opaque state.", parameter);
    }

    private static bool ValidPatch(JsonElement operation)
        => !string.IsNullOrWhiteSpace(ReadString(operation, "path")) && (ReadString(operation, "type") switch
        {
            "delete_file" => true,
            "create_file" or "update_file" => operation.TryGetProperty("diff", out var diff) && diff.ValueKind == JsonValueKind.String,
            _ => false
        });

    internal static IEnumerable<string> IdentityHashes(JsonElement item)
    {
        var type = ReadString(item, "type");
        if (!IsNativeTool(type)) yield break;
        // Plain agent messages are portable text, even when they carry an ID
        // observed on another route. Validate before excluding their identity.
        if (type == "agent_message" &&
            ResponsesAgentMessagePortability.TryCreatePortable(item, "input") is not null)
            yield break;
        type = type!.ToLowerInvariant();
        if (ReadString(item, "id") is { Length: > 0 } id)
            yield return Hash("item:" + type + ":" + id);
        if (type == "agent_message" && item.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.Array)
        {
            foreach (var block in content.EnumerateArray())
                if (block.ValueKind == JsonValueKind.Object && ReadString(block, "encrypted_content") is { Length: > 0 } encrypted)
                    yield return Hash("agent:" + ReadString(item, "author") + ":" + ReadString(item, "recipient") + ":" + encrypted);
        }
        if (ReadString(item, "call_id") is { Length: > 0 } callId)
            yield return Hash("call:" + (ResponsesReplayItemPolicy.IsToolSearchItem(type)
                ? "tool_search" : type.Replace("_output", "", StringComparison.Ordinal)) + ":" + callId);
        if (ReadString(item, "approval_request_id") is { Length: > 0 } approvalId)
            yield return Hash("item:mcp_approval_request:" + approvalId);
    }

    internal static string DescribeType(string? type)
        => IsNativeTool(type) || type is "message" or "reasoning" or "function_call" or "function_call_output" or
            "custom_tool_call" or "custom_tool_call_output" or "item_reference" or "compaction" or "configuration_update" or
            "compaction_summary" or "compaction_trigger" or "additional_tools"
            ? type!.ToLowerInvariant() : "unrecognized";

    private static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
    private static string? ReadString(JsonElement item, string property)
        => item.ValueKind == JsonValueKind.Object && item.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() : null;
}

public sealed record ResponsesReplayBlocker(string ItemType, string Parameter)
{
    internal ProtocolAdapterException ToException() => ItemType == "agent_message"
        ? ResponsesAgentMessagePortability.OpaqueMessageNotPortable(Parameter)
        : new("native_item_not_portable",
        $"Responses item '{ItemType}' at {Parameter} requires its source route and cannot be replayed on the selected route. Continue on the source model.",
        Parameter, ItemType);
}
