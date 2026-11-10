using System.Diagnostics;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using LLMGateway.Core;
using LLMGateway.Core.Diagnostics;
using LLMGateway.Providers;
using LLMGateway.Server.Diagnostics;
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
    string? FailureReason = null,
    WorkBuddyUpstreamError? Error = null);

public interface IWorkBuddyChatStreamBridge
{
    string Body { get; }
    bool HasError { get; }
    Task StartAsync(HttpContext context, CancellationToken cancellationToken);
    Task WriteChatChunkAsync(string chunk, CancellationToken cancellationToken);
    Task CompleteAsync(CancellationToken cancellationToken);
    Task FailAsync(WorkBuddyUpstreamError error, CancellationToken cancellationToken);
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

        var normalization = WorkBuddyRequestAdapter.NormalizeRequestDetailed(rawJson, upstreamModelId);
        var normalizedJson = normalization.Json;
        foreach (var hit in normalization.IdentityRuleHits) DiagnosticSession.Current?.Set("workbuddy.identity." + hit.Key, hit.Value);
        foreach (var hit in normalization.InstructionRuleHits) DiagnosticSession.Current?.Set("workbuddy.instructions." + hit.Key, hit.Value);
        var client = _httpClientFactory.CreateClient("WorkBuddyClient");
        var chatUri = new Uri(_options.BaseUrl, "/v2/chat/completions");

        using var request = new HttpRequestMessage(HttpMethod.Post, chatUri);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", lease.AccessToken);
        string? uid = null, domain = null;
        lease.Metadata?.TryGetValue("uid", out uid);
        lease.Metadata?.TryGetValue("domain", out domain);
        WorkBuddyRequestHeaders.Apply(request, _options, WorkBuddyRequestPurpose.Chat, uid, domain);
        foreach (var name in new[] { "X-Conversation-ID", "X-Conversation-Request-ID", "X-Conversation-Message-ID" })
            request.Headers.TryAddWithoutValidation(name, Guid.NewGuid().ToString());
        DiagnosticSession.Current?.Set("workbuddy.purpose", "Chat");
        DiagnosticSession.Current?.Set("workbuddy.uid_present", !string.IsNullOrWhiteSpace(uid));
        DiagnosticSession.Current?.Set("workbuddy.domain_present", !string.IsNullOrWhiteSpace(domain));

        request.Content = new StringContent(normalizedJson, Encoding.UTF8, "application/json");

        var stopwatch = Stopwatch.StartNew();
        long? timeToFirstMeaningfulOutput = null;
        var observedTokens = UsageTokens.Unknown;

        var completeAttempt = DiagnosticExecution.Current?.BeginAttempt("workbuddy", chatUri.ToString(), upstreamModelId, "ChatCompletions", normalizedJson);
        HttpResponseMessage response;
        try
        {
            response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            completeAttempt?.Invoke(499, stopwatch.ElapsedMilliseconds, "client_cancelled", null);
            throw;
        }
        catch (HttpRequestException)
        {
            completeAttempt?.Invoke(502, stopwatch.ElapsedMilliseconds, "upstream_unreachable", null);
            context.Response.StatusCode = 502;
            context.Response.ContentType = "application/json";
            const string failure = "{\"error\":{\"message\":\"WorkBuddy upstream connection failed.\",\"code\":\"upstream_unreachable\"}}";
            await context.Response.WriteAsync(failure, cancellationToken).ConfigureAwait(false);
            return new WorkBuddyChatCompletionResult(502, false, UsageTokens.Unknown, null, failure, lease.AccountId, "WorkBuddy upstream connection failed.");
        }

