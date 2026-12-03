using System.Diagnostics;
using System.Text.Json;
using LLMGateway.Core;
using LLMGateway.Core.Usage;
using LLMGateway.Infrastructure;
using LLMGateway.Providers;
using LLMGateway.Server.OAuth;
using LLMGateway.Server.Testing;
using ModelContextProtocol.Server;

namespace LLMGateway.Server.Mcp;

/// <summary>
/// MCP 识图工具集（describe_image）。工具方法由 MCP SDK 反射注册，
/// 返回值为结构化 JSON 字符串（image_summary/texts/elements/...）。
/// </summary>
[McpServerToolType]
public sealed class ImageRecognitionTools(
    GatewayRuntimeConfiguration configuration,
    GatewayCatalog catalog,
    IUpstreamClient upstreamClient,
    IUsageLedger usageLedger,
    IHttpClientFactory httpClientFactory,
    InternalModelExecutionService internalModelExecutionService,
    IDataDirectoryProvider? dataDirectories = null,
    TestConcurrencyGate? concurrencyGate = null)
{
    private const int DefaultMaxTokens = 512;
    private readonly IDataDirectoryProvider? _dataDirectories = dataDirectories;
    private readonly TestConcurrencyGate _concurrencyGate = concurrencyGate ?? new TestConcurrencyGate();
    private readonly InternalModelExecutionService _internalModelExecutionService = internalModelExecutionService
        ?? throw new ArgumentNullException(nameof(internalModelExecutionService));

    /// <summary>识别图片并返回结构化 JSON 描述。image 支持 data URL / http(s) URL / 本地绝对路径。</summary>
    [McpServerTool]
    public async Task<string> DescribeImageAsync(
        string image,
        string? prompt = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(image);
        WriteMcpDebug($"describe_image start input={DescribeInput(image)}");

        try
        {
            var (exposed, model, provider, publicModelId, upstreamModelId) = ResolveVisionModel();
            // 记录实际使用的识图模型（v0.8.6：验证 Mcp.VisionModel 配置是否生效）。
            WriteMcpDebug($"vision model resolved: {publicModelId} (upstream={upstreamModelId}, configured={configuration.McpVisionModelPublicId ?? "(auto)"})");
            // 与 Direct 路径同口径：Vision 未知（没测过）不代表不支持，放行交给上游裁决；
            // 只有显式 Unsupported 才在网关侧拒绝。
            if (exposed.IsDirect)
            {
                var capabilityMatch = CapabilityMatchResult.Evaluate(model!.Capabilities, new CapabilityRequirements(Capability.Vision), allowUnknownCapabilities: true);
                if (!capabilityMatch.IsMatch)
                {
                    throw new InvalidOperationException("provider_model_capability_mismatch");
                }
            }

            using var httpClient = httpClientFactory.CreateClient("McpMediaDownload");
            var (mime, bytes) = await MediaInput.ResolveAsync(image, httpClient, cancellationToken).ConfigureAwait(false);
            WriteMcpDebug($"image resolved bytes={bytes.Length} mime={mime} input={DescribeInput(image)}");
            var template = VisionPromptTemplate.Template.Replace("{message}", prompt ?? string.Empty, StringComparison.Ordinal);
            var payload = JsonSerializer.Serialize(new
            {
                model = exposed.IsRace ? publicModelId : upstreamModelId,
                messages = new object[]
                {
                    new
                    {
                        role = "user",
                        content = new object[]
                        {
                            new { type = "text", text = template },
                            new { type = "image_url", image_url = new { url = MediaInput.ToDataUrl(mime, bytes) } }
                        }
                    }
                },
                max_tokens = DefaultMaxTokens,
                stream = false
            });
            if (exposed.IsRace)
            {
                var requestId = "mcp-" + Guid.NewGuid().ToString("N");
                var result = await _internalModelExecutionService.ExecuteAsync(payload, requestId, cancellationToken).ConfigureAwait(false);
                if (!result.IsSuccessStatusCode)
                {
                    throw new InvalidOperationException("upstream_http_" + result.StatusCode);
                }

                var raceOutput = ExtractJsonOutput(result.Body);
                WriteMcpDebug($"describe_image race ok model={publicModelId}");
                return raceOutput;
            }

            var directModel = model!;
            var directProvider = provider!;
            var directUpstreamModelId = upstreamModelId!;
            payload = ProviderUpstreamRequestFactory.AdaptChatRequest(directProvider, payload);

        var stopwatch = Stopwatch.StartNew();
        var credentialSelection = configuration.SelectProviderCredential(directProvider.Id, expectedRoute: directProvider);
        var apiKey = credentialSelection.ApiKey;
        var attemptCollector = new UpstreamAttemptCollector();
        var providerCredentialId = credentialSelection.CredentialId;
        Func<IReadOnlySet<string>, UpstreamCredential?>? authenticationFailoverResolver = null;
        if (credentialSelection.AllowsAuthenticationFailover)
        {
            authenticationFailoverResolver = excluded =>
            {
                var alternative = configuration.SelectAlternativeProviderCredential(directProvider, excluded, providerCredentialId);
                if (alternative is not null) providerCredentialId = alternative.CredentialId;
                return alternative;
            };
        }
        var requestSessionId = "mcp-" + Guid.NewGuid().ToString("N");
        var upstreamRequest = new UpstreamRequest(
            ProviderUpstreamRequestFactory.ChatCompletionsEndpoint(directProvider),
            apiKey,
            payload,
            IsStreaming: false,
            ProviderUpstreamRequestFactory.OpenCodeHeaders(
                directProvider,
                incomingHeaders: null,
                requestId: requestSessionId,
                rawJson: payload,
                sessionIdOverride: requestSessionId),
            ExecutionContext: new UpstreamExecutionContext(
                directProvider.Kind,
                directProvider.BaseUrl,
                directUpstreamModelId,
                UpstreamProtocol.ChatCompletions,
                AllowRetry: false,
                ProviderCredentialId: providerCredentialId,
                AttemptCollector: attemptCollector,
                AuthenticationFailoverResolver: authenticationFailoverResolver,
                ProviderId: directProvider.Id,
                ProviderCredentialRevision: credentialSelection.CredentialRevision,
                ProviderProtocol: directProvider.Protocol));

        string body;
        int statusCode;
        string? responseFailure = null;
        using (var timeout = UpstreamRequestTimeoutPolicy.ResolveSeconds(directProvider) is int seconds
                   ? new CancellationTokenSource(TimeSpan.FromSeconds(seconds))
                   : null)
        {
            using var linked = timeout is null
                ? null
                : CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);
            IDisposable? gateLease = null;
            if (credentialSelection.IsManagedKeySet)
            {
                var acquisition = _concurrencyGate.TryAcquireAsync(directProvider.Id, directProvider.TestConcurrency, 8, linked?.Token ?? cancellationToken);
                if (acquisition is null) throw new InvalidOperationException("provider_queue_full");
                gateLease = await acquisition.ConfigureAwait(false);
            }
            using (gateLease)
            {
            try
            {
                await using var upstreamResponse = await upstreamClient.SendAsync(upstreamRequest, linked?.Token ?? cancellationToken).ConfigureAwait(false);
                statusCode = upstreamResponse.StatusCode;
                body = await UpstreamResponseReader.ReadUtf8StringAsync(upstreamResponse.Content, linked?.Token ?? cancellationToken).ConfigureAwait(false);
                if (upstreamResponse.IsSuccessStatusCode)
                {
                    body = ProviderUpstreamRequestFactory.AdaptChatResponse(directProvider, body);
                }
            }
            catch (UpstreamResponseTooLargeException)
            {
                body = string.Empty;
                statusCode = StatusCodes.Status502BadGateway;
                responseFailure = "upstream_response_too_large";
            }
            catch (OperationCanceledException) when (timeout is not null && !cancellationToken.IsCancellationRequested)
            {
                throw new TimeoutException("upstream_timeout");
            }
            }
        }

        var durationMs = stopwatch.ElapsedMilliseconds;
        var tokens = responseFailure is null ? OpenAiUsageParser.Parse(body) : UsageTokens.Unknown;
        await usageLedger.RecordAsync(new UsageRecord(
            "mcp-" + Guid.NewGuid().ToString("N"),
            DateTimeOffset.UtcNow,
            publicModelId,
            IsStreaming: false,
            statusCode,
            durationMs,
            CodexUsageAttemptMapper.Map(
                directProvider.Id, directModel.Id, directUpstreamModelId, statusCode, false, tokens, null,
                durationMs, directModel.Pricing, attemptCollector.Attempts,
                responseFailure ?? (statusCode is >= 200 and < 300 ? null : "provider_upstream_http_error"), null),
            statusCode is >= 200 and < 300 ? LogicalRequestStatus.Succeeded : LogicalRequestStatus.Failed),
            cancellationToken).ConfigureAwait(false);

        if (statusCode is < 200 or >= 300)
        {
            WriteMcpDebug($"describe_image upstream http {statusCode} after {stopwatch.ElapsedMilliseconds}ms");
            throw new InvalidOperationException(responseFailure ?? "upstream_http_" + statusCode);
        }

        WriteMcpDebug($"describe_image upstream ok {durationMs}ms tokens={tokens.TotalTokens}");
        var output = ExtractJsonOutput(body);
        WriteMcpDebug($"describe_image done outputLen={output.Length}");
        return output;
        }
        catch (Exception exception)
        {
            WriteMcpDebug($"describe_image FAILED code={DescribeError(exception)} type={exception.GetType().Name}");
            throw;
        }
    }

    private static string DescribeInput(string image)
    {
        if (image.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
        {
            return "data-url";
        }

        if (Uri.TryCreate(image, UriKind.Absolute, out var uri) &&
            (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps))
        {
            return "remote-url";
        }

        if (Path.IsPathRooted(image))
        {
            return "local-file";
        }

        return "other";
    }

    internal static string DescribeError(Exception exception)
        => exception switch
        {
            ArgumentException argument => SafeMachineCode(argument.Message, "invalid_input"),
            InvalidOperationException operation => SafeMachineCode(operation.Message, "operation_failed"),
            TimeoutException => "upstream_timeout",
            _ => "unexpected_error"
        };

    private static string SafeMachineCode(string message, string fallback)
    {
        if (message.StartsWith("invalid_model_output", StringComparison.Ordinal))
        {
            return "invalid_model_output";
        }

        if (HasNumericSuffix(message, "upstream_http_") ||
            HasNumericSuffix(message, "download_failed_http_"))
        {
            return message;
        }

        return message is
            "relative_path_not_allowed" or
            "invalid_data_url" or
            "unsupported_data_url" or
            "unsupported_media_type" or
            "invalid_base64" or
            "image_too_large" or
            "unsupported_file_extension" or
            "file_not_found" or
            "provider_model_capability_mismatch" or
            "no_vision_model_configured" or
            "vision_model_not_found_or_invalid" or
            "vision_model_unavailable" or
            "vision_provider_unavailable" or
            "upstream_missing_choices" or
            "upstream_response_too_large" or
            "upstream_empty_output"
            ? message
            : fallback;
    }

    private static bool HasNumericSuffix(string message, string prefix)
    {
        if (!message.StartsWith(prefix, StringComparison.Ordinal) || message.Length == prefix.Length)
        {
            return false;
        }

        foreach (var character in message.AsSpan(prefix.Length))
        {
            if (character is < '0' or > '9')
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>写 MCP 诊断日志，排查识图调用慢/失败用。</summary>
    private void WriteMcpDebug(string message)
    {
        try
        {
            RollingFileLogger.AppendLine(
                _dataDirectories ?? GatewayDataDirectories.Default,
                "mcp-debug.log",
                DateTimeOffset.UtcNow.ToString("O") + " " + message,
                maxFileBytes: 8 * 1024 * 1024);
        }
        catch
        {
            // 诊断日志失败不影响工具执行。
        }
    }

    /// <summary>解析识图模型：Mcp.VisionModel 配置 &gt; 自动选第一个已启用 Vision 模型。</summary>
    private (ExposedModel Exposed, ProviderModel? Model, Provider? Provider, string PublicModelId, string? UpstreamModelId) ResolveVisionModel()
    {
        var configured = configuration.McpVisionModelPublicId;
        ExposedModel? exposed = null;
        if (!string.IsNullOrWhiteSpace(configured))
        {
            exposed = catalog.FindEnabledByPublicModelId(configured);
        }
        else
        {
            // 排序与 GetEnabledModels 一致：先显式暴露模型，再隐式（供应商名/模型名）。
            foreach (var candidate in catalog.GetInternalModels())
            {
                if (candidate.IsRace)
                {
                    if (CanUseRaceForVision(candidate, catalog))
                    {
                        exposed = candidate;
                        break;
                    }

                    continue;
                }

                if (candidate.DirectMapping is null) continue;

                var candidateModel = catalog.FindById(candidate.DirectMapping.ProviderModelId);
                if (candidateModel is null || !candidateModel.IsEnabled || !candidateModel.Capabilities.Supports(Capability.Vision))
                {
                    continue;
                }

                var candidateProvider = catalog.FindProviderById(candidateModel.ProviderId);
                if (candidateProvider is null || !candidateProvider.IsEnabled)
                {
                    continue;
                }

                exposed = candidate;
                break;
            }
        }

        if (exposed is null)
        {
            throw new InvalidOperationException(string.IsNullOrWhiteSpace(configured) ? "no_vision_model_configured" : "vision_model_not_found_or_invalid");
        }

        if (exposed.IsRace)
        {
            if (!CanUseRaceForVision(exposed, catalog))
                throw new InvalidOperationException("provider_model_capability_mismatch");
            return (exposed, null, null, exposed.PublicModelId, null);
        }

        if (exposed.DirectMapping is null)
            throw new InvalidOperationException("vision_model_not_found_or_invalid");

        var model = catalog.FindById(exposed.DirectMapping.ProviderModelId);
        if (model is null || !model.IsEnabled)
        {
            throw new InvalidOperationException("vision_model_unavailable");
        }

        var provider = catalog.FindProviderById(model.ProviderId);
        if (provider is null || !provider.IsEnabled)
        {
            throw new InvalidOperationException("vision_provider_unavailable");
        }

        if (BailianSystemOneProtocol.IsRoute(provider, model))
            throw new InvalidOperationException("provider_model_capability_mismatch");

        return (exposed, model, provider, exposed.PublicModelId, exposed.DirectMapping.ResolveModelId(model));
    }

    internal static bool CanUseRaceForVision(ExposedModel exposed, GatewayCatalog catalog)
    {
        ArgumentNullException.ThrowIfNull(exposed);
        ArgumentNullException.ThrowIfNull(catalog);
        return exposed.RaceConfig is { EnableInternalReuse: true } raceConfig &&
               new RaceCandidateSelector().Select(
                   raceConfig,
                   new CapabilityRequirements(Capability.Vision),
                   catalog.GetAll()).Candidates.Any(candidate =>
                       catalog.FindProviderById(candidate.ProviderModel.ProviderId) is { IsEnabled: true } provider &&
                       !BailianSystemOneProtocol.IsRoute(provider, candidate.ProviderModel));
    }

    /// <summary>提取并校验模型输出中的 JSON：剥离 ```json 围栏 → 必须是合法 JSON 对象。</summary>
    private static string ExtractJsonOutput(string body)
    {
        using var document = JsonDocument.Parse(body);
        var root = document.RootElement;
        if (!root.TryGetProperty("choices", out var choices) || choices.GetArrayLength() == 0)
        {
            throw new InvalidOperationException("upstream_missing_choices");
        }

        var content = choices[0].TryGetProperty("message", out var message) &&
                      message.TryGetProperty("content", out var contentElement)
            ? contentElement.GetString()
            : null;
        if (string.IsNullOrWhiteSpace(content))
        {
            throw new InvalidOperationException("upstream_empty_output");
        }

        var json = content.Trim();
        if (json.StartsWith("```", StringComparison.Ordinal))
        {
            var firstNewline = json.IndexOf('\n');
            var lastFence = json.LastIndexOf("```", StringComparison.Ordinal);
            if (firstNewline >= 0 && lastFence > firstNewline)
            {
                json = json[(firstNewline + 1)..lastFence].Trim();
            }
        }

        try
        {
            using var parsed = JsonDocument.Parse(json);
            if (parsed.RootElement.ValueKind != JsonValueKind.Object)
            {
                throw new InvalidOperationException("invalid_model_output");
            }

            if (parsed.RootElement.TryGetProperty("image_summary", out var summary) && summary.ValueKind != JsonValueKind.String)
            {
                throw new InvalidOperationException("invalid_model_output");
            }
        }
        catch (JsonException)
        {
            var snippet = json.Length > 200 ? json[..200] + "…" : json;
            throw new InvalidOperationException("invalid_model_output: " + snippet);
        }

        return json;
    }

}
