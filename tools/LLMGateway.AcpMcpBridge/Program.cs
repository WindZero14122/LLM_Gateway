using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

var options = BridgeOptions.Parse(args);
await using var server = new McpBridgeServer(options);
await server.RunAsync();

internal sealed record BridgeOptions(string ToolsPath, Uri Endpoint, string PendingId, string CallbackToken)
{
    private const string TokenVariable = "LLMGATEWAY_ACP_BRIDGE_TOKEN";
    private static readonly Regex ToolNamePattern = new("^[A-Za-z0-9][A-Za-z0-9_.-]{0,127}$", RegexOptions.CultureInvariant);

    public static BridgeOptions Parse(string[] values)
    {
        var toolsPath = ReadOption(values, "--tools") ?? throw new ArgumentException("Missing --tools.");
        var endpointText = ReadOption(values, "--endpoint") ?? throw new ArgumentException("Missing --endpoint.");
        var pendingId = ReadOption(values, "--pending") ?? throw new ArgumentException("Missing --pending.");
        var token = Environment.GetEnvironmentVariable(TokenVariable);
        if (string.IsNullOrWhiteSpace(token) || token.Length is < 32 or > 1024)
            throw new ArgumentException($"Environment variable {TokenVariable} must contain a callback token.");
        if (!Path.IsPathFullyQualified(toolsPath) || !File.Exists(toolsPath))
            throw new ArgumentException("--tools must name an existing absolute file.");
        if (!Uri.TryCreate(endpointText, UriKind.Absolute, out var endpoint) || endpoint.Scheme != Uri.UriSchemeHttp || !IsLoopbackHost(endpoint.Host) || endpoint.Port == 0 || endpoint.UserInfo.Length != 0 || endpoint.Query.Length != 0 || endpoint.Fragment.Length != 0)
            throw new ArgumentException("--endpoint must be a complete loopback HTTP URL without credentials, query, or fragment.");
        if (pendingId.Length is < 1 or > 256 || pendingId.Any(char.IsControl))
            throw new ArgumentException("--pending is invalid.");
        ValidateTools(toolsPath);
        return new BridgeOptions(toolsPath, endpoint, pendingId, token);
    }

    public static void ValidateTools(string path)
    {
        try
        {
            var info = new FileInfo(path);
            if (info.Length is <= 0 or > 1024 * 1024) throw new InvalidDataException();
            using var document = JsonDocument.Parse(File.ReadAllText(path));
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Array || root.GetArrayLength() is < 1 or > 128) throw new InvalidDataException();
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var tool in root.EnumerateArray())
            {
                if (tool.ValueKind != JsonValueKind.Object || !tool.TryGetProperty("name", out var nameElement) || nameElement.ValueKind != JsonValueKind.String) throw new InvalidDataException();
                var name = nameElement.GetString();
                if (name is null || !ToolNamePattern.IsMatch(name) || !names.Add(name)) throw new InvalidDataException();
                if (!tool.TryGetProperty("inputSchema", out var schema) || schema.ValueKind != JsonValueKind.Object) throw new InvalidDataException();
            }
        }
        catch (Exception error) when (error is JsonException or IOException or UnauthorizedAccessException or InvalidDataException)
        {
            throw new ArgumentException("--tools must contain a bounded MCP tools array.", error);
        }
    }

    private static bool IsLoopbackHost(string host) =>
        host.Equals("localhost", StringComparison.OrdinalIgnoreCase) || IPAddress.TryParse(host.Trim('[', ']'), out var address) && IPAddress.IsLoopback(address);

    private static string? ReadOption(string[] values, string name)
    {
        for (var i = 0; i < values.Length; i++)
        {
            if (values[i] != name) continue;
            if (i + 1 >= values.Length || string.IsNullOrWhiteSpace(values[i + 1])) return null;
            return values[i + 1];
        }
        return null;
    }
}

internal sealed class McpBridgeServer : IAsyncDisposable
{
    private const int MaxLineCharacters = 2 * 1024 * 1024;
    private const int MaxResponseBytes = 2 * 1024 * 1024;
    private static readonly HashSet<string> SupportedProtocolVersions = ["2024-11-05", "2025-03-26", "2025-06-18"];
    private readonly BridgeOptions _options;
    private readonly JsonArray _tools;
    private readonly HashSet<string> _toolNames;
    private readonly HttpClient _http;

