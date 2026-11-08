using System.Diagnostics;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using LLMGateway.Core;
using LLMGateway.Core.Usage;
using LLMGateway.Providers.WorkBuddy;
using Microsoft.Extensions.Logging;

namespace LLMGateway.Server.OAuth;

public sealed record WorkBuddyChatCompletionResult(
    int StatusCode,
    bool IsSuccessStatusCode,
    UsageTokens Tokens,
    long? TimeToFirstMeaningfulOutputMilliseconds,
    string? Body,
    string? OAuthAccountScopeKey = null,
    string? FailureReason = null);

public interface IWorkBuddyChatStreamBridge
{
    string Body { get; }
    bool HasError { get; }
    Task StartAsync(HttpContext context, CancellationToken cancellationToken);
    Task WriteChatChunkAsync(string chunk, CancellationToken cancellationToken);
    Task CompleteAsync(CancellationToken cancellationToken);
}

public sealed class WorkBuddyChatCompletionsAdapter(
    IHttpClientFactory httpClientFactory,
    WorkBuddyOAuthAccountResolver accountResolver,
    WorkBuddyOAuthOptions options,
    ILogger<WorkBuddyChatCompletionsAdapter>? logger = null)
{
    private readonly IHttpClientFactory _httpClientFactory = httpClientFactory ?? throw new ArgumentNullException(nameof(httpClientFactory));
    private readonly WorkBuddyOAuthAccountResolver _accountResolver = accountResolver ?? throw new ArgumentNullException(nameof(accountResolver));
    private readonly WorkBuddyOAuthOptions _options = options ?? throw new ArgumentNullException(nameof(options));
    private readonly ILogger<WorkBuddyChatCompletionsAdapter>? _logger = logger;

    public async Task<WorkBuddyChatCompletionResult> ExecuteAsync(
        HttpContext context,
        Provider provider,
        string rawJson,
        string upstreamModelId,
        bool streaming,
        CancellationToken cancellationToken = default,
        IWorkBuddyChatStreamBridge? streamBridge = null)
    {
        var lease = await _accountResolver.ResolveAsync(provider, cancellationToken).ConfigureAwait(false);
        if (lease is null)
        {
            if (!context.Response.HasStarted)
            {
                context.Response.StatusCode = 401;
                context.Response.ContentType = "application/json; charset=utf-8";
                await context.Response.WriteAsync("{\"error\":{\"message\":\"WorkBuddy OAuth account not found or not ready.\",\"type\":\"invalid_request_error\",\"code\":\"oauth_login_required\"}}", cancellationToken).ConfigureAwait(false);
            }
            return new WorkBuddyChatCompletionResult(401, false, UsageTokens.Unknown, null, null, null, "WorkBuddy OAuth account not found or not ready.");
        }

        var normalizedJson = WorkBuddyRequestAdapter.NormalizeRequest(rawJson, upstreamModelId);
        var client = _httpClientFactory.CreateClient("WorkBuddyClient");
        var chatUri = new Uri(_options.BaseUrl, "/v2/chat/completions");

        using var request = new HttpRequestMessage(HttpMethod.Post, chatUri);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", lease.AccessToken);
        request.Headers.Accept.Clear();
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
        request.Headers.TryAddWithoutValidation("User-Agent", _options.ClientUserAgent);
        request.Headers.TryAddWithoutValidation("X-Product", _options.Product);
        request.Headers.TryAddWithoutValidation("X-Requested-With", "XMLHttpRequest");
        request.Headers.TryAddWithoutValidation("X-Conversation-ID", Guid.NewGuid().ToString());
        request.Headers.TryAddWithoutValidation("X-Conversation-Request-ID", Guid.NewGuid().ToString());
        request.Headers.TryAddWithoutValidation("X-Conversation-Message-ID", Guid.NewGuid().ToString());
        if (lease.Metadata is not null && lease.Metadata.TryGetValue("uid", out var uid) && !string.IsNullOrWhiteSpace(uid))
            request.Headers.TryAddWithoutValidation("X-User-Id", uid);
        else request.Headers.TryAddWithoutValidation("X-No-User-Id", "1");

        var isGlobal = _options.BaseUrl.Host.Contains("workbuddy.ai", StringComparison.OrdinalIgnoreCase);
        var origin = isGlobal ? "https://www.workbuddy.ai" : "https://www.codebuddy.cn";
        request.Headers.TryAddWithoutValidation("Origin", origin);
        request.Headers.TryAddWithoutValidation("Referer", $"{origin}/");

        request.Content = new StringContent(normalizedJson, Encoding.UTF8, "application/json");

        var stopwatch = Stopwatch.StartNew();
        long? timeToFirstMeaningfulOutput = null;

        HttpResponseMessage response;
        try
        {
            response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (HttpRequestException)
        {
            context.Response.StatusCode = 502;
            context.Response.ContentType = "application/json";
            const string failure = "{\"error\":{\"message\":\"WorkBuddy upstream connection failed.\",\"code\":\"upstream_unreachable\"}}";
            await context.Response.WriteAsync(failure, cancellationToken).ConfigureAwait(false);
            return new WorkBuddyChatCompletionResult(502, false, UsageTokens.Unknown, null, failure, lease.AccountId, "WorkBuddy upstream connection failed.");
        }

        using (response)
        {
            if (!response.IsSuccessStatusCode)
            {
                var errBody = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                if (!context.Response.HasStarted)
                {
                    context.Response.StatusCode = (int)response.StatusCode;
                    context.Response.ContentType = response.Content.Headers.ContentType?.ToString() ?? "application/json; charset=utf-8";
                    await context.Response.WriteAsync(errBody, cancellationToken).ConfigureAwait(false);
                }
                return new WorkBuddyChatCompletionResult((int)response.StatusCode, false, UsageTokens.Unknown, null, errBody, lease.AccountId, $"WorkBuddy upstream returned HTTP {(int)response.StatusCode}.");
            }

            if (string.Equals(response.Content.Headers.ContentType?.MediaType, "application/json", StringComparison.OrdinalIgnoreCase))
            {
                var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                context.Response.StatusCode = 502;
                context.Response.ContentType = "application/json";
                await context.Response.WriteAsync(body, cancellationToken).ConfigureAwait(false);
                return new WorkBuddyChatCompletionResult(502, false, UsageTokens.Unknown, null, body, lease.AccountId, "WorkBuddy returned JSON instead of a completion stream.");
            }

            if (streaming)
            {
                context.Response.StatusCode = 200;
                if (streamBridge is null)
                {
                    context.Response.ContentType = "text/event-stream; charset=utf-8";
                    context.Response.Headers.CacheControl = "no-cache";
                }
                else
                {
                    await streamBridge.StartAsync(context, cancellationToken).ConfigureAwait(false);
                }

                using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
                using var reader = new StreamReader(stream, Encoding.UTF8);
                var capturedStream = new StringBuilder();

                while (!cancellationToken.IsCancellationRequested)
                {
                    var line = await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false);
                    if (line is null) break;

                    string? chunkToWrite = null;
                    if (line.StartsWith("data:", StringComparison.Ordinal))
                    {
                        var dataPayload = line[5..].Trim();
                        if (dataPayload == "[DONE]")
                        {
                            chunkToWrite = "[DONE]";
                        }
                        else
                        {
                            var sanitized = WorkBuddyRequestAdapter.SanitizeSseChunk(dataPayload);
                            if (sanitized is not null)
                            {
                                line = $"data: {sanitized}";
                                chunkToWrite = sanitized;
                            }
                            else
                            {
                                chunkToWrite = dataPayload;
                            }
                        }
                    }

                    timeToFirstMeaningfulOutput ??= stopwatch.ElapsedMilliseconds;

                    if (streamBridge is null)
                    {
                        var bytes = Encoding.UTF8.GetBytes(line + "\n");
                        if (capturedStream.Length < 1000000) capturedStream.Append(line).Append('\n');
                        await context.Response.Body.WriteAsync(bytes, cancellationToken).ConfigureAwait(false);
                        await context.Response.Body.FlushAsync(cancellationToken).ConfigureAwait(false);
                    }
                    else if (chunkToWrite is not null)
                    {
                        await streamBridge.WriteChatChunkAsync(chunkToWrite, cancellationToken).ConfigureAwait(false);
                    }
                }

                if (streamBridge is not null)
                {
                    await streamBridge.CompleteAsync(cancellationToken).ConfigureAwait(false);
                    var body = streamBridge.Body.Length > 0 ? streamBridge.Body : capturedStream.ToString();
                    return new WorkBuddyChatCompletionResult(
                        streamBridge.HasError ? 502 : 200,
                        !streamBridge.HasError,
                        UsageTokens.Unknown,
                        timeToFirstMeaningfulOutput,
                        body,
                        lease.AccountId);
                }

                return new WorkBuddyChatCompletionResult(200, true, UsageTokens.Unknown, timeToFirstMeaningfulOutput, capturedStream.ToString(), lease.AccountId);
            }
            else
            {
                // Aggregate upstream stream for non-streaming client
                using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
                using var reader = new StreamReader(stream, Encoding.UTF8);

                var contentBuilder = new StringBuilder();
                var reasoningBuilder = new StringBuilder();
                var toolCalls = new SortedDictionary<int, (string? Id, StringBuilder Name, StringBuilder Arguments)>();
                string finishReason = "stop";
                bool finished = false;
                JsonNode? upstreamUsage = null;
                string? responseId = null;

                while (!cancellationToken.IsCancellationRequested)
                {
                    var line = await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false);
                    if (line is null) break;
                    if (!line.StartsWith("data:", StringComparison.Ordinal)) continue;

                    var payload = line[5..].Trim();
                    if (payload == "[DONE]") break;

                    try
                    {
                        using var doc = JsonDocument.Parse(payload);
                        var root = doc.RootElement;
                        if (root.TryGetProperty("usage", out var usageElement) && usageElement.ValueKind == JsonValueKind.Object)
                            upstreamUsage = JsonNode.Parse(usageElement.GetRawText());
                        if (responseId is null && root.TryGetProperty("id", out var idProp))
                        {
                            responseId = idProp.GetString();
                        }

                        if (root.TryGetProperty("choices", out var choices) && choices.GetArrayLength() > 0)
                        {
                            var choice = choices[0];
                            if (choice.TryGetProperty("delta", out var delta))
                            {
                                if (delta.TryGetProperty("content", out var cVal) && cVal.ValueKind == JsonValueKind.String)
                                {
                                    contentBuilder.Append(cVal.GetString());
                                }
                                if (delta.TryGetProperty("reasoning_content", out var rVal) && rVal.ValueKind == JsonValueKind.String)
                                {
                                    reasoningBuilder.Append(rVal.GetString());
                                }
                                if (delta.TryGetProperty("tool_calls", out var calls) && calls.ValueKind == JsonValueKind.Array)
                                {
                                    foreach (var call in calls.EnumerateArray())
                                    {
                                        if (!call.TryGetProperty("index", out var indexValue) || !indexValue.TryGetInt32(out var index)) continue;
                                        if (!toolCalls.TryGetValue(index, out var item)) item = (null, new StringBuilder(), new StringBuilder());
                                        if (call.TryGetProperty("id", out var callId) && callId.ValueKind == JsonValueKind.String) item.Id = callId.GetString();
                                        if (call.TryGetProperty("function", out var function) && function.ValueKind == JsonValueKind.Object)
                                        {
                                            if (function.TryGetProperty("name", out var name) && name.ValueKind == JsonValueKind.String) item.Name.Append(name.GetString());
                                            if (function.TryGetProperty("arguments", out var arguments) && arguments.ValueKind == JsonValueKind.String) item.Arguments.Append(arguments.GetString());
                                        }
                                        toolCalls[index] = item;
                                    }
                                }
                            }
                            if (choice.TryGetProperty("finish_reason", out var frVal) && frVal.ValueKind == JsonValueKind.String)
                            {
                                finishReason = frVal.GetString() ?? "stop";
                                finished = true;
                            }
                        }
                    }
                    catch (JsonException)
                    {
                        // ignore malformed sse frames during aggregation
                    }
                }

                if (!finished)
                {
                    const string failure = "{\"error\":{\"message\":\"WorkBuddy stream ended before completion.\",\"code\":\"upstream_incomplete\"}}";
                    context.Response.StatusCode = 502;
                    context.Response.ContentType = "application/json";
                    await context.Response.WriteAsync(failure, cancellationToken).ConfigureAwait(false);
                    return new WorkBuddyChatCompletionResult(502, false, UsageTokens.Unknown, null, failure, lease.AccountId, "WorkBuddy stream incomplete.");
                }

                var fullContent = contentBuilder.ToString();
                var fullReasoning = reasoningBuilder.ToString();
                var tokens = upstreamUsage is null ? UsageTokens.Unknown : OpenAiUsageParser.Parse("{\"usage\":" + upstreamUsage.ToJsonString() + "}");

                var resultJson = new JsonObject
                {
                    ["id"] = responseId ?? ("chatcmpl-" + Guid.NewGuid().ToString("N")),
                    ["object"] = "chat.completion",
                    ["created"] = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
                    ["model"] = upstreamModelId,
                    ["choices"] = new JsonArray
                    {
                        new JsonObject
                        {
                            ["index"] = 0,
                            ["message"] = new JsonObject
                            {
                                ["role"] = "assistant",
                                ["content"] = fullContent,
                                ["reasoning_content"] = string.IsNullOrEmpty(fullReasoning) ? null : fullReasoning
                            },
                            ["finish_reason"] = finishReason
                        }
                    }
                };
                if (upstreamUsage is not null) resultJson["usage"] = upstreamUsage;

                if (toolCalls.Count > 0 && resultJson["choices"]?[0]?["message"] is JsonObject resultMessage)
                {
                    var calls = new JsonArray();
                    foreach (var item in toolCalls.Values)
                        calls.Add(new JsonObject { ["id"] = item.Id, ["type"] = "function", ["function"] = new JsonObject { ["name"] = item.Name.ToString(), ["arguments"] = item.Arguments.ToString() } });
                    resultMessage["tool_calls"] = calls;
                }

                var bodyText = resultJson.ToJsonString();
                context.Response.StatusCode = 200;
                context.Response.ContentType = "application/json; charset=utf-8";
                await context.Response.WriteAsync(bodyText, cancellationToken).ConfigureAwait(false);

                return new WorkBuddyChatCompletionResult(200, true, tokens, stopwatch.ElapsedMilliseconds, bodyText, lease.AccountId);
            }
        }
    }
}
