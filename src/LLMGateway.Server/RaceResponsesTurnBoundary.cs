using System.Text.Json.Nodes;

namespace LLMGateway.Server;

// Passed out of band so a Chat Completions candidate cannot supply a Codex turn boundary.
internal sealed class RaceResponsesTurnBoundary
{
    private int _value;

    internal bool? EndTurn
    {
        get => Volatile.Read(ref _value) switch { 1 => false, 2 => true, _ => null };
        set => Volatile.Write(ref _value, value switch { false => 1, true => 2, _ => 0 });
    }

    internal string Apply(string payload, bool streaming)
    {
        if (EndTurn is not { } endTurn) return payload;
        var root = JsonNode.Parse(payload)!.AsObject();
        var response = streaming ? root["response"]!.AsObject() : root;
        if (response["status"]?.GetValue<string>() != "completed") return payload;
        response["end_turn"] = endTurn;
        return root.ToJsonString();
    }
}