    public McpBridgeServer(BridgeOptions options)
    {
        _options = options;
        _tools = JsonNode.Parse(File.ReadAllText(options.ToolsPath))!.AsArray();
        _toolNames = _tools.Select(tool => tool!["name"]!.GetValue<string>()).ToHashSet(StringComparer.Ordinal);
        _http = new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false, UseProxy = false }) { Timeout = TimeSpan.FromSeconds(90), MaxResponseContentBufferSize = MaxResponseBytes };
    }

    public async Task RunAsync(CancellationToken cancellationToken = default)
    {
        using var reader = new StreamReader(Console.OpenStandardInput(), new UTF8Encoding(false), detectEncodingFromByteOrderMarks: false, bufferSize: 4096, leaveOpen: true);
        await using var writer = new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false), bufferSize: 4096, leaveOpen: true) { AutoFlush = true };
        while (await ReadBoundedLineAsync(reader, cancellationToken) is { } line)
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            JsonDocument request;
            try { request = JsonDocument.Parse(line); }
            catch (JsonException) { await WriteErrorAsync(writer, null, -32700, "Parse error", cancellationToken); continue; }
            using (request)
            {
                var root = request.RootElement;
                if (root.ValueKind != JsonValueKind.Object || !TryCopyId(root, out var id))
                {
                    await WriteErrorAsync(writer, null, -32600, "Invalid Request", cancellationToken);
                    continue;
                }
                if (!root.TryGetProperty("jsonrpc", out var version) || version.ValueKind != JsonValueKind.String || version.GetString() != "2.0" || !root.TryGetProperty("method", out var methodElement) || methodElement.ValueKind != JsonValueKind.String)
                {
                    await WriteErrorAsync(writer, id, -32600, "Invalid Request", cancellationToken);
                    continue;
                }
                var method = methodElement.GetString();
                if (id.ValueKind == JsonValueKind.Null)
                {
                    await HandleNotificationAsync(method, cancellationToken);
                    continue;
                }
                try
                {
                    object? result = method switch
                    {
                        "initialize" => Initialize(root),
                        "ping" => new { },
                        "tools/list" => new { tools = _tools.DeepClone() },
                        "tools/call" => await CallAsync(root),
                        _ => null
                    };
                    if (result is null) await WriteErrorAsync(writer, id, -32601, "Method not found", cancellationToken);
                    else await WriteResultAsync(writer, id, result, cancellationToken);
                }
                catch (McpInvalidParamsException error)
                {
                    await WriteErrorAsync(writer, id, -32602, error.Message, cancellationToken);
                }
                catch (McpToolFailureException error)
                {
                    await WriteResultAsync(writer, id, new { content = new[] { new { type = "text", text = error.Message } }, isError = true }, cancellationToken);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { break; }
                catch (Exception)
                {
                    // Keep protocol details and callback configuration out of the agent transcript.
                    await WriteResultAsync(writer, id, new { content = new[] { new { type = "text", text = "The gateway tool callback failed." } }, isError = true }, cancellationToken);
                }
            }
        }
    }

    private object Initialize(JsonElement root)
    {
        var requested = root.TryGetProperty("params", out var parameters) && parameters.ValueKind == JsonValueKind.Object && parameters.TryGetProperty("protocolVersion", out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;
        var protocol = requested is not null && SupportedProtocolVersions.Contains(requested) ? requested : "2025-06-18";
        return new { protocolVersion = protocol, capabilities = new { tools = new { listChanged = false } }, serverInfo = new { name = "LLMGateway ACP bridge", version = "1.0.0" } };
    }

    private async Task<object> CallAsync(JsonElement root)
    {
        if (!root.TryGetProperty("params", out var parameters) || parameters.ValueKind != JsonValueKind.Object)
            throw new McpInvalidParamsException("tools/call requires an object.");
        if (!parameters.TryGetProperty("name", out var nameElement) || nameElement.ValueKind != JsonValueKind.String)
            throw new McpInvalidParamsException("tools/call requires a tool name.");
        var name = nameElement.GetString();
        if (name is null || !_toolNames.Contains(name))
            throw new McpInvalidParamsException("The requested tool is not declared by this session.");
        JsonElement arguments;
        if (parameters.TryGetProperty("arguments", out arguments))
        {
            if (arguments.ValueKind != JsonValueKind.Object) throw new McpInvalidParamsException("Tool arguments must be an object.");
        }
        else arguments = JsonDocument.Parse("{}").RootElement.Clone();
        if (arguments.GetRawText().Length > 1024 * 1024) throw new McpInvalidParamsException("Tool arguments exceed their limit.");

        using var request = new HttpRequestMessage(HttpMethod.Post, _options.Endpoint);
        request.Headers.TryAddWithoutValidation("X-Acp-Bridge-Token", _options.CallbackToken);
        request.Content = new StringContent(new JsonObject
        {
            ["pendingId"] = _options.PendingId,
            ["toolName"] = name,
            ["arguments"] = JsonNode.Parse(arguments.GetRawText())
        }.ToJsonString(), Encoding.UTF8, "application/json");
        using var response = await _http.SendAsync(request);
        if (!response.IsSuccessStatusCode) throw new McpToolFailureException("The downstream gateway rejected the tool call.");
        if (response.Content.Headers.ContentLength is > MaxResponseBytes) throw new McpToolFailureException("The downstream gateway returned an oversized tool result.");
        var text = await response.Content.ReadAsStringAsync();
        if (Encoding.UTF8.GetByteCount(text) > MaxResponseBytes) throw new McpToolFailureException("The downstream gateway returned an oversized tool result.");
        try
        {
            using var document = JsonDocument.Parse(text);
            var result = document.RootElement;
            if (result.ValueKind != JsonValueKind.Object || !result.TryGetProperty("content", out var content) || content.ValueKind != JsonValueKind.Array)
                throw new McpToolFailureException("The downstream gateway returned an invalid tool result.");
            if (result.TryGetProperty("isError", out var isError) && isError.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                throw new McpToolFailureException("The downstream gateway returned an invalid tool result.");
            return result.Clone();
        }
        catch (JsonException) { throw new McpToolFailureException("The downstream gateway returned an invalid tool result."); }
    }

    private static Task HandleNotificationAsync(string? method, CancellationToken cancellationToken)
        => Task.CompletedTask;

    private static async Task<string?> ReadBoundedLineAsync(StreamReader reader, CancellationToken cancellationToken)
    {
        var line = new StringBuilder();
        var buffer = new char[1];
        while (await reader.ReadAsync(buffer.AsMemory(), cancellationToken) != 0)
        {
            if (buffer[0] == '\n') return line.ToString().TrimEnd('\r');
            if (line.Length >= MaxLineCharacters) throw new InvalidDataException("MCP request line exceeds its limit.");
            line.Append(buffer[0]);
        }
        return line.Length == 0 ? null : throw new InvalidDataException("MCP request ended without a newline.");
    }

    private static bool TryCopyId(JsonElement root, out JsonElement id)
    {
        id = default;
        if (!root.TryGetProperty("id", out var element)) return true;
        if (element.ValueKind is not (JsonValueKind.String or JsonValueKind.Number or JsonValueKind.Null)) return false;
        id = element.Clone();
        return true;
    }

    private static async Task WriteResultAsync(StreamWriter writer, JsonElement id, object? result, CancellationToken cancellationToken)
    {
        var response = new JsonObject { ["jsonrpc"] = "2.0", ["id"] = JsonNode.Parse(id.GetRawText()), ["result"] = JsonSerializer.SerializeToNode(result) };
        await writer.WriteLineAsync(response.ToJsonString().AsMemory(), cancellationToken);
    }

    private static async Task WriteErrorAsync(StreamWriter writer, JsonElement? id, int code, string message, CancellationToken cancellationToken)
    {
        var response = new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id is { } value && value.ValueKind != JsonValueKind.Undefined ? JsonNode.Parse(value.GetRawText()) : null, ["error"] = new JsonObject { ["code"] = code, ["message"] = message } };
        await writer.WriteLineAsync(response.ToJsonString().AsMemory(), cancellationToken);
    }

    public ValueTask DisposeAsync()
    {
        _http.Dispose();
        return ValueTask.CompletedTask;
    }
}

internal sealed class McpInvalidParamsException(string message) : Exception(message);
internal sealed class McpToolFailureException(string message) : Exception(message);

