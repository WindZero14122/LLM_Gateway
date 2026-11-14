// Deterministic local ACP peer for transport/API tests. No network, credentials or file operations.
using System.Text.Json;
var mode = args.FirstOrDefault() ?? "ok";
var trace = Environment.GetEnvironmentVariable("LLMGATEWAY_ACP_TEST_TRACE");
async Task Send(object message) { await Console.Out.WriteLineAsync(JsonSerializer.Serialize(message)); await Console.Out.FlushAsync(); }
async Task Update(string type, object content) => await Send(new { jsonrpc = "2.0", method = "session/update", @params = new { sessionId = "test-session", update = new { sessionUpdate = type, content } } });
while (await Console.In.ReadLineAsync() is { } line)
{
    using var document = JsonDocument.Parse(line);
    var root = document.RootElement;
    if (!root.TryGetProperty("method", out var method)) continue;
    if (!root.TryGetProperty("id", out var id)) { if (method.GetString() == "session/cancel") return; continue; }
    var requestId = id.Clone();
    if (!string.IsNullOrWhiteSpace(trace)) await File.AppendAllTextAsync(trace, method.GetString() + Environment.NewLine);
    object result = new { };
    switch (method.GetString())
    {
        case "initialize": result = new { protocolVersion = mode == "v2" ? 2 : 1 }; break;
        case "authenticate": result = new { }; break;
        case "session/new":
            if (mode == "auth") { await Send(new { jsonrpc = "2.0", id = requestId, error = new { code = -32000, message = "secret should never escape" } }); continue; }
            if (mode == "catalog-empty") { result = new { sessionId = "test-session", models = new { availableModels = Array.Empty<object>() } }; break; }
            if (mode == "catalog-duplicates") { result = new { sessionId = "test-session", models = new { availableModels = new[] { new { modelId = "alpha", name = "Alpha" }, new { modelId = "ALPHA", name = "Duplicate" }, new { modelId = "", name = "Empty" } } }, configOptions = new[] { new { id = "model", category = "model", currentValue = "alpha", options = new[] { new { value = "alpha", name = "Duplicate Alpha" }, new { value = "beta", name = "Beta" } } } } }; break; }
            if (mode == "config") { result = new { sessionId = "test-session", configOptions = new[] { new { id = "model", category = "model", currentValue = "default", options = new[] { new { value = "test-model", name = "Test model" } } } } }; break; }
            result = new { sessionId = "test-session", models = new { availableModels = new[] { new { modelId = "test-model", name = "Test" } } } }; break;
        case "session/set_model": break;
        case "session/set_config_option": result = new { configOptions = new[] { new { id = "model", currentValue = "test-model" } } }; break;
        case "session/prompt":
            await Update("agent_thought_chunk", new { type = "text", text = "PRIVATE_THOUGHT" });
            await Update("agent_message_chunk", new { type = "text", text = "ACP_" });
            if (mode == "eof") return;
            if (mode == "hang") { await Task.Delay(Timeout.Infinite); return; }
            if (mode == "tool") { await Update("tool_call", new { type = "text", text = "unexpected tool" }); continue; }
            if (mode == "permission")
            {
                await Send(new { jsonrpc = "2.0", id = 900, method = "session/request_permission", @params = new { sessionId = "test-session", options = Array.Empty<object>() } });
                using var answer = JsonDocument.Parse((await Console.In.ReadLineAsync())!);
                if (answer.RootElement.GetProperty("result").GetProperty("outcome").GetProperty("outcome").GetString() != "cancelled") return;
            }
            await Update("agent_message_chunk", new { type = "text", text = "OK" });
            result = new { stopReason = mode == "cancelled" ? "cancelled" : "end_turn", usage = new { input_tokens = 10, output_tokens = 2, total_tokens = 12 } }; break;
    }
    await Send(new { jsonrpc = "2.0", id = requestId, result });
}