        var downstreamStarted = false;
        using (response)
        {
            if (!response.IsSuccessStatusCode || string.Equals(response.Content.Headers.ContentType?.MediaType, "application/json", StringComparison.OrdinalIgnoreCase))
            {
                var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                WorkBuddyUpstreamErrorParser.TryParse(body, out var parsed);
                parsed ??= new(WorkBuddyFailureKind.UpstreamError, "workbuddy_upstream_error", null, null, null);
                var status = response.IsSuccessStatusCode ? (parsed.BusinessCode == 11128 ? 400 : 502) : (int)response.StatusCode;
                completeAttempt?.Invoke((int)response.StatusCode, stopwatch.ElapsedMilliseconds, parsed.GatewayCode, parsed.UpstreamRequestId);
                return await FailAsync(parsed, status, "workbuddy_upstream_http");
            }
            completeAttempt?.Invoke((int)response.StatusCode, stopwatch.ElapsedMilliseconds, null, null);

            async Task<WorkBuddyChatCompletionResult> FailAsync(WorkBuddyUpstreamError error, int status, string stage)
            {
                var session = DiagnosticSession.Current;
                session?.Set("workbuddy.business_code", error.BusinessCode);
                session?.Set("workbuddy.upstream_request_id", error.UpstreamRequestId);
                session?.Set("workbuddy.retry_allowed", error.RetryAllowed);
                session?.Fail(status, error.GatewayCode, stage);
                var body = error.ToJson();
                if (streaming && downstreamStarted)
                {
                    if (streamBridge is not null) { await streamBridge.FailAsync(error, cancellationToken); await streamBridge.CompleteAsync(cancellationToken); body = streamBridge.Body; }
                    else { body = "event: error\ndata: " + body + "\n\n"; await context.Response.WriteAsync(body, cancellationToken); }
                }
                else
                {
                    context.Response.StatusCode = status;
                    context.Response.ContentType = "application/json; charset=utf-8";
                    await context.Response.WriteAsync(body, cancellationToken);
                }
                return new(status, false, observedTokens, timeToFirstMeaningfulOutput, body, lease.AccountId, error.GatewayCode, error);
            }

            if (streaming)
            {
                using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
                var capturedStream = new StringBuilder();
                var trustedFinish = false;
                await foreach (var evt in ServerSentEvents.ReadAsync(stream, cancellationToken))
                {
                    if (WorkBuddyUpstreamErrorParser.TryParse(evt.Data, out var error))
                        return await FailAsync(error!, downstreamStarted ? 502 : (error!.BusinessCode == 11128 ? 400 : 502), "workbuddy_upstream_stream");
                    if (evt.IsDone) break;
                    try
                    {
                        using var doc = JsonDocument.Parse(evt.Data);
                        if (doc.RootElement.ValueKind != JsonValueKind.Object) throw new JsonException();
                        if (doc.RootElement.TryGetProperty("usage", out var usage) && usage.ValueKind == JsonValueKind.Object)
                            observedTokens = OpenAiUsageParser.Parse(evt.Data);
                        if (doc.RootElement.TryGetProperty("choices", out var choices) && choices.ValueKind == JsonValueKind.Array)
                            trustedFinish |= choices.EnumerateArray().Any(c => c.TryGetProperty("finish_reason", out var reason) && reason.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(reason.GetString()));
                    }
                    catch (JsonException)
                    {
                        return await FailAsync(new(WorkBuddyFailureKind.UpstreamError, "workbuddy_invalid_stream", null, null, null), 502, "workbuddy_upstream_stream");
                    }
                    if (!downstreamStarted)
                    {
                        context.Response.StatusCode = 200;
                        context.Response.ContentType = "text/event-stream; charset=utf-8";
                        context.Response.Headers.CacheControl = "no-cache";
                        if (streamBridge is not null) await streamBridge.StartAsync(context, cancellationToken);
                        downstreamStarted = true;
                    }
                    var payload = WorkBuddyRequestAdapter.SanitizeSseChunk(evt.Data) ?? evt.Data;
                    timeToFirstMeaningfulOutput ??= stopwatch.ElapsedMilliseconds;
                    if (streamBridge is not null) await streamBridge.WriteChatChunkAsync(payload, cancellationToken);
                    else
                    {
                        var frame = "data: " + payload.Replace("\n", "\ndata: ") + "\n\n";
                        if (capturedStream.Length < 1000000) capturedStream.Append(frame.AsSpan(0, Math.Min(frame.Length, 1000000 - capturedStream.Length)));
                        await context.Response.WriteAsync(frame, cancellationToken);
                        await context.Response.Body.FlushAsync(cancellationToken);
                    }
                }
                if (!trustedFinish)
                    return await FailAsync(new(WorkBuddyFailureKind.UpstreamError, "upstream_incomplete", null, null, null), 502, "workbuddy_upstream_stream");
                if (streamBridge is null) await context.Response.WriteAsync("data: [DONE]\n\n", cancellationToken);

                if (streamBridge is not null)
                {
                    await streamBridge.CompleteAsync(cancellationToken).ConfigureAwait(false);
                    var body = streamBridge.Body.Length > 0 ? streamBridge.Body : capturedStream.ToString();
                    return new WorkBuddyChatCompletionResult(
                        streamBridge.HasError ? 502 : 200,
                        !streamBridge.HasError,
                        observedTokens,
                        timeToFirstMeaningfulOutput,
                        body,
                        lease.AccountId);
                }

                return new WorkBuddyChatCompletionResult(200, true, observedTokens, timeToFirstMeaningfulOutput, capturedStream.ToString(), lease.AccountId);
            }
            else
            {
                // Aggregate upstream stream for non-streaming client
                using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);

                var contentBuilder = new StringBuilder();
                var reasoningBuilder = new StringBuilder();
                var toolCalls = new SortedDictionary<int, (string? Id, StringBuilder Name, StringBuilder Arguments)>();
                string finishReason = "stop";
                bool finished = false;
                JsonNode? upstreamUsage = null;
                string? responseId = null;

                await foreach (var evt in ServerSentEvents.ReadAsync(stream, cancellationToken))
                {
                    var payload = evt.Data;
                    if (WorkBuddyUpstreamErrorParser.TryParse(payload, out var error))
                        return await FailAsync(error!, error!.BusinessCode == 11128 ? 400 : 502, "workbuddy_upstream_business");
                    if (evt.IsDone) break;
                    try
                    {
                        using var doc = JsonDocument.Parse(payload);
                        var root = doc.RootElement;
                        if (root.ValueKind != JsonValueKind.Object) throw new JsonException();
                        if (root.TryGetProperty("usage", out var observed) && observed.ValueKind == JsonValueKind.Object)
                            observedTokens = OpenAiUsageParser.Parse(payload);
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
                            if (choice.TryGetProperty("finish_reason", out var frVal) && frVal.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(frVal.GetString()))
                            {
                                finishReason = frVal.GetString() ?? "stop";
                                finished = true;
                            }
                        }
                    }
                    catch (JsonException)
                    {
                        return await FailAsync(new(WorkBuddyFailureKind.UpstreamError, "workbuddy_invalid_stream", null, null, null), 502, "workbuddy_upstream_stream");
                    }
                }

                if (!finished)
                    return await FailAsync(new(WorkBuddyFailureKind.UpstreamError, "upstream_incomplete", null, null, null), 502, "workbuddy_upstream_stream");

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
