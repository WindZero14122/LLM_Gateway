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
        CancellationToken cancellationToken = default)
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
        var chatUri = new Uri(_options.BaseUrl, "/v1/chat/completions");

        using var request = new HttpRequestMessage(HttpMethod.Post, chatUri);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", lease.AccessToken);
        request.Headers.Accept.Clear();
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue(streaming ? "text/event-stream" : "application/json"));
        request.Headers.TryAddWithoutValidation("User-Agent", _options.ClientUserAgent);
        request.Headers.TryAddWithoutValidation("X-Product", _options.Product);
        request.Headers.TryAddWithoutValidation("X-Requested-With", "XMLHttpRequest");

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
        catch (Exception ex)
        {
            return new WorkBuddyChatCompletionResult(502, false, UsageTokens.Unknown, null, null, lease.AccountId, $"WorkBuddy upstream connection failed: {ex.Message}");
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
                return new WorkBuddyChatCompletionResult((int)response.StatusCode, false, UsageTokens.Unknown, null, errBody, lease.AccountId, $"WorkBuddy upstream returned HTTP {response.StatusCode}: {errBody}");
            }

            if (streaming)
            {
                context.Response.StatusCode = 200;
                context.Response.ContentType = "text/event-stream; charset=utf-8";
                context.Response.Headers.CacheControl = "no-cache";

                using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
                using var reader = new StreamReader(stream, Encoding.UTF8);

                while (!cancellationToken.IsCancellationRequested)
                {
                    var line = await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false);
                    if (line is null) break;

                    if (line.StartsWith("data: ", StringComparison.Ordinal))
                    {
                        var dataPayload = line[6..].Trim();
                        if (dataPayload != "[DONE]")
                        {
                            var sanitized = WorkBuddyRequestAdapter.SanitizeSseChunk(dataPayload);
                            if (sanitized is not null)
                            {
                                line = $"data: {sanitized}";
                            }
                        }
                    }

                    timeToFirstMeaningfulOutput ??= stopwatch.ElapsedMilliseconds;
                    var bytes = Encoding.UTF8.GetBytes(line + "\n");
                    await context.Response.Body.WriteAsync(bytes, cancellationToken).ConfigureAwait(false);
                    await context.Response.Body.FlushAsync(cancellationToken).ConfigureAwait(false);
                }

                return new WorkBuddyChatCompletionResult(200, true, UsageTokens.Unknown, timeToFirstMeaningfulOutput, null, lease.AccountId);
            }
            else
            {
                // Aggregate upstream stream for non-streaming client
                using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
                using var reader = new StreamReader(stream, Encoding.UTF8);

                var contentBuilder = new StringBuilder();
                var reasoningBuilder = new StringBuilder();
                string finishReason = "stop";
                string? responseId = null;

                while (!cancellationToken.IsCancellationRequested)
                {
                    var line = await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false);
                    if (line is null) break;
                    if (!line.StartsWith("data: ", StringComparison.Ordinal)) continue;

                    var payload = line[6..].Trim();
                    if (payload == "[DONE]") break;

                    try
                    {
                        using var doc = JsonDocument.Parse(payload);
                        var root = doc.RootElement;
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
                            }
                            if (choice.TryGetProperty("finish_reason", out var frVal) && frVal.ValueKind == JsonValueKind.String)
                            {
                                finishReason = frVal.GetString() ?? "stop";
                            }
                        }
                    }
                    catch
                    {
                        // ignore malformed sse frames during aggregation
                    }
                }

                var fullContent = contentBuilder.ToString();
                var fullReasoning = reasoningBuilder.ToString();
                var completionTokens = (long)((fullContent.Length + fullReasoning.Length) / 4);
                var tokens = new UsageTokens(0, null, null, completionTokens, null, completionTokens);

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
                    },
                    ["usage"] = new JsonObject
                    {
                        ["prompt_tokens"] = 0,
                        ["completion_tokens"] = completionTokens,
                        ["total_tokens"] = completionTokens
                    }
                };

                var bodyText = resultJson.ToJsonString();
                context.Response.StatusCode = 200;
                context.Response.ContentType = "application/json; charset=utf-8";
                await context.Response.WriteAsync(bodyText, cancellationToken).ConfigureAwait(false);

                return new WorkBuddyChatCompletionResult(200, true, tokens, stopwatch.ElapsedMilliseconds, bodyText, lease.AccountId);
            }
        }
    }
}
